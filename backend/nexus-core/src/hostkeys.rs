//! Prüfung des Host-Schlüssels gegen bekannte Server – der Schutz vor einem Angreifer in der Leitung.
//!
//! Zwei Dateien im OpenSSH-Format:
//! - die eigene `known_hosts` im Datenordner der App. Nur sie wird geschrieben.
//! - `~/.ssh/known_hosts` des Benutzers. Sie wird nur gelesen: Wer einem Server per `ssh` schon vertraut, wird
//!   nicht noch einmal gefragt, aber NexusSSH ändert die Datei von OpenSSH nie.
//!
//! Die eigene Datei hat Vorrang. Vertraut der Benutzer hier einem geänderten Schlüssel, gilt das, auch wenn in
//! `~/.ssh/known_hosts` noch der alte steht.

use std::fs;
use std::io;
use std::path::{Path, PathBuf};

use russh::keys::ssh_key::certificate::CertType;
use russh::keys::{Certificate, HashAlg, PublicKey};

use crate::profiles::write_bytes_atomically;

/// Ergebnis der Prüfung.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Verdict {
    /// Der Schlüssel ist für diesen Server hinterlegt.
    Trusted,
    /// Der Server ist unbekannt.
    Unknown,
    /// Für den Server ist ein **anderer** Schlüssel desselben Typs hinterlegt.
    Changed {
        /// Datei mit dem alten Eintrag.
        file: PathBuf,
        /// Zeile des alten Eintrags (ab 1).
        line: usize,
        /// Fingerabdruck des Schlüssels, der dort steht – zum Vergleich mit dem neuen.
        previous: String,
        /// Der Eintrag steht in der Datei der App. Sonst steht er in der Datei des Benutzers (`~/.ssh/known_hosts`),
        /// die die App nie ändert: Er bleibt dort stehen, auch wenn der Benutzer dem neuen Schlüssel vertraut.
        own: bool,
    },
    /// Der Schlüssel ist für diesen Server widerrufen (`@revoked` in `known_hosts`): Mit ihm wird nicht verbunden,
    /// auch nicht auf Nachfrage.
    Revoked,
    /// Eine der beiden Dateien ließ sich nicht lesen (keine Rechte, ein Ordner statt der Datei). Darin könnte ein
    /// anderer Schlüssel für den Server stehen oder ein Widerruf – geprüft ist also nichts. Die Rückfrage kommt deshalb
    /// mit der Warnung eines geänderten Schlüssels, nie wie bei einem ersten Kontakt.
    Unreadable {
        /// Die Datei, die sich nicht lesen ließ.
        file: PathBuf,
        /// Warum, in den Worten des Systems (z. B. „Permission denied (os error 13)“) – damit die Warnung es sagen
        /// kann und der Benutzer weiß, was er an der Datei richten muss.
        reason: String,
    },
}

/// Die beiden Dateien.
#[derive(Clone, Debug)]
pub struct HostKeys {
    own: PathBuf,
    openssh: Option<PathBuf>,
}

impl HostKeys {
    /// `own` ist die Datei der App, `openssh` die des Benutzers (falls sie berücksichtigt werden soll).
    pub fn new(own: PathBuf, openssh: Option<PathBuf>) -> Self {
        Self { own, openssh }
    }

    /// Der Text der beiden Dateien, die eigene zuerst (mit `true`), dazu die erste, die sich nicht lesen ließ, mit
    /// dem Grund.
    #[allow(clippy::type_complexity)]
    fn texts(&self) -> (Vec<(&Path, bool, String)>, Option<(&Path, io::Error)>) {
        let mut texts = Vec::new();
        let mut unreadable = None;
        for (path, own) in std::iter::once((&self.own, true)).chain(self.openssh.iter().map(|path| (path, false))) {
            match read(path) {
                Ok(text) => texts.push((path.as_path(), own, text)),
                Err(error) => unreadable = unreadable.or(Some((path.as_path(), error))),
            }
        }

        (texts, unreadable)
    }

    /// Prüft den Schlüssel, den der Server vorgelegt hat.
    pub fn check(&self, host: &str, port: u16, key: &PublicKey) -> Verdict {
        let (texts, unreadable) = self.texts();

        // Ein widerrufener Schlüssel gilt nicht, gleich was sonst über den Server dasteht.
        if texts.iter().any(|(_, _, text)| is_revoked(text, host, port, key)) {
            return Verdict::Revoked;
        }

        // Was die lesbaren Dateien sagen; die eigene hat Vorrang.
        let readable = texts
            .iter()
            .map(|(path, own, text)| check_text(text, path, host, port, key, *own))
            .find(|verdict| *verdict != Verdict::Unknown)
            .unwrap_or(Verdict::Unknown);

        // Ein geänderter Schlüssel bleibt einer, auch wenn eine andere Datei sich nicht lesen lässt: Die Rückfrage nennt
        // dann den bisherigen Fingerabdruck, statt hinter der gewohnten Frage „nicht prüfbar“ zu verschwinden.
        if matches!(readable, Verdict::Changed { .. }) {
            return readable;
        }

        // Sonst ist, was sich nicht lesen lässt, nicht geprüft – auch nicht, wenn die eigene Datei den Schlüssel kennt:
        // In der anderen könnte er widerrufen sein.
        match unreadable {
            Some((file, error)) => Verdict::Unreadable {
                file: file.to_owned(),
                reason: error.to_string(),
            },
            None => readable,
        }
    }

    /// Die Arten von Schlüsseln, die für diesen Server hinterlegt sind (`ssh-ed25519`, `rsa-sha2-512` …). Um sie
    /// bittet der Kern beim Verbinden zuerst: Nur für einen Schlüssel derselben Art lässt sich sagen, ob er sich
    /// geändert hat – böte der Server stattdessen eine andere an, sähe ein ausgetauschter Server aus wie ein
    /// unbekannter.
    pub fn known_algorithms(&self, host: &str, port: u16) -> Vec<russh::keys::Algorithm> {
        let mut known = Vec::new();
        for (_, _, text) in self.texts().0 {
            for (_, key) in recorded(&text, host, port) {
                if !known.contains(&key.algorithm()) {
                    known.push(key.algorithm());
                }
            }
        }

        known
    }

    /// Die Arten von Schlüsseln, die für diesen Server hinterlegt sind, ohne die des vorgelegten: Kennt der Benutzer den
    /// Server unter einem anderen Schlüssel, ist er nicht einfach „unbekannt“.
    pub fn other_types(&self, host: &str, port: u16, key: &PublicKey) -> Vec<String> {
        let shown = key.algorithm();
        self.known_algorithms(host, port)
            .iter()
            .filter(|known| !same_type(known, &shown))
            .map(ToString::to_string)
            .collect()
    }

    /// Stellt die Arten nach vorn, die für diesen Server hinterlegt sind.
    pub fn known_first(&self, host: &str, port: u16, offered: &mut [russh::keys::Algorithm]) {
        let known = self.known_algorithms(host, port);
        offered.sort_by_key(|algorithm| !known.iter().any(|known| same_type(known, algorithm)));
    }

    /// Vertraut dem Schlüssel dauerhaft: entfernt ältere Einträge für diesen Server aus der eigenen Datei und
    /// trägt den neuen ein.
    pub fn trust(&self, host: &str, port: u16, key: &PublicKey) -> io::Result<()> {
        // Rohe Bytes statt Text: Eine Zeile, die kein UTF-8 ist, verhindert das Zustimmen nicht und bleibt byte-genau.
        let bytes = read_bytes(&self.own)?;

        // Die eigene Datei enthält nur Zeilen, die hier geschrieben wurden: „host schlüssel“ bzw.
        // „[host]:port schlüssel“, nie gehashte Namen oder Listen. Deshalb genügt der Vergleich des ersten Worts.
        let name = entry_name(host, port);
        let mut rewritten = Vec::new();
        for line in raw_lines(&bytes) {
            if !is_blank(line) && line.split(|byte| *byte == b' ').next() != Some(name.as_bytes()) {
                rewritten.extend_from_slice(line);
                rewritten.push(b'\n');
            }
        }

        rewritten.extend_from_slice(format!("{name} {}\n", key.to_openssh().map_err(io::Error::other)?).as_bytes());
        write_bytes_atomically(&self.own, &rewritten)
    }

    /// Die Zertifizierungsstellen, die für diesen Server gelten: Zeilen `@cert-authority muster schlüssel` in der
    /// eigenen Datei oder in der des Benutzers. Ohne eine solche Zeile ändert sich nichts – dann bittet der Kern
    /// den Server gar nicht erst um ein Zertifikat.
    pub fn authorities(&self, host: &str, port: u16) -> Vec<PublicKey> {
        // Lässt sich eine der Dateien nicht lesen, gilt keine Stelle: Ein Widerruf könnte gerade dort stehen.
        let (texts, unreadable) = self.texts();
        if unreadable.is_some() {
            return Vec::new();
        }

        let mut found = Vec::new();
        for (_, _, text) in &texts {
            for key in authorities_in(text, host, port) {
                if !found.contains(&key) {
                    found.push(key);
                }
            }
        }

        // Eine widerrufene Stelle beglaubigt nichts mehr (`@revoked` mit ihrem Schlüssel) – gleich in welcher der
        // beiden Dateien der Widerruf steht (Hinweis von Codex).
        found.retain(|key| !texts.iter().any(|(_, _, text)| is_revoked(text, host, port, key)));

        found
    }

    /// Prüft ein Host-Zertifikat: von einer Stelle unterschrieben, die für diesen Server gilt, ein Zertifikat für
    /// Server (nicht für Benutzer), jetzt gültig und für diesen Namen ausgestellt. Der Fehler sagt, woran es lag.
    pub fn check_certificate(&self, host: &str, port: u16, certificate: &Certificate, now: u64) -> Result<(), String> {
        let authorities = self.authorities(host, port);
        if authorities.is_empty() {
            return Err("no certificate authority is known for this server".to_owned());
        }

        if certificate.cert_type() != CertType::Host {
            return Err("the certificate is not a host certificate".to_owned());
        }

        // Ohne Namen gilt ein Zertifikat für jeden Server (so hält es auch OpenSSH); mit Namen muss dieser dabei sein.
        let principals = certificate.valid_principals();
        if !principals.is_empty() && !principals.iter().any(|name| name.eq_ignore_ascii_case(host)) {
            return Err(format!("the certificate is not issued for {host}"));
        }

        let fingerprints: Vec<_> = authorities.iter().map(|key| key.fingerprint(HashAlg::Sha256)).collect();
        certificate
            .validate_at(now, fingerprints.iter())
            .map_err(|error| format!("the certificate does not hold: {error}"))
    }

    /// Trägt eine Zertifizierungsstelle in die eigene Datei ein: Ein Server, auf den `patterns` passt und der ein
    /// Zertifikat dieser Stelle vorzeigt, gilt danach ohne Rückfrage als vertraut. Das ist mehr Vertrauen als ein
    /// einzelner Host-Schlüssel – deshalb nur auf ausdrücklichen Wunsch des Benutzers, nie aus einer fremden Datei.
    /// `key` ist eine Zeile mit einem öffentlichen Schlüssel (`art daten [kommentar]`); ein Kommentar fällt weg.
    pub fn trust_authority(&self, patterns: &str, key: &str) -> Result<KnownHost, AuthorityError> {
        let patterns = authority_patterns(patterns).ok_or(AuthorityError::Patterns)?;
        let key = authority_key(key).ok_or(AuthorityError::Key)?;
        let line = format!(
            "@cert-authority {patterns} {}",
            key.to_openssh().map_err(|_| AuthorityError::Key)?
        );

        // Rohe Bytes statt Text: Eine Zeile, die kein UTF-8 ist, verhindert das Eintragen nicht und bleibt byte-genau.
        let bytes = read_bytes(&self.own).map_err(AuthorityError::File)?;

        // Dieselbe Stelle für dieselben Muster steht nur einmal da.
        let present = raw_lines(&bytes)
            .any(|existing| std::str::from_utf8(existing).is_ok_and(|existing| existing.trim() == line));
        if !present {
            let mut rewritten = bytes;
            if !rewritten.is_empty() && !rewritten.ends_with(b"\n") {
                rewritten.push(b'\n');
            }

            rewritten.extend_from_slice(line.as_bytes());
            rewritten.push(b'\n');
            write_bytes_atomically(&self.own, &rewritten).map_err(AuthorityError::File)?;
        }

        Ok(KnownHost {
            name: patterns,
            algorithm: key.algorithm().to_string(),
            fingerprint: fingerprint(&key),
            authority: true,
        })
    }

    /// Nimmt eine Zertifizierungsstelle wieder aus der eigenen Datei: die Zeile mit genau diesen Mustern und dem
    /// Schlüssel mit diesem Fingerabdruck. `false`, wenn es sie nicht gab.
    pub fn forget_authority(&self, patterns: &str, print: &str) -> io::Result<bool> {
        // Eine fehlende Datei ist leer: Dann gibt es nichts zu entfernen.
        let bytes = read_bytes(&self.own)?;

        let mut rewritten = Vec::new();
        let mut found = false;
        for line in raw_lines(&bytes) {
            let text = String::from_utf8_lossy(line);
            if authority_line(&text).is_some_and(|(named, key)| named == patterns && fingerprint(&key) == print) {
                found = true;
            } else if !is_blank(line) {
                rewritten.extend_from_slice(line);
                rewritten.push(b'\n');
            }
        }

        if found {
            write_bytes_atomically(&self.own, &rewritten)?;
        }

        Ok(found)
    }

    /// Was in der eigenen Datei steht – zum Ansehen: die Server, denen vertraut wird, und die
    /// Zertifizierungsstellen (`authority`). Die Datei des Benutzers (`~/.ssh/known_hosts`) gehört nicht dazu: Sie
    /// wird nur gelesen, und hier ließe sich nichts daraus entfernen. Eine Zeile, die sich nicht lesen lässt, fehlt
    /// in der Liste.
    pub fn list(&self) -> Vec<KnownHost> {
        let Ok(text) = read(&self.own) else {
            return Vec::new();
        };

        text.lines()
            .filter_map(|line| {
                if let Some((patterns, key)) = authority_line(line) {
                    return Some(KnownHost {
                        name: patterns.to_owned(),
                        algorithm: key.algorithm().to_string(),
                        fingerprint: fingerprint(&key),
                        authority: true,
                    });
                }

                let (name, key) = line.trim().split_once(' ')?;
                let key = PublicKey::from_openssh(key).ok()?;
                Some(KnownHost {
                    name: name.to_owned(),
                    algorithm: key.algorithm().to_string(),
                    fingerprint: fingerprint(&key),
                    authority: false,
                })
            })
            .collect()
    }

    /// Vergisst einen Server aus der eigenen Datei: Beim nächsten Verbinden wird wieder nach seinem Schlüssel
    /// gefragt. `name` ist der Eintrag, wie [`list`](Self::list) ihn nennt. `false`, wenn es ihn nicht gab.
    pub fn forget(&self, name: &str) -> io::Result<bool> {
        // Zeilen mit Vermerk sind keine Server: Für eine Zertifizierungsstelle gibt es `forget_authority`.
        if name.starts_with('@') {
            return Ok(false);
        }

        let bytes = read_bytes(&self.own)?;

        let mut rewritten = Vec::new();
        let mut found = false;
        for line in raw_lines(&bytes) {
            if line.split(|byte| *byte == b' ').next() == Some(name.as_bytes()) {
                found = true;
            } else if !is_blank(line) {
                rewritten.extend_from_slice(line);
                rewritten.push(b'\n');
            }
        }

        if found {
            write_bytes_atomically(&self.own, &rewritten)?;
        }

        Ok(found)
    }
}

/// Ein Server, dem in der eigenen `known_hosts` vertraut wird.
#[derive(Clone, Debug, PartialEq, Eq, serde::Serialize)]
pub struct KnownHost {
    /// Der Eintrag, wie er in der Datei steht: `host` oder `[host]:port`.
    pub name: String,
    /// Art des Schlüssels, z. B. `ssh-ed25519`.
    pub algorithm: String,
    /// Fingerabdruck in der Schreibweise von OpenSSH.
    pub fingerprint: String,
    /// Eine Zertifizierungsstelle (`@cert-authority`): `name` sind dann die Muster der Server, für die sie gilt.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub authority: bool,
}

/// Warum sich eine Zertifizierungsstelle nicht eintragen ließ.
#[derive(Debug)]
pub enum AuthorityError {
    /// Die Muster sind leer oder enthalten etwas, das in einer Zeile der Datei nichts zu suchen hat.
    Patterns,
    /// Das ist kein öffentlicher Schlüssel.
    Key,
    /// Die Datei ließ sich nicht lesen oder schreiben.
    File(io::Error),
}

/// So lang darf die Liste der Muster einer Zertifizierungsstelle sein.
pub const MAX_AUTHORITY_PATTERNS: usize = 1024;

/// Die Muster einer Zertifizierungsstelle, wie sie in die Datei kommen: durch Komma getrennt, jedes aus den
/// Zeichen eines Hostnamens samt `*`, `?`, `[host]:port` und `!` davor – und mindestens eines, das nicht verneint.
/// Alles andere (Leerraum, Steuerzeichen, `#`) ergäbe eine andere Zeile, als der Benutzer gesehen hat.
pub fn authority_patterns(patterns: &str) -> Option<String> {
    let patterns = patterns.trim();
    if patterns.is_empty() || patterns.len() > MAX_AUTHORITY_PATTERNS {
        return None;
    }

    let plain = |pattern: &str| {
        !pattern.is_empty()
            && pattern
                .chars()
                .all(|c| c.is_ascii_alphanumeric() || matches!(c, '.' | '-' | '_' | '*' | '?' | ':' | '[' | ']'))
    };
    let mut positive = false;
    for pattern in patterns.split(',') {
        match pattern.strip_prefix('!') {
            Some(negated) if plain(negated) => {}
            None if plain(pattern) => positive = true,
            _ => return None,
        }
    }

    positive.then(|| patterns.to_owned())
}

/// Der öffentliche Schlüssel aus einer Zeile `art daten [kommentar]` – ohne den Kommentar. Ein Zertifikat ist
/// kein Schlüssel einer Stelle.
fn authority_key(line: &str) -> Option<PublicKey> {
    let mut fields = line.split_whitespace();
    let (kind, data) = (fields.next()?, fields.next()?);
    if kind.contains("-cert-") || data.len() > 16 * 1024 {
        return None;
    }

    PublicKey::from_openssh(&format!("{kind} {data}")).ok()
}

/// Liest eine Zeile `@cert-authority muster art daten` der eigenen Datei.
fn authority_line(line: &str) -> Option<(&str, PublicKey)> {
    let mut fields = line.split_whitespace();
    if fields.next() != Some("@cert-authority") {
        return None;
    }

    let (patterns, kind, data) = (fields.next()?, fields.next()?, fields.next()?);
    Some((patterns, PublicKey::from_openssh(&format!("{kind} {data}")).ok()?))
}

/// Fingerabdruck in der Schreibweise von OpenSSH, z. B. `SHA256:abc…`.
pub fn fingerprint(key: &PublicKey) -> String {
    key.fingerprint(HashAlg::Sha256).to_string()
}

// Ein Schlüssel nennt sich „ssh-rsa“, ausgehandelt wird „rsa-sha2-512“: Es ist derselbe.
fn same_type(one: &russh::keys::Algorithm, other: &russh::keys::Algorithm) -> bool {
    use russh::keys::Algorithm::Rsa;

    one == other || matches!((one, other), (Rsa { .. }, Rsa { .. }))
}

fn entry_name(host: &str, port: u16) -> String {
    if port == 22 {
        host.to_owned()
    } else {
        format!("[{host}]:{port}")
    }
}

/// Ob eine Liste von Mustern aus `known_hosts` (`*.example.org,!alt.example.org`, `[host]:2222`) auf den Server
/// passt. Bei einem anderen Port als 22 zählt `[host]:port` – und, wie bei OpenSSH, auch der bloße Name.
fn authority_applies(patterns: &str, host: &str, port: u16) -> bool {
    let bracketed = format!("[{host}]:{port}");
    let names: Vec<&str> = if port == 22 {
        vec![host]
    } else {
        vec![bracketed.as_str(), host]
    };
    let matches = |pattern: &str| names.iter().any(|name| glob(pattern.as_bytes(), name.as_bytes()));

    let mut applies = false;
    for pattern in patterns.split(',').filter(|pattern| !pattern.is_empty()) {
        match pattern.strip_prefix('!') {
            // Eine Verneinung, die passt, schließt den Server aus – was sonst noch in der Liste steht, zählt nicht.
            Some(negated) if matches(negated) => return false,
            Some(_) => {}
            None => applies |= matches(pattern),
        }
    }

    applies
}

/// `*` für beliebig viele Zeichen, `?` für eines; Groß- und Kleinschreibung zählt bei Hostnamen nicht.
///
/// Ohne Rekursion und mit nur einem Punkt zum Zurückgehen: dem letzten `*`. Passt es danach nicht, schluckt er ein Zeichen mehr;
/// ein früherer `*` muss es nie, denn was der spätere nicht deckt, deckte auch er nicht. So bleibt es bei Länge mal Länge – vorher
/// wuchs es mit vielen `*` (eine eigene Datei, nur des Benutzers) über jede Grenze.
fn glob(pattern: &[u8], name: &[u8]) -> bool {
    let (mut at, mut on) = (0, 0);
    // Wo der letzte `*` stand und ab welchem Zeichen des Namens er zuletzt versucht wurde.
    let mut star: Option<(usize, usize)> = None;
    while on < name.len() {
        match pattern.get(at) {
            Some(b'*') => {
                star = Some((at, on));
                at += 1;
            }
            Some(wanted) if *wanted == b'?' || wanted.eq_ignore_ascii_case(&name[on]) => {
                at += 1;
                on += 1;
            }
            _ => match star {
                Some((star_at, from)) => {
                    star = Some((star_at, from + 1));
                    (at, on) = (star_at + 1, from + 1);
                }
                None => return false,
            },
        }
    }

    pattern[at..].iter().all(|&rest| rest == b'*')
}

/// Die rohen Bytes einer `known_hosts`. Eine fehlende Datei ist leer; was sich sonst nicht lesen lässt, ist ein Fehler.
fn read_bytes(path: &Path) -> io::Result<Vec<u8>> {
    match fs::read(path) {
        Ok(bytes) => Ok(bytes),
        Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(Vec::new()),
        Err(error) => Err(error),
    }
}

/// Die Zeilen einer Datei als rohe Bytes, ohne ihr Zeilenende (`\n` oder `\r\n`) – wie `str::lines`, nur ohne
/// Nicht-UTF-8 zu verändern.
fn raw_lines(bytes: &[u8]) -> impl Iterator<Item = &[u8]> {
    let trimmed = bytes.strip_suffix(b"\n").unwrap_or(bytes);
    trimmed
        .split(|byte| *byte == b'\n')
        .skip(usize::from(bytes.is_empty()))
        .map(|line| line.strip_suffix(b"\r").unwrap_or(line))
}

/// Ob eine rohe Zeile nur aus Leerraum besteht; Bytes, die kein UTF-8 sind, sind nie leer.
fn is_blank(line: &[u8]) -> bool {
    std::str::from_utf8(line).is_ok_and(|text| text.trim().is_empty())
}

/// Der Text einer `known_hosts`. Eine fehlende Datei ist leer; was sich sonst nicht lesen lässt, ist ein Fehler, nie
/// eine leere Datei. Bytes, die kein UTF-8 sind (ein Kommentar in Latin-1), verderben nur ihre eigene Zeile – vorher
/// sah deshalb die ganze Datei leer aus.
fn read(path: &Path) -> io::Result<String> {
    Ok(String::from_utf8_lossy(&read_bytes(path)?).into_owned())
}

/// Die Stellen in diesem Text, deren Zeile `@cert-authority muster art schlüssel` auf den Server passt – ohne Rücksicht auf einen
/// Widerruf (den prüft [`HostKeys::authorities`] über beide Dateien).
fn authorities_in<'a>(text: &'a str, host: &'a str, port: u16) -> impl Iterator<Item = PublicKey> + 'a {
    text.lines().filter_map(move |line| {
        let mut fields = line.split_whitespace();
        if fields.next() != Some("@cert-authority") {
            return None;
        }

        let (patterns, kind, data) = (fields.next()?, fields.next()?, fields.next()?);
        if !authority_applies(patterns, host, port) {
            return None;
        }

        PublicKey::from_openssh(&format!("{kind} {data}")).ok()
    })
}

/// Ob der Schlüssel in diesem Text für den Server widerrufen ist: eine Zeile `@revoked <Muster> <Art> <Schlüssel>`,
/// deren Muster auf den Server passen (auch `*`) und deren Schlüssel der vorgelegte ist.
fn is_revoked(text: &str, host: &str, port: u16, key: &PublicKey) -> bool {
    text.lines().any(|line| {
        let mut fields = line.split_whitespace();
        if fields.next() != Some("@revoked") {
            return false;
        }

        let (Some(patterns), Some(kind), Some(data)) = (fields.next(), fields.next(), fields.next()) else {
            return false;
        };
        // Erst der Schlüssel, dann die Muster: Das Lesen des Schlüssels ist billiger als der Vergleich der Muster.
        PublicKey::from_openssh(&format!("{kind} {data}")).is_ok_and(|revoked| revoked.key_data() == key.key_data())
            && authority_applies(patterns, host, port)
    })
}

/// Die Schlüssel, die in diesem Text für den Server stehen, mit ihrer Zeile (ab 1, jede Zeile zählt).
///
/// So wie `known_host_keys_path` von russh sie fände, nur ohne Datei und ohne deren Schwächen: Die Bibliothek
/// übergeht eine Zeile mit zwei Leerzeichen oder einem Tabulator zwischen den Feldern und gibt bei einer Art von
/// Schlüssel, die sie nicht kennt, gleich die ganze Datei auf – der Server gälte dann als unbekannt, und ein
/// ausgetauschter Schlüssel sähe aus wie ein erster Kontakt. Früher las der Kern deshalb eine bereinigte Kopie aus
/// dem Temp-Ordner; deren Name ließ sich vorhersagen, und wer ihn unter Linux in /tmp zuerst belegte, machte aus
/// „geändert“ wieder „unbekannt“. Jetzt geschieht alles im Speicher. Dass es dasselbe ergibt wie die Bibliothek auf
/// der bereinigten Fassung, prüft ein Zufallstest (`the_entries_are_what_russh_finds`).
///
/// Kommentare, Leerzeilen, Zeilen mit Vermerk (`@cert-authority`, `@revoked`) und Zeilen ohne lesbaren Schlüssel
/// sind keine Einträge. Namen vergleicht russh genau (auch Groß und Klein), ohne Muster und ohne Verneinung –
/// gehasht (`|1|salz|hash`) oder im Klartext, `[host]:port` für einen anderen Port als 22. Der Kern sucht dazu den
/// kleingeschriebenen Namen, wie OpenSSH; der Zufallstest vergleicht mit russh für beide Namen.
fn recorded(text: &str, host: &str, port: u16) -> Vec<(usize, PublicKey)> {
    // Wie geschrieben und klein: OpenSSH schreibt und sucht den Namen klein, die App trug ihn früher auch mit
    // Großbuchstaben ein. Nie weniger Treffer als mit dem Namen allein.
    let name = entry_name(host, port);
    let lower = entry_name(&host.to_ascii_lowercase(), port);
    text.lines()
        .enumerate()
        .filter_map(|(index, line)| {
            let fields: Vec<&str> = line.split_whitespace().collect();
            let [hosts, kind, data, ..] = fields.as_slice() else {
                return None;
            };
            if hosts.starts_with(['#', '@']) || !(listed(&name, hosts) || (lower != name && listed(&lower, hosts))) {
                return None;
            }

            Some((index + 1, PublicKey::from_openssh(&format!("{kind} {data}")).ok()?))
        })
        .collect()
}

/// Für die Zufallstests (`fuzzing::known_hosts`): eine `known_hosts` lesen wie beim Verbinden – Einträge, Stellen
/// (`@cert-authority`) und Widerrufe (`@revoked`, mit einem festen Schlüssel und mit jeder gefundenen Stelle). Was gefunden
/// wird, steht auf einer Zeile, die es gibt.
pub(crate) fn exercise(text: &str) {
    let lines = text.lines().count();
    let fixed = PublicKey::from(russh::keys::ssh_key::public::Ed25519PublicKey([7; 32]));
    for (host, port) in [
        ("example.org", 22),
        ("example.org", 2222),
        ("localhost", 13265),
        ("", 22),
    ] {
        for (line, _) in recorded(text, host, port) {
            assert!((1..=lines).contains(&line), "line {line} of {lines}");
        }

        let _ = is_revoked(text, host, port, &fixed);
        for authority in authorities_in(text, host, port) {
            let _ = is_revoked(text, host, port, &authority);
        }
    }
}

/// Ob `name` (`host` oder `[host]:port`) in der Liste der Namen einer Zeile steht – genau wie `match_hostname` in
/// russh 0.65: jeder Eintrag durch Komma getrennt, gehasht als `|1|salz|hash` (HMAC-SHA1 über den Namen, Base64 wie
/// dort), sonst Zeichen für Zeichen gleich.
fn listed(name: &str, hosts: &str) -> bool {
    use data_encoding::BASE64_MIME;
    use hmac::{Hmac, KeyInit, Mac};

    hosts.split(',').any(|entry| match entry.strip_prefix("|1|") {
        Some(hashed) => {
            let mut parts = hashed.split('|');
            let (Some(Ok(salt)), Some(Ok(hash))) = (
                parts.next().map(|part| BASE64_MIME.decode(part.as_bytes())),
                parts.next().map(|part| BASE64_MIME.decode(part.as_bytes())),
            ) else {
                return false;
            };
            Hmac::<sha1::Sha1>::new_from_slice(&salt)
                .is_ok_and(|mac| mac.chain_update(name).verify_slice(&hash).is_ok())
        }
        None => entry == name,
    })
}

fn check_text(text: &str, path: &Path, host: &str, port: u16, key: &PublicKey, own: bool) -> Verdict {
    let known = recorded(text, host, port);

    if known.iter().any(|(_, recorded)| recorded.key_data() == key.key_data()) {
        return Verdict::Trusted;
    }

    match known
        .iter()
        .find(|(_, recorded)| recorded.algorithm() == key.algorithm())
    {
        Some((line, recorded)) => Verdict::Changed {
            file: path.to_owned(),
            line: *line,
            previous: fingerprint(recorded),
            own,
        },
        None => Verdict::Unknown,
    }
}

#[cfg(test)]
mod tests {
    use russh::keys::PrivateKey;
    use russh::keys::known_hosts::learn_known_hosts_path;
    use russh::keys::ssh_key::private::Ed25519Keypair;

    use super::*;

    fn key(seed: u8) -> PublicKey {
        PrivateKey::from(Ed25519Keypair::from_seed(&[seed; 32]))
            .public_key()
            .clone()
    }

    fn files(name: &str) -> (HostKeys, PathBuf, PathBuf) {
        let directory = std::env::temp_dir().join(format!(
            "nexus-core-hostkeys-{}-{name}-{}",
            std::process::id(),
            crate::profiles::unix_now()
        ));
        fs::create_dir_all(&directory).unwrap();
        let own = directory.join("known_hosts");
        let openssh = directory.join("openssh_known_hosts");
        (HostKeys::new(own.clone(), Some(openssh.clone())), own, openssh)
    }

    fn line(host: &str, key: &PublicKey) -> String {
        format!("{host} {}", key.to_openssh().unwrap())
    }

    #[test]
    fn one_line_the_library_cannot_read_does_not_hide_the_others() {
        // Zwei Leerzeichen, ein Tabulator, eine unbekannte Art von Schlüssel, Unsinn: Früher galt der Server dann
        // als unbekannt – und ein ausgetauschter Schlüssel sah aus wie ein erster Kontakt.
        let (hosts, _, openssh) = files("unreadable-line");
        let text = format!(
            "# Kommentar\nother.org  {}\nbroken line without a key\nweird.org ssh-future AAAAB3NzaC1yc2E=\n{}\nexample.org\t{}\n",
            key(9).to_openssh().unwrap(),
            line("another.org", &key(8)),
            key(1).to_openssh().unwrap()
        );
        fs::write(&openssh, text).unwrap();

        assert_eq!(hosts.check("example.org", 22, &key(1)), Verdict::Trusted);
        assert_eq!(hosts.check("other.org", 22, &key(9)), Verdict::Trusted);
        assert_eq!(
            hosts.check("example.org", 22, &key(2)),
            Verdict::Changed {
                file: openssh,
                // Die Zeile in der Datei des Benutzers, nicht in der bereinigten Fassung.
                line: 6,
                previous: fingerprint(&key(1)),
                own: false,
            }
        );
        assert_eq!(hosts.check("unknown.org", 22, &key(1)), Verdict::Unknown);
    }

    #[test]
    fn a_file_planted_in_the_temp_folder_does_not_make_a_changed_key_unknown() {
        // Früher las der Kern eine bereinigte Kopie aus dem Temp-Ordner, unter einem Namen, den jeder vorhersagen
        // konnte (`nexusssh-known-hosts-<pid>-<n>`). Unter Linux gehört /tmp allen: Lag dort schon etwas unter dem
        // Namen, gab es keine Kopie – und ein ausgetauschter Schlüssel sah aus wie ein erster Kontakt.
        let (hosts, _, openssh) = files("planted");
        fs::write(&openssh, format!("example.org  {}\n", key(1).to_openssh().unwrap())).unwrap();
        let planted: Vec<PathBuf> = (0..256)
            .map(|number| std::env::temp_dir().join(format!("nexusssh-known-hosts-{}-{number}", std::process::id())))
            .filter(|path| fs::create_dir(path).is_ok())
            .collect();

        let verdict = hosts.check("example.org", 22, &key(2));
        for path in &planted {
            let _ = fs::remove_dir(path);
        }

        assert!(
            matches!(
                verdict,
                Verdict::Changed {
                    line: 1,
                    own: false,
                    ..
                }
            ),
            "{verdict:?}"
        );
    }

    #[test]
    fn a_known_hosts_file_that_cannot_be_read_never_looks_empty() {
        // Ein Ordner statt der Datei: lesen geht nicht – unter Windows wie unter Linux. Darin könnte ein anderer
        // Schlüssel für den Server stehen; „unbekannt“ wäre eine Entwarnung, die niemand geprüft hat.
        let (hosts, own, openssh) = files("unreadable-file");
        fs::create_dir_all(&openssh).unwrap();
        let unreadable = |verdict: Verdict| matches!(verdict, Verdict::Unreadable { file, reason } if file == openssh && !reason.is_empty());
        assert!(unreadable(hosts.check("example.org", 22, &key(2))));

        // Auch ein Schlüssel, dem die App vertraut, ist dann nicht geprüft: In der anderen Datei könnte er
        // widerrufen sein. Ein Widerruf, der sich lesen lässt, gilt trotzdem.
        hosts.trust("example.org", 22, &key(1)).unwrap();
        assert!(unreadable(hosts.check("example.org", 22, &key(1))));
        let mut text = fs::read_to_string(&own).unwrap();
        text.push_str(&format!("@revoked * {}\n", key(7).to_openssh().unwrap()));
        text.push_str(&format!(
            "@cert-authority *.example.org {}\n",
            key(8).to_openssh().unwrap()
        ));
        fs::write(&own, text).unwrap();
        assert_eq!(hosts.check("example.org", 22, &key(7)), Verdict::Revoked);

        // Keine Zertifizierungsstelle gilt, solange ein Widerruf ungelesen bleibt.
        assert!(hosts.authorities("web.example.org", 22).is_empty());
        fs::remove_dir(&openssh).unwrap();
        assert_eq!(hosts.authorities("web.example.org", 22), [key(8)]);
        assert_eq!(hosts.check("example.org", 22, &key(1)), Verdict::Trusted);

        // Die eigene Datei genauso – ohne Datei des Benutzers.
        let alone = HostKeys::new(openssh.clone(), None);
        fs::create_dir_all(&openssh).unwrap();
        assert!(unreadable(alone.check("example.org", 22, &key(2))));
    }

    /// Zufall mit festem Anfang, ohne weitere Abhängigkeit (xorshift).
    struct Dice(u64);

    impl Dice {
        fn pick<'a, T>(&mut self, choices: &'a [T]) -> &'a T {
            self.0 ^= self.0 << 13;
            self.0 ^= self.0 >> 7;
            self.0 ^= self.0 << 17;
            &choices[(self.0 % choices.len() as u64) as usize]
        }
    }

    /// Wie der Kern eine Datei früher bereinigte, bevor er sie russh als Kopie zu lesen gab: jede Zeile an ihrer
    /// Stelle, mit einfachen Leerzeichen, leer, wenn sie kein Eintrag mit lesbarem Schlüssel ist.
    fn cleaned(text: &str) -> String {
        text.lines()
            .map(|line| {
                let fields: Vec<&str> = line.split_whitespace().collect();
                match fields.as_slice() {
                    [first, ..] if first.starts_with(['#', '@']) => "\n".to_owned(),
                    [hosts, kind, data, ..] if PublicKey::from_openssh(&format!("{kind} {data}")).is_ok() => {
                        format!("{hosts} {kind} {data}\n")
                    }
                    _ => "\n".to_owned(),
                }
            })
            .collect()
    }

    /// Ein gehashter Name, wie `ssh-keygen -H` ihn schreibt.
    fn hashed(name: &str, salt: &[u8]) -> String {
        use data_encoding::BASE64;
        use hmac::{Hmac, KeyInit, Mac};

        let hash = Hmac::<sha1::Sha1>::new_from_slice(salt)
            .unwrap()
            .chain_update(name)
            .finalize()
            .into_bytes();
        format!("|1|{}|{}", BASE64.encode(salt), BASE64.encode(&hash))
    }

    #[test]
    fn the_entries_are_what_russh_finds() {
        // Was der Kern im Speicher findet, ist genau, was `known_host_keys_path` in der bereinigten Kopie fand –
        // Zeile, Schlüssel, Reihenfolge –, über viele zufällige Dateien: Namen genau, gehasht (richtig, falsches
        // Salz, kaputt), mit Port, Groß und Klein, Muster und Verneinung (die russh nicht kennt), Listen,
        // Kommentare, Vermerke, Tabulatoren, doppelte Leerzeichen, CRLF, unlesbare und fremde Schlüssel.
        let (_, _, path) = files("differential");
        let rsa = PublicKey::from_openssh(RSA).unwrap();
        let ed = key(3).to_openssh().unwrap();
        let ed_blob = ed.split(' ').nth(1).unwrap().to_owned();
        let keys = [
            key(1).to_openssh().unwrap(),
            key(2).to_openssh().unwrap(),
            rsa.to_openssh().unwrap(),
            "ssh-ed25519 AAAA".to_owned(),
            "ssh-future AAAAB3NzaC1yc2E=".to_owned(),
            format!("ssh-rsa {ed_blob}"),
            "ssh-ed25519".to_owned(),
        ];
        let targets = [
            ("example.org", 22),
            ("example.org", 2222),
            ("Example.org", 22),
            ("10.0.0.1", 22),
        ];
        let names = [
            "example.org".to_owned(),
            "Example.org".to_owned(),
            "EXAMPLE.ORG".to_owned(),
            "[example.org]:2222".to_owned(),
            "[example.org]:22".to_owned(),
            "example.org:2222".to_owned(),
            "10.0.0.1".to_owned(),
            "other.org".to_owned(),
            "*.org".to_owned(),
            "*".to_owned(),
            "!example.org".to_owned(),
            "exam?le.org".to_owned(),
            String::new(),
            hashed("example.org", b"salt-one-20-bytes!!!"),
            hashed("[example.org]:2222", b"another salt"),
            hashed("10.0.0.1", b"s"),
            hashed("other.org", b"salt-one-20-bytes!!!"),
            "|1|bm90IHRoZSBzYWx0|AAAA".to_owned(),
            "|1|***|***".to_owned(),
            "|1|".to_owned(),
            "|2|abc|def".to_owned(),
            format!("{}|extra", hashed("example.org", b"x")),
        ];
        let gaps = [" ", " ", " ", "  ", "\t", " \t "];
        let ends = ["\n", "\n", "\n", "\r\n", " comment\n", "\tcomment words\n"];

        let mut dice = Dice(0x9e37_79b9_7f4a_7c15);
        let mut found = 0;
        for _ in 0..3000 {
            let mut text = String::new();
            for _ in 0..*dice.pick(&[0, 1, 3, 6, 9]) {
                match *dice.pick(&[0, 0, 0, 0, 1, 2, 3, 4, 5]) {
                    0 => {
                        let count = *dice.pick(&[1, 1, 2, 3]);
                        let hosts: Vec<&str> = (0..count).map(|_| dice.pick(&names).as_str()).collect();
                        let key = dice.pick(&keys);
                        let gap = dice.pick(&gaps);
                        let lead = dice.pick(&["", "", "", " "]);
                        text.push_str(&format!(
                            "{lead}{}{gap}{}{}",
                            hosts.join(","),
                            key.replacen(' ', gap, 1),
                            dice.pick(&ends)
                        ));
                    }
                    1 => text.push_str(&format!("# {} {}\n", dice.pick(&names), dice.pick(&keys))),
                    2 => text.push_str(&format!("@revoked {} {}\n", dice.pick(&names), dice.pick(&keys))),
                    3 => text.push_str(&format!("@cert-authority {} {}\n", dice.pick(&names), dice.pick(&keys))),
                    4 => text.push_str(dice.pick(&["\n", "   \n", "\t\n", "broken\n", "a b\n"])),
                    _ => text.push_str(dice.pick(&names)),
                }
            }

            fs::write(&path, cleaned(&text)).unwrap();
            for (host, port) in targets {
                // Was russh für den Namen findet und für den kleingeschriebenen (wie OpenSSH sucht), je Zeile einmal.
                let mut theirs = Vec::new();
                for name in [host.to_owned(), host.to_ascii_lowercase()] {
                    theirs.extend(
                        russh::keys::known_hosts::known_host_keys_path(&name, port, &path)
                            .unwrap_or_else(|error| panic!("{error} for {text:?}")),
                    );
                }
                theirs.sort_by_key(|(line, _)| *line);
                theirs.dedup_by_key(|(line, _)| *line);
                let ours = recorded(&text, host, port);
                assert_eq!(ours, theirs, "{host}:{port} in {text:?}");
                found += ours.len();
            }
        }

        // Der Test prüft wirklich Treffer, nicht nur leere Listen.
        assert!(found > 500, "{found}");
    }

    #[test]
    fn a_changed_key_in_a_readable_file_is_not_hidden_behind_an_unreadable_one() {
        // Die eigene Liste kennt key(1), der Server zeigt key(2), ~/.ssh/known_hosts lässt sich nicht lesen: Das ist ein
        // geänderter Schlüssel, samt dem bisherigen Fingerabdruck – nicht die gewohnte Frage „nicht prüfbar“, nach der
        // ein Zustimmen den alten Eintrag stillschweigend ersetzte.
        let (hosts, own, openssh) = files("changed-over-unreadable");
        fs::create_dir_all(&openssh).unwrap();
        hosts.trust("example.org", 22, &key(1)).unwrap();
        assert_eq!(
            hosts.check("example.org", 22, &key(2)),
            Verdict::Changed {
                file: own,
                line: 1,
                previous: fingerprint(&key(1)),
                own: true,
            }
        );

        // Umgekehrt: Die eigene Datei lässt sich nicht lesen, die des Benutzers kennt key(1).
        let (_, own, openssh) = files("changed-over-unreadable-own");
        fs::create_dir_all(&own).unwrap();
        fs::write(&openssh, format!("{}\n", line("example.org", &key(1)))).unwrap();
        let reverse = HostKeys::new(own, Some(openssh.clone()));
        assert_eq!(
            reverse.check("example.org", 22, &key(2)),
            Verdict::Changed {
                file: openssh,
                line: 1,
                previous: fingerprint(&key(1)),
                own: false,
            }
        );
    }

    #[test]
    fn the_host_counts_as_written_and_in_lower_case_like_openssh() {
        // OpenSSH schreibt und sucht den Namen klein. Ein Profil mit „Example.ORG“ findet den Eintrag trotzdem, gehasht
        // wie im Klartext; was die App selbst mit Großbuchstaben eingetragen hat, gilt weiter.
        let (hosts, _, openssh) = files("lower-case");
        fs::write(
            &openssh,
            format!(
                "{}\n{} {}\n",
                line("example.org", &key(1)),
                hashed("[web.example.org]:2222", b"salt"),
                key(2).to_openssh().unwrap()
            ),
        )
        .unwrap();
        assert_eq!(hosts.check("Example.ORG", 22, &key(1)), Verdict::Trusted);
        assert_eq!(hosts.check("WEB.example.org", 2222, &key(2)), Verdict::Trusted);
        assert!(matches!(
            hosts.check("Example.ORG", 22, &key(3)),
            Verdict::Changed { line: 1, .. }
        ));

        hosts.trust("Mixed.Example.org", 22, &key(3)).unwrap();
        assert_eq!(hosts.check("Mixed.Example.org", 22, &key(3)), Verdict::Trusted);
    }

    #[test]
    fn trusting_works_on_an_own_file_with_a_line_that_is_not_utf8() {
        let (hosts, own, _) = files("trust-latin1");
        let mut text = b"# caf\xe9\n".to_vec();
        text.extend_from_slice(format!("{}\n", line("other.org", &key(4))).as_bytes());
        fs::write(&own, text).unwrap();

        hosts.trust("example.org", 22, &key(1)).unwrap();
        assert_eq!(hosts.check("example.org", 22, &key(1)), Verdict::Trusted);
        assert_eq!(hosts.check("other.org", 22, &key(4)), Verdict::Trusted);
    }

    #[test]
    fn bytes_that_are_not_utf8_spoil_only_their_own_line() {
        // Ein Kommentar in Latin-1 ließ früher die ganze Datei leer aussehen – samt Widerruf.
        let (hosts, _, openssh) = files("latin1");
        let mut text = b"# caf\xe9\n".to_vec();
        text.extend_from_slice(format!("{}\n", line("example.org", &key(1))).as_bytes());
        text.extend_from_slice(format!("@revoked * {}\n", key(7).to_openssh().unwrap()).as_bytes());
        fs::write(&openssh, text).unwrap();

        assert!(
            matches!(
                hosts.check("example.org", 22, &key(2)),
                Verdict::Changed { line: 2, .. }
            ),
            "{:?}",
            hosts.check("example.org", 22, &key(2))
        );
        assert_eq!(hosts.check("example.org", 22, &key(1)), Verdict::Trusted);
        assert_eq!(hosts.check("example.org", 22, &key(7)), Verdict::Revoked);
    }

    #[test]
    fn a_revoked_key_is_never_accepted() {
        let (hosts, own, openssh) = files("revoked");
        fs::write(
            &openssh,
            format!(
                "@revoked * {}\n@revoked [gate.example.org]:2222 {}\n",
                key(7).to_openssh().unwrap(),
                key(6).to_openssh().unwrap()
            ),
        )
        .unwrap();

        // Für jeden Server widerrufen – auch wenn derselbe Schlüssel als vertraut eingetragen ist.
        assert_eq!(hosts.check("example.org", 22, &key(7)), Verdict::Revoked);
        fs::write(&own, format!("{}\n", line("example.org", &key(7)))).unwrap();
        assert_eq!(hosts.check("example.org", 22, &key(7)), Verdict::Revoked);

        // Nur für den genannten Server und nur dieser Schlüssel.
        assert_eq!(hosts.check("gate.example.org", 2222, &key(6)), Verdict::Revoked);
        assert_eq!(hosts.check("elsewhere.org", 22, &key(6)), Verdict::Unknown);
        assert_eq!(hosts.check("gate.example.org", 2222, &key(5)), Verdict::Unknown);
    }

    #[test]
    fn the_kinds_of_key_known_for_a_server_are_named() {
        let (hosts, _, openssh) = files("algorithms");
        assert!(hosts.known_algorithms("example.org", 22).is_empty());

        hosts.trust("example.org", 22, &key(1)).unwrap();
        fs::write(&openssh, format!("{}\n", line("other.org", &key(2)))).unwrap();
        assert_eq!(hosts.known_algorithms("example.org", 22), [key(1).algorithm()]);
        assert_eq!(hosts.known_algorithms("other.org", 22), [key(2).algorithm()]);
        assert!(hosts.known_algorithms("third.org", 22).is_empty());
    }

    const RSA: &str = "ssh-rsa AAAAB3NzaC1yc2EAAAADAQABAAABAQDXRPiQ9QnspNk5KLrUsbaalP+0oMYtl/fSq25IqYjiaIrCFn8qyMktlp7w6VnIZljSiX7PpuMU7Ky7BUpxHZGfJBIJzZxsqF5JsRY9SUOpr9623CVifrAbSe01tvKUU00EclRDRe/Wu1U+e5xEY3m2pM+DHH8wB2JaLHJGHBCI1mZ4RATJE9AvrcaAPws37/TcG87Sy//05CsRzGC2vZGzQi3a8xVzYNAeqtiwucGzP9u5+I/xlGBZ3LRVKlzEl59pCR6tlyteED2CKnJqMIQWWWbfWqjlh3wa6HyadJD36zXwGlshP/ELc01eRabRHkfZmjy5aeOGmz5jG3IzxgMX";

    #[test]
    fn a_key_of_another_kind_is_told_from_an_unknown_server() {
        let (hosts, _, _) = files("other-kind");
        let rsa = PublicKey::from_openssh(RSA).unwrap();
        assert!(hosts.other_types("example.org", 22, &key(1)).is_empty());
        hosts.trust("example.org", 22, &rsa).unwrap();

        // Der Server legt Ed25519 vor, bekannt ist er unter RSA: unbekannt ist nur der Schlüssel.
        assert_eq!(hosts.check("example.org", 22, &key(1)), Verdict::Unknown);
        assert_eq!(hosts.other_types("example.org", 22, &key(1)), ["ssh-rsa"]);
        assert!(hosts.other_types("other.org", 22, &key(1)).is_empty());
        assert!(hosts.other_types("example.org", 22, &rsa).is_empty());
    }

    #[test]
    fn the_known_kind_is_asked_for_first_also_rsa() {
        use russh::keys::Algorithm;

        let (hosts, _, _) = files("known-first");
        let offered = || {
            vec![
                Algorithm::Ed25519,
                Algorithm::Rsa {
                    hash: Some(HashAlg::Sha512),
                },
                Algorithm::Rsa {
                    hash: Some(HashAlg::Sha256),
                },
            ]
        };
        let mut order = offered();
        hosts.known_first("example.org", 22, &mut order);
        assert_eq!(order, offered());

        hosts
            .trust("example.org", 22, &PublicKey::from_openssh(RSA).unwrap())
            .unwrap();
        hosts.known_first("example.org", 22, &mut order);
        assert_eq!(order[2], Algorithm::Ed25519);
        assert_eq!(
            order[0],
            Algorithm::Rsa {
                hash: Some(HashAlg::Sha512)
            }
        );
    }

    #[test]
    fn an_unseen_server_is_unknown() {
        let (hosts, _, _) = files("unknown");
        assert_eq!(hosts.check("example.org", 22, &key(1)), Verdict::Unknown);
    }

    #[test]
    fn a_trusted_key_is_recognised_for_its_host_and_port_only() {
        let (hosts, _, _) = files("trusted");
        hosts.trust("example.org", 2222, &key(1)).unwrap();

        assert_eq!(hosts.check("example.org", 2222, &key(1)), Verdict::Trusted);
        assert_eq!(hosts.check("example.org", 22, &key(1)), Verdict::Unknown);
        assert_eq!(hosts.check("other.org", 2222, &key(1)), Verdict::Unknown);
    }

    #[test]
    fn a_different_key_for_a_known_server_is_reported_as_changed() {
        let (hosts, own, _) = files("changed");
        hosts.trust("example.org", 22, &key(1)).unwrap();

        assert_eq!(
            hosts.check("example.org", 22, &key(2)),
            Verdict::Changed {
                file: own,
                line: 1,
                previous: fingerprint(&key(1)),
                own: true,
            }
        );
    }

    #[test]
    fn the_users_openssh_file_counts_but_is_never_written() {
        let (hosts, own, openssh) = files("openssh");
        learn_known_hosts_path("example.org", 22, &key(1), &openssh).unwrap();
        let before = fs::read_to_string(&openssh).unwrap();

        assert_eq!(hosts.check("example.org", 22, &key(1)), Verdict::Trusted);
        // Der alte Eintrag steht in der Datei des Benutzers – das sagt das Urteil, samt dem Fingerabdruck dort.
        // (Zeile 2: russh beginnt eine neue Datei mit einer Leerzeile.)
        assert_eq!(
            hosts.check("example.org", 22, &key(2)),
            Verdict::Changed {
                file: openssh.clone(),
                line: 2,
                previous: fingerprint(&key(1)),
                own: false,
            }
        );

        hosts.trust("example.org", 22, &key(2)).unwrap();
        assert_eq!(fs::read_to_string(&openssh).unwrap(), before);
        assert!(own.exists());
    }

    #[test]
    fn trusted_servers_can_be_listed_and_forgotten_one_by_one() {
        let (hosts, own, openssh) = files("list");
        assert!(hosts.list().is_empty());
        assert!(!hosts.forget("example.org").unwrap());

        learn_known_hosts_path("only-openssh.org", 22, &key(9), &openssh).unwrap();
        hosts.trust("example.org", 22, &key(1)).unwrap();
        hosts.trust("example.org", 2222, &key(2)).unwrap();

        // Nur die eigene Datei – die des Benutzers wird gelesen, aber hier weder gezeigt noch geändert.
        let listed = hosts.list();
        assert_eq!(
            listed.iter().map(|host| host.name.as_str()).collect::<Vec<_>>(),
            ["example.org", "[example.org]:2222"]
        );
        assert_eq!(listed[0].algorithm, "ssh-ed25519");
        assert_eq!(listed[0].fingerprint, fingerprint(&key(1)));

        assert!(hosts.forget("[example.org]:2222").unwrap());
        assert_eq!(hosts.check("example.org", 2222, &key(2)), Verdict::Unknown);
        assert_eq!(hosts.check("example.org", 22, &key(1)), Verdict::Trusted);
        assert_eq!(fs::read_to_string(&own).unwrap().lines().count(), 1);
        assert!(!hosts.forget("[example.org]:2222").unwrap());
        assert_eq!(hosts.check("only-openssh.org", 22, &key(9)), Verdict::Trusted);

        // Eine Zeile, die kein Schlüssel ist, fehlt in der Liste, statt sie zu sprengen.
        fs::write(&own, format!("{}broken line\n", fs::read_to_string(&own).unwrap())).unwrap();
        assert_eq!(hosts.list().iter().filter(|entry| !entry.authority).count(), 1);
    }

    #[test]
    fn trusting_a_changed_key_overrides_the_old_entries() {
        let (hosts, own, openssh) = files("override");
        learn_known_hosts_path("example.org", 22, &key(1), &openssh).unwrap();
        hosts.trust("example.org", 22, &key(2)).unwrap();
        hosts.trust("other.org", 22, &key(4)).unwrap();

        // Die eigene Datei hat Vorrang vor der von OpenSSH …
        assert_eq!(hosts.check("example.org", 22, &key(2)), Verdict::Trusted);

        // … und ein erneuter Wechsel ersetzt den eigenen Eintrag, statt einen zweiten anzulegen.
        hosts.trust("example.org", 22, &key(3)).unwrap();
        assert_eq!(hosts.check("example.org", 22, &key(3)), Verdict::Trusted);
        assert!(matches!(
            hosts.check("example.org", 22, &key(2)),
            Verdict::Changed { .. }
        ));
        assert_eq!(hosts.check("other.org", 22, &key(4)), Verdict::Trusted);
        assert_eq!(fs::read_to_string(own).unwrap().lines().count(), 2);
    }

    #[test]
    fn fingerprints_look_like_openssh() {
        assert!(fingerprint(&key(1)).starts_with("SHA256:"));
    }

    #[test]
    fn authority_patterns_follow_known_hosts() {
        assert!(authority_applies("*.example.org", "web.example.org", 22));
        assert!(authority_applies(
            "a.example.org,WEB.example.org",
            "web.example.org",
            22
        ));
        assert!(!authority_applies("*.example.org", "example.com", 22));
        assert!(!authority_applies(
            "*.example.org,!web.example.org",
            "web.example.org",
            22
        ));
        assert!(!authority_applies("!web.example.org", "web.example.org", 22));
        assert!(authority_applies("10.0.?.1", "10.0.7.1", 22));

        // Ein anderer Port: „[host]:port“ zählt und der bloße Name auch; ein fremder Port nicht.
        assert!(authority_applies("[web.example.org]:2222", "web.example.org", 2222));
        assert!(authority_applies("web.example.org", "web.example.org", 2222));
        assert!(!authority_applies("[web.example.org]:2200", "web.example.org", 2222));
        assert!(!authority_applies("[web.example.org]:2222", "web.example.org", 22));
        assert!(!authority_applies("", "web.example.org", 22));
    }

    #[test]
    fn authorities_are_read_from_both_files_and_other_lines_do_not_count() {
        let (hosts, own, openssh) = files("authorities");
        hosts.trust("example.org", 22, &key(1)).unwrap();
        let line = |pattern: &str, seed: u8| format!("@cert-authority {pattern} {}\n", key(seed).to_openssh().unwrap());
        fs::write(
            &openssh,
            format!(
                "# Kommentar\n{}@revoked * {}\nunlesbar\n@cert-authority * nonsense AAAA\n",
                line("*.example.org", 7),
                key(9).to_openssh().unwrap()
            ),
        )
        .unwrap();
        let mut text = fs::read_to_string(&own).unwrap();
        text.push_str(&line("example.org,*.example.org", 8));
        text.push_str(&line("*.example.org", 7));
        fs::write(&own, text).unwrap();

        assert_eq!(hosts.authorities("web.example.org", 22), [key(8), key(7)]);
        assert_eq!(hosts.authorities("example.org", 22), [key(8)]);
        assert!(hosts.authorities("example.com", 22).is_empty());

        // Die Zeile der Stelle stört die Liste der bekannten Server nicht.
        assert_eq!(hosts.check("example.org", 22, &key(1)), Verdict::Trusted);
        assert_eq!(hosts.list().iter().filter(|entry| !entry.authority).count(), 1);
    }

    #[test]
    fn an_authority_is_written_listed_and_removed_without_touching_the_servers() {
        let (hosts, own, _) = files("authority-own");
        hosts.trust("example.org", 22, &key(1)).unwrap();
        let line = key(7).to_openssh().unwrap();

        let added = hosts
            .trust_authority(
                " *.example.org,!old.example.org ",
                &format!("{line} kommentar mit leerzeichen"),
            )
            .unwrap();
        assert_eq!(
            (added.name.as_str(), added.authority, added.fingerprint.as_str()),
            ("*.example.org,!old.example.org", true, fingerprint(&key(7)).as_str())
        );
        // Noch einmal dasselbe: keine zweite Zeile. Andere Muster: eine eigene.
        hosts.trust_authority("*.example.org,!old.example.org", &line).unwrap();
        hosts.trust_authority("10.0.0.?", &line).unwrap();
        assert_eq!(
            fs::read_to_string(&own)
                .unwrap()
                .lines()
                .filter(|line| line.starts_with("@cert-authority"))
                .count(),
            2
        );
        assert_eq!(hosts.authorities("web.example.org", 22), [key(7)]);
        assert!(hosts.authorities("old.example.org", 22).is_empty());
        assert_eq!(
            hosts
                .list()
                .iter()
                .map(|entry| (entry.name.as_str(), entry.authority))
                .collect::<Vec<_>>(),
            [
                ("example.org", false),
                ("*.example.org,!old.example.org", true),
                ("10.0.0.?", true)
            ]
        );

        // Ein Server mehr lässt die Stellen stehen; der Weg für Server entfernt keine Stelle.
        hosts.trust("web.example.org", 2222, &key(2)).unwrap();
        assert!(!hosts.forget("@cert-authority").unwrap());
        assert!(!hosts.forget("10.0.0.?").unwrap());
        assert_eq!(hosts.list().iter().filter(|entry| entry.authority).count(), 2);

        // Entfernt wird genau die eine Zeile: diese Muster, dieser Schlüssel.
        assert!(!hosts.forget_authority("10.0.0.?", &fingerprint(&key(8))).unwrap());
        assert!(!hosts.forget_authority("10.0.0.*", &fingerprint(&key(7))).unwrap());
        assert!(hosts.forget_authority("10.0.0.?", &fingerprint(&key(7))).unwrap());
        assert_eq!(hosts.authorities("10.0.0.5", 22), []);
        assert_eq!(hosts.authorities("web.example.org", 22), [key(7)]);
        assert_eq!(hosts.check("example.org", 22, &key(1)), Verdict::Trusted);
        assert_eq!(hosts.check("web.example.org", 2222, &key(2)), Verdict::Trusted);
    }

    #[test]
    fn only_host_name_patterns_and_real_keys_become_an_authority() {
        for good in [
            "*",
            "web01",
            "*.example.org,10.0.?.1",
            "[web.example.org]:2222",
            "a,!b",
            "fe80::1",
        ] {
            assert_eq!(authority_patterns(good).as_deref(), Some(good), "{good}");
        }

        for bad in [
            "",
            "   ",
            "a b",
            "a\tb",
            "a,",
            ",a",
            "!a",
            "!a,!b",
            "a\n@cert-authority *",
            "a#b",
            "a,!",
            "ä.example.org",
        ] {
            assert_eq!(authority_patterns(bad), None, "{bad:?}");
        }
        assert_eq!(authority_patterns(&"a".repeat(MAX_AUTHORITY_PATTERNS + 1)), None);

        let (hosts, own, _) = files("authority-refused");
        let line = key(7).to_openssh().unwrap();
        assert!(matches!(
            hosts.trust_authority("a b", &line),
            Err(AuthorityError::Patterns)
        ));
        for bad in [
            "",
            "ssh-ed25519",
            "ssh-ed25519 AAAA",
            "ssh-ed25519-cert-v01@openssh.com AAAA",
            "nonsense",
        ] {
            assert!(
                matches!(hosts.trust_authority("*", bad), Err(AuthorityError::Key)),
                "{bad:?}"
            );
        }
        assert!(!own.exists());
    }

    /// Das `glob` von vorher, rekursiv: Wogegen das neue über viele zufällige Muster verglichen wird.
    fn glob_by_recursion(pattern: &[u8], name: &[u8]) -> bool {
        match pattern.split_first() {
            None => name.is_empty(),
            Some((b'*', rest)) => (0..=name.len()).any(|skip| glob_by_recursion(rest, &name[skip..])),
            Some((wanted, rest)) => name.split_first().is_some_and(|(found, tail)| {
                (*wanted == b'?' || wanted.eq_ignore_ascii_case(found)) && glob_by_recursion(rest, tail)
            }),
        }
    }

    #[test]
    fn glob_matches_as_before() {
        let mut dice = Dice(0x9E37_79B9_7F4A_7C15);
        let (pieces, letters) = (["a", "b", "A", "*", "?", "**", "."], ["a", "b", "B", ".", "c"]);
        for round in 0..20_000 {
            let pattern: String = (0..*dice.pick(&[0, 1, 2, 3, 4, 5, 6, 7]))
                .map(|_| *dice.pick(&pieces))
                .collect();
            let name: String = (0..*dice.pick(&[0, 1, 2, 3, 5, 8]))
                .map(|_| *dice.pick(&letters))
                .collect();
            assert_eq!(
                glob(pattern.as_bytes(), name.as_bytes()),
                glob_by_recursion(pattern.as_bytes(), name.as_bytes()),
                "{round}: {pattern:?} {name:?}"
            );
        }
    }

    #[test]
    fn many_stars_take_no_longer_than_the_name_times_the_pattern() {
        // Rekursiv waren das C(80, 30) Wege, bis feststand, dass es nicht passt.
        let (sender, receiver) = std::sync::mpsc::channel();
        std::thread::spawn(move || {
            let pattern = format!("{}b", "*a".repeat(30));
            let _ = sender.send(glob(pattern.as_bytes(), "a".repeat(80).as_bytes()));
        });
        assert_eq!(receiver.recv_timeout(std::time::Duration::from_secs(10)), Ok(false));
    }

    #[test]
    fn forgetting_listing_and_authorities_work_on_an_own_file_with_a_line_that_is_not_utf8() {
        let (hosts, own, _) = files("own-latin1");
        let mut text = b"# caf\xe9\n".to_vec();
        text.extend_from_slice(format!("{}\n", line("example.org", &key(1))).as_bytes());
        text.extend_from_slice(format!("{}\n", line("other.org", &key(4))).as_bytes());
        fs::write(&own, text).unwrap();

        assert_eq!(
            hosts.list().iter().map(|host| host.name.as_str()).collect::<Vec<_>>(),
            ["example.org", "other.org"]
        );
        assert!(hosts.forget("example.org").unwrap());
        assert_eq!(hosts.check("example.org", 22, &key(1)), Verdict::Unknown);
        assert_eq!(hosts.check("other.org", 22, &key(4)), Verdict::Trusted);

        let authority = key(7).to_openssh().unwrap();
        hosts.trust_authority("*.example.org", &authority).unwrap();
        assert_eq!(hosts.authorities("web.example.org", 22), [key(7)]);
        assert!(hosts.forget_authority("*.example.org", &fingerprint(&key(7))).unwrap());
        assert!(hosts.authorities("web.example.org", 22).is_empty());
        assert_eq!(hosts.check("other.org", 22, &key(4)), Verdict::Trusted);
    }

    #[test]
    fn non_utf8_lines_stay_byte_for_byte_across_all_writes() {
        let (hosts, own, _) = files("own-latin1-exact");
        let comment = b"# caf\xe9\n";
        let replacement = "\u{FFFD}".as_bytes();
        let has = |haystack: &[u8], needle: &[u8]| haystack.windows(needle.len()).any(|window| window == needle);

        let mut initial = comment.to_vec();
        initial.extend_from_slice(format!("{}\n", line("example.org", &key(1))).as_bytes());
        initial.extend_from_slice(format!("{}\n", line("other.org", &key(4))).as_bytes());
        fs::write(&own, initial).unwrap();

        let assert_preserved = |step: &str| {
            let content = fs::read(&own).unwrap();
            assert!(has(&content, comment), "{step}: Latin-1-Zeile verändert: {content:?}");
            assert!(!has(&content, replacement), "{step}: U+FFFD geschrieben: {content:?}");
        };

        hosts.trust("third.org", 22, &key(2)).unwrap();
        assert_preserved("trust");

        assert!(hosts.forget("example.org").unwrap());
        assert_preserved("forget");

        let authority = key(7).to_openssh().unwrap();
        hosts.trust_authority("*.example.org", &authority).unwrap();
        assert_preserved("trust_authority");

        assert!(hosts.forget_authority("*.example.org", &fingerprint(&key(7))).unwrap());
        assert_preserved("forget_authority");
    }
}
