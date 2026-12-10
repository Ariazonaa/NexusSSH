//! Was im Schlüsselbund gilt. Je Geheimnis steht in einer kleinen Datei im Datenordner, welche Kennung gilt, und dazu jede,
//! deren Eintrag noch zu löschen ist – nie ein Geheimnis, ein Ziel, ein Server oder ein Benutzer.
//!
//! **Jede Kennung, die im Schlüsselbund liegen kann, steht hier**, ab bevor ihr Eintrag entsteht und bis er weg ist. Gültig
//! ist sie nur zwischen [`Registry::commit`] und [`Registry::revoke`]. Deshalb braucht nichts ein Alter: Was verspätet
//! ankommt, was ein Absturz liegen ließ, was aus einer Sicherung zurückkehrt, gilt nicht.
//!
//! Mehrere Prozesse können denselben Datenordner haben: Geschrieben wird unter einem Schloss und auf dem Stand, der in der
//! Datei steht. Im Schlüsselbund ändert einer nach dem anderen etwas ([`Registry::alone`]).

use std::collections::HashSet;
use std::fs::{File, OpenOptions, TryLockError};
use std::io::{self, Read, Write};
use std::os::unix::fs::{MetadataExt, OpenOptionsExt, PermissionsExt};
use std::path::{Path, PathBuf};
use std::time::Duration;

use serde::{Deserialize, Serialize};

use super::SecretId;
use super::entry::{id_text, parse_id};

const VERSION: u32 = 1;

/// Mehr steht nicht in der Datei und wird nicht gelesen.
const MAX_RECORDS: usize = 4096;
const MAX_FILE: usize = 1024 * 1024;

const PAUSE: Duration = Duration::from_millis(5);

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
enum State {
    /// Wird gespeichert; ob der Eintrag schon daliegt, ist nicht bekannt.
    Saving,
    Valid,
    /// Sollte gespeichert werden und gilt nicht. Der Eintrag kann noch kommen: Das bleibt stehen, bis er gelöscht ist.
    Late,
    /// Hat gegolten. Liegt der Eintrag nicht mehr da, ist es erledigt.
    Delete,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Record {
    key: String,
    #[serde(with = "as_text")]
    id: SecretId,
    state: State,
}

impl Record {
    fn is(&self, key: &str, id: SecretId) -> bool {
        self.key == key && self.id == id
    }

    fn withdraw(&mut self) {
        self.state = match self.state {
            State::Valid | State::Delete => State::Delete,
            State::Saving | State::Late => State::Late,
        };
    }
}

mod as_text {
    use super::{SecretId, id_text, parse_id};
    use serde::{Deserialize, Deserializer, Serializer, de::Error};

    pub(super) fn serialize<S: Serializer>(id: &SecretId, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_str(&id_text(*id))
    }

    pub(super) fn deserialize<'de, D: Deserializer<'de>>(deserializer: D) -> Result<SecretId, D::Error> {
        parse_id(&String::deserialize(deserializer)?).ok_or_else(|| D::Error::custom("not an id"))
    }
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Stored {
    version: u32,
    secrets: Vec<Record>,
}

/// Der Schlüssel eines Geheimnisses, der hineindarf.
fn is_key(key: &str) -> bool {
    !key.is_empty() && key.len() <= 160 && !key.chars().any(char::is_control)
}

/// Ob das eine Datei ist, wie sie hier entsteht: je Schlüssel gilt höchstens eine Kennung, und keine steht zweimal da.
fn is_sound(records: &[Record]) -> bool {
    let (mut valid, mut all) = (HashSet::new(), HashSet::new());
    records.len() <= MAX_RECORDS
        && records.iter().all(|record| {
            is_key(&record.key)
                && all.insert((&record.key, record.id))
                && (record.state != State::Valid || valid.insert(&record.key))
        })
}

/// `None`: eine kaputte, fremde oder zu große Datei. Darin gilt nichts – aber was sie nannte, ist nicht zu sehen.
fn parse(text: &[u8]) -> Option<Vec<Record>> {
    let stored = (text.len() <= MAX_FILE).then(|| serde_json::from_slice::<Stored>(text).ok());
    stored
        .flatten()
        .filter(|stored| stored.version == VERSION && is_sound(&stored.secrets))
        .map(|stored| stored.secrets)
}

fn build(secrets: Vec<Record>) -> io::Result<String> {
    let sound = is_sound(&secrets);
    let version = VERSION;
    let text = serde_json::to_string(&Stored { version, secrets })?;
    if sound && text.len() <= MAX_FILE {
        Ok(text)
    } else {
        Err(io::ErrorKind::InvalidInput.into())
    }
}

/// Für die Zufallstests: Was sich lesen lässt, kommt geschrieben genauso zurück.
pub(super) fn exercise(data: &[u8]) {
    let Some(records) = parse(data) else { return };
    // Geschrieben ist es nie länger, als es gelesen wurde.
    let text = build(records.clone()).expect("what was read can be written");
    assert_eq!(parse(text.as_bytes()), Some(records));
}

pub(super) struct Registry {
    path: PathBuf,
    /// So lange wartet ein Prozess höchstens, bis ein anderer die Datei geschrieben hat …
    write: Duration,
    /// … und so lange, bis er im Schlüsselbund fertig ist.
    change: Duration,
}

impl Registry {
    pub(super) fn new(path: &Path, write: Duration, change: Duration) -> Self {
        Self {
            path: path.to_owned(),
            write,
            change,
        }
    }

    /// Eine fehlende Datei ist leer: Sie ist nicht davon zu unterscheiden, dass noch nie etwas gespeichert wurde. Eine
    /// kaputte ist ein Fehler ([`is_broken`]).
    fn read(&self) -> io::Result<Vec<Record>> {
        let mut text = Vec::new();
        match File::open(&self.path) {
            Ok(file) => file.take(MAX_FILE as u64 + 1).read_to_end(&mut text)?,
            Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(Vec::new()),
            Err(error) => return Err(error),
        };
        parse(&text).ok_or_else(|| io::ErrorKind::InvalidData.into())
    }

    /// Ein Schloss; es gilt, bis der Rückgabewert fällt. Es liegt in einer eigenen Datei, denn die mit den Kennungen wird
    /// beim Schreiben ausgetauscht.
    fn lock(&self, name: &str, patience: Duration) -> io::Result<File> {
        if let Some(parent) = self.path.parent() {
            crate::folder::create_private(parent)?;
        }

        let path = self.path.with_extension(name);
        let lock = OpenOptions::new()
            .create(true)
            .truncate(false)
            .write(true)
            .mode(0o600)
            .open(&path)?;
        // SAFETY: `geteuid` liest nur eine Nummer und scheitert nie.
        make_private(&lock, &path, unsafe { libc::geteuid() });
        // Gezählt, nicht gemessen: Wer selbst nicht zum Zug kam, gibt deshalb nicht auf.
        let mut left = patience.as_millis() / PAUSE.as_millis();
        loop {
            match lock.try_lock() {
                Ok(()) => return Ok(lock),
                Err(TryLockError::WouldBlock) if left > 0 => {
                    std::thread::sleep(PAUSE);
                    left -= 1;
                }
                Err(error) => return Err(error.into()),
            }
        }
    }

    /// Wer im Schlüsselbund etwas ändert, hält das so lange. Wer eine Kennung nur zurückzieht, wartet darauf nie.
    pub(super) fn alone(&self) -> io::Result<File> {
        self.lock("change.lock", self.change)
    }

    /// Ändert die Datei: unter dem Schloss, auf dem Stand, der darin steht, ganz oder gar nicht.
    fn change<T>(&self, change: impl FnOnce(&mut Vec<Record>) -> T) -> io::Result<T> {
        self.change_from(Self::read, change)
    }

    fn change_from<T>(
        &self,
        read: impl FnOnce(&Self) -> io::Result<Vec<Record>>,
        change: impl FnOnce(&mut Vec<Record>) -> T,
    ) -> io::Result<T> {
        let _lock = self.lock("lock", self.write)?;
        let before = read(self)?;
        let mut records = before.clone();
        let outcome = change(&mut records);
        if records != before {
            let temporary = self.path.with_extension("tmp");
            let text = build(records)?;
            let mut file = crate::folder::create_private_file(&temporary)?;
            file.write_all(text.as_bytes())?;
            file.sync_all()?;
            std::fs::rename(&temporary, &self.path)?;
            // Sonst käme nach einem Stromausfall der alte Stand wieder. Getauscht ist schon: Geht es nicht, gilt es trotzdem.
            let _ = self.path.parent().map(|parent| File::open(parent)?.sync_all());
        }

        Ok(outcome)
    }

    /// Welche Kennung jetzt gilt. Lässt sich die Datei nicht lesen, gilt keine.
    pub(super) fn valid(&self, key: &str) -> Option<SecretId> {
        let records = self.read().unwrap_or_default();
        let valid = |record: &&Record| record.key == key && record.state == State::Valid;
        records.iter().find(valid).map(|record| record.id)
    }

    /// Alle Schlüssel, zu denen eine Kennung gilt.
    pub(super) fn all_valid(&self) -> HashSet<String> {
        let records = self.read().unwrap_or_default();
        let valid = records.into_iter().filter(|record| record.state == State::Valid);
        valid.map(|record| record.key).collect()
    }

    /// Vor dem Speichern: Der Eintrag ersetzt den bisherigen, also gilt von hier an keiner. Nur hier fängt eine kaputte Datei
    /// leer an – und eine volle gibt das Älteste her, was nie galt; schlimmstenfalls bleibt ein Eintrag verwaist.
    pub(super) fn begin(&self, key: &str, id: SecretId) -> io::Result<()> {
        let read = |registry: &Self| match registry.read() {
            Err(error) if is_broken(&error) => Ok(Vec::new()),
            read => read,
        };
        self.change_from(read, |records| {
            let others = records.iter_mut().filter(|record| record.key == key);
            others.for_each(Record::withdraw);
            let never_valid = |record: &Record| matches!(record.state, State::Saving | State::Late);
            if records.len() >= MAX_RECORDS
                && let Some(oldest) = records.iter().position(never_valid)
            {
                records.remove(oldest);
            }

            records.push(Record {
                key: key.to_owned(),
                id,
                state: State::Saving,
            });
        })
    }

    /// Nach dem Speichern: Ab hier gilt es. `false`, wenn es inzwischen zurückgezogen ist.
    pub(super) fn commit(&self, key: &str, id: SecretId) -> io::Result<bool> {
        self.change(|records| {
            let saving = |record: &&mut Record| record.is(key, id) && record.state == State::Saving;
            let found = records.iter_mut().find(saving);
            found.map(|record| record.state = State::Valid).is_some()
        })
    }

    /// Ab hier gilt nichts davon mehr, auch nicht, was gerade gespeichert wird. `only`: nur diese Kennung.
    pub(super) fn revoke(&self, keys: &[String], only: Option<SecretId>) -> io::Result<()> {
        self.change(|records| {
            let meant = records.iter_mut().filter(|record| is_meant(record, keys, only));
            meant.for_each(Record::withdraw);
        })
    }

    /// Alles, was dazu im Schlüsselbund liegen kann.
    pub(super) fn known(&self, keys: &[String], only: Option<SecretId>) -> io::Result<Vec<(String, SecretId)>> {
        let mut records = self.read()?;
        records.retain(|record| is_meant(record, keys, only));
        Ok(pairs(records))
    }

    /// Was aus dem Schlüsselbund zu löschen ist. Was gerade gespeichert wird, ist dabei: Wer löscht, sieht unter
    /// [`Self::alone`] noch einmal nach.
    pub(super) fn due(&self) -> Vec<(String, SecretId)> {
        let mut records = self.read().unwrap_or_default();
        records.retain(|record| record.state != State::Valid);
        pairs(records)
    }

    /// Der Eintrag ist weg: gelöscht, oder er lag nicht (mehr) da. Was noch kommen kann, bleibt dann stehen.
    pub(super) fn gone(&self, key: &str, id: SecretId, deleted: bool) -> io::Result<()> {
        self.change(|records| {
            records.retain(|record| !(record.is(key, id) && (deleted || record.state == State::Delete)));
        })
    }
}

/// Schließt ein Schloss, das eine ältere Version offen anlegte: Wer es öffnen kann, kann es auch halten, und dann speichert
/// niemand mehr etwas. Nur die eigene Datei an diesem Platz, nie die, zu der ein Verweis führt. Geht es nicht, ist das
/// Schloss trotzdem eines.
fn make_private(file: &File, path: &Path, user: u32) {
    let (Ok(found), Ok(named)) = (file.metadata(), std::fs::symlink_metadata(path)) else {
        return;
    };
    let own = found.is_file() && found.uid() == user;
    if own && (found.dev(), found.ino()) == (named.dev(), named.ino()) && found.mode() & 0o7777 != 0o600 {
        let _ = file.set_permissions(std::fs::Permissions::from_mode(0o600));
    }
}

/// Ob die Datei zu lesen war, aber kaputt ist.
pub(super) fn is_broken(error: &io::Error) -> bool {
    error.kind() == io::ErrorKind::InvalidData
}

fn is_meant(record: &Record, keys: &[String], only: Option<SecretId>) -> bool {
    keys.contains(&record.key) && only.is_none_or(|only| record.id == only)
}

fn pairs(records: Vec<Record>) -> Vec<(String, SecretId)> {
    records.into_iter().map(|record| (record.key, record.id)).collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    struct Place(PathBuf);

    impl Place {
        fn new(name: &str) -> Self {
            let directory = std::env::temp_dir().join(format!("nexus-registry-{}-{name}", std::process::id()));
            let _ = std::fs::remove_dir_all(&directory);
            std::fs::create_dir_all(&directory).unwrap();
            Self(directory)
        }

        fn file(&self) -> PathBuf {
            self.0.join("keyring.json")
        }

        fn open(&self) -> Registry {
            Registry::new(&self.file(), Duration::ZERO, Duration::ZERO)
        }

        fn text(&self) -> String {
            std::fs::read_to_string(self.file()).unwrap_or_default()
        }
    }

    impl Drop for Place {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    fn keys(keys: &[&str]) -> Vec<String> {
        keys.iter().map(|key| (*key).to_owned()).collect()
    }

    #[test]
    fn an_id_is_valid_from_its_commit_until_it_is_revoked() {
        let place = Place::new("life");
        let registry = place.open();
        registry.begin("password:p1", 1).unwrap();
        assert_eq!(registry.valid("password:p1"), None);
        assert_eq!(
            place.text(),
            r#"{"version":1,"secrets":[{"key":"password:p1","id":"00000000000000000000000000000001","state":"saving"}]}"#
        );
        assert_eq!(
            registry.due(),
            [("password:p1".to_owned(), 1)],
            "it is never only in the keyring"
        );

        assert!(registry.commit("password:p1", 1).unwrap());
        assert_eq!(registry.valid("password:p1"), Some(1));
        assert_eq!(registry.valid("passphrase:p1"), None);
        assert_eq!(registry.due(), []);
        assert!(!place.file().with_extension("tmp").exists());
        // Ein neuer Prozess liest dasselbe.
        assert_eq!(place.open().all_valid(), HashSet::from(["password:p1".to_owned()]));

        registry.revoke(&keys(&["password:p1"]), None).unwrap();
        assert_eq!(registry.valid("password:p1"), None);
        assert_eq!(registry.due(), [("password:p1".to_owned(), 1)]);
        registry.gone("password:p1", 1, false).unwrap();
        assert_eq!(registry.due(), []);
    }

    /// Unter einer umask wie 002 (Debian) dürfte die Gruppe sonst die Liste austauschen, welche Kennung gilt.
    #[test]
    fn the_file_is_for_the_user_alone_whatever_the_umask() {
        let _umask = crate::folder::Umask::set(0o002);
        let place = Place::new("umask");
        std::fs::write(place.file().with_extension("tmp"), "half").unwrap();
        set_mode(&place.file().with_extension("tmp"), 0o666);
        let registry = place.open();
        registry.begin("password:p1", 1).unwrap();
        assert_eq!(mode(&place.file()), 0o600);

        set_mode(&place.file(), 0o664);
        registry.commit("password:p1", 1).unwrap();
        assert_eq!(mode(&place.file()), 0o600);
    }

    #[test]
    fn the_old_one_is_not_valid_as_soon_as_a_new_one_is_on_its_way() {
        let place = Place::new("replaced");
        let registry = place.open();
        registry.begin("password:p1", 1).unwrap();
        registry.commit("password:p1", 1).unwrap();
        let before = place.0.join("before");
        std::fs::hard_link(place.file(), &before).unwrap();
        registry.begin("password:p1", 2).unwrap();
        // Ausgetauscht, nie überschrieben: Wer gerade liest, liest den einen oder den anderen Stand.
        assert!(!std::fs::read_to_string(before).unwrap().contains("saving"));
        assert_eq!(registry.valid("password:p1"), None);
        registry.commit("password:p1", 2).unwrap();
        assert_eq!(registry.valid("password:p1"), Some(2));
        assert_eq!(registry.due(), [("password:p1".to_owned(), 1)]);
    }

    #[test]
    fn what_was_revoked_while_it_was_saved_never_becomes_valid() {
        let place = Place::new("revoked");
        let registry = place.open();
        registry.begin("password:p1", 1).unwrap();
        place
            .open()
            .revoke(&keys(&["password:p1", "passphrase:p1"]), None)
            .unwrap();
        assert!(!registry.commit("password:p1", 1).unwrap());
        assert_eq!(registry.valid("password:p1"), None);
        // Und bleibt stehen, solange sein Eintrag noch kommen kann.
        registry.gone("password:p1", 1, false).unwrap();
        assert_eq!(registry.due(), [("password:p1".to_owned(), 1)]);
        registry.gone("password:p1", 1, true).unwrap();
        assert_eq!(registry.due(), []);
    }

    #[test]
    fn revoking_one_id_spares_every_other() {
        let place = Place::new("only");
        let registry = place.open();
        for (key, id) in [("password:p1", 1), ("passphrase:p1", 2), ("password:p2", 3)] {
            registry.begin(key, id).unwrap();
            registry.commit(key, id).unwrap();
        }

        registry.revoke(&keys(&["password:p1"]), Some(7)).unwrap();
        assert_eq!(registry.valid("password:p1"), Some(1));
        assert_eq!(registry.known(&keys(&["password:p1"]), Some(7)).unwrap(), []);
        registry.revoke(&keys(&["password:p1"]), Some(1)).unwrap();
        assert_eq!(registry.valid("password:p1"), None);
        assert_eq!(registry.all_valid().len(), 2);
        assert_eq!(
            registry
                .known(&keys(&["password:p1", "passphrase:p1"]), None)
                .unwrap()
                .len(),
            2
        );
    }

    #[test]
    fn what_cannot_be_written_changes_nothing() {
        let place = Place::new("unwritable");
        let registry = place.open();
        registry.begin("password:p1", 1).unwrap();
        registry.commit("password:p1", 1).unwrap();
        let before = place.text();
        for blocked in ["tmp", "lock"] {
            // Auch root kann an die Stelle eines Ordners keine Datei schreiben.
            let blocked = place.file().with_extension(blocked);
            let _ = std::fs::remove_file(&blocked);
            std::fs::create_dir(&blocked).unwrap();
            assert!(registry.begin("password:p1", 2).is_err());
            assert!(registry.revoke(&keys(&["password:p1"]), None).is_err());
            std::fs::remove_dir(&blocked).unwrap();
            assert_eq!(place.text(), before);
        }

        // Wer die Datei nicht lesen kann, ersetzt sie auch nicht: Sie kann zu jemandem gehören, der es kann.
        std::fs::remove_file(place.file()).unwrap();
        std::os::unix::fs::symlink(place.file(), place.file()).unwrap();
        assert_eq!(registry.valid("password:p1"), None, "unreadable");
        assert!(registry.known(&keys(&["password:p1"]), None).is_err());
        assert!(registry.begin("password:p1", 2).is_err());
    }

    #[test]
    fn a_process_does_not_write_while_another_one_does() {
        let place = Place::new("locked");
        let registry = place.open();
        registry.begin("password:p1", 1).unwrap();
        let held = place.open().lock("lock", Duration::ZERO).unwrap();
        assert!(registry.commit("password:p1", 1).is_err());
        drop(held);
        // Wer im Schlüsselbund beschäftigt ist, hält niemanden davon ab, etwas zurückzuziehen.
        let _alone = place.open().alone().unwrap();
        assert!(registry.alone().is_err());
        registry.revoke(&keys(&["password:p1"]), None).unwrap();
    }

    fn mode(path: &Path) -> u32 {
        std::fs::metadata(path).unwrap().permissions().mode() & 0o7777
    }

    fn set_mode(path: &Path, mode: u32) {
        std::fs::set_permissions(path, std::fs::Permissions::from_mode(mode)).unwrap();
    }

    #[test]
    fn the_locks_and_a_new_folder_are_for_the_user_alone() {
        let place = Place::new("private");
        let file = place.0.join("share").join("NexusSSH").join("keyring.json");
        let registry = Registry::new(&file, Duration::ZERO, Duration::ZERO);
        registry.begin("password:p1", 1).unwrap();
        drop(registry.alone().unwrap());
        for lock in ["lock", "change.lock"] {
            assert_eq!(mode(&file.with_extension(lock)), 0o600, "{lock}");
        }

        for folder in ["share", "share/NexusSSH"] {
            assert_eq!(mode(&place.0.join(folder)), 0o700, "{folder}");
        }
    }

    #[test]
    fn a_lock_that_stood_open_is_closed_and_a_folder_that_did_stays_as_it_is() {
        let place = Place::new("open");
        set_mode(&place.0, 0o755);
        for (name, before) in [("lock", 0o644), ("change.lock", 0o666), ("lock", 0o700)] {
            let path = place.file().with_extension(name);
            std::fs::write(&path, "").unwrap();
            set_mode(&path, before);
            drop(place.open().lock(name, Duration::ZERO).unwrap());
            assert_eq!(mode(&path), 0o600, "{name} {before:o}");
        }

        assert_eq!(mode(&place.0), 0o755);
    }

    #[test]
    fn what_is_not_a_lock_of_the_user_keeps_its_rights() {
        let place = Place::new("foreign");
        // Wohin ein Verweis führt, ist nicht die Datei der App.
        let elsewhere = place.0.join("elsewhere");
        std::fs::write(&elsewhere, "").unwrap();
        set_mode(&elsewhere, 0o644);
        std::os::unix::fs::symlink(&elsewhere, place.file().with_extension("lock")).unwrap();
        drop(place.open().lock("lock", Duration::ZERO).unwrap());
        assert_eq!(mode(&elsewhere), 0o644);

        let path = place.file().with_extension("change.lock");
        std::fs::write(&path, "").unwrap();
        set_mode(&path, 0o666);
        let file = OpenOptions::new().write(true).open(&path).unwrap();
        let owner = file.metadata().unwrap().uid();
        make_private(&file, &path, owner + 1);
        assert_eq!(mode(&path), 0o666, "it belongs to somebody else");
        make_private(&file, &path, owner);
        assert_eq!(mode(&path), 0o600);
    }

    #[test]
    fn a_broken_or_foreign_file_names_nothing_and_only_saving_replaces_it() {
        let place = Place::new("broken");
        let record = |key: &str, id: &str, state: &str| format!(r#"{{"key":"{key}","id":"{id}","state":"{state}"}}"#);
        let file =
            |version: u32, records: &[String]| format!(r#"{{"version":{version},"secrets":[{}]}}"#, records.join(","));
        let (one, two) = ("0".repeat(31) + "1", "0".repeat(31) + "2");
        let good = record("password:p1", &one, "valid");
        std::fs::write(place.file(), file(1, std::slice::from_ref(&good))).unwrap();
        assert_eq!(place.open().valid("password:p1"), Some(1), "the rest differs from this");
        for text in [
            String::new(),
            "{".to_owned(),
            "[]".to_owned(),
            file(0, std::slice::from_ref(&good)),
            file(2, std::slice::from_ref(&good)),
            file(1, &[good.clone(), record("password:p1", &two, "valid")]),
            file(1, &[good.clone(), record("password:p1", &one, "delete")]),
            file(1, &[good.clone(), record("password:p2", "1", "valid")]),
            file(1, &[good.clone(), record("password:p2", &one, "sometimes")]),
            file(1, &[good.clone(), record("", &one, "valid")]),
            file(1, &[good.clone(), record("a\\nb", &one, "valid")]),
            file(1, &[good.clone(), record(&"x".repeat(161), &one, "valid")]),
            file(1, std::slice::from_ref(&good)).replace("}]", r#","host":"x"}]"#),
            file(1, std::slice::from_ref(&good)) + &" ".repeat(MAX_FILE),
            file(1, &vec![good.clone(); MAX_RECORDS + 1]),
            r#"{"version":2,"forget":[{"id":"p1","kind":"password","at":1}]}"#.to_owned(),
        ] {
            std::fs::write(place.file(), &text).unwrap();
            assert_eq!(place.open().valid("password:p1"), None, "{text:.200}");
            assert_eq!(place.open().due(), [], "{text:.200}");
            // Was sie nannte, ist nicht zu sehen. Wer etwas zurückziehen will, erfährt es, und sie bleibt, wie sie ist.
            let mine = keys(&["password:p1"]);
            assert!(place.open().known(&mine, None).is_err(), "{text:.200}");
            assert!(place.open().revoke(&mine, None).is_err(), "{text:.200}");
            assert!(place.open().commit("password:p1", 1).is_err(), "{text:.200}");
            assert!(place.open().gone("password:p1", 1, true).is_err(), "{text:.200}");
            assert_eq!(place.text(), text);
        }

        std::fs::write(place.file(), [0xFF; 100]).unwrap();
        let registry = place.open();
        assert_eq!(registry.all_valid(), HashSet::new());
        registry.begin("password:p1", 3).unwrap();
        assert!(registry.commit("password:p1", 3).unwrap());
        assert_eq!(place.open().valid("password:p1"), Some(3));
    }

    #[test]
    fn what_does_not_belong_into_the_file_is_not_written() {
        let place = Place::new("foreign-key");
        for key in ["", "a\nb", &"x".repeat(161)] {
            assert!(place.open().begin(key, 1).is_err());
        }

        assert!(!place.file().exists());
    }

    #[test]
    fn a_full_file_gives_up_the_oldest_of_what_was_never_valid_and_nothing_else() {
        for spare in [Some(State::Saving), Some(State::Late), None] {
            let place = Place::new("full");
            let mut full: Vec<Record> = (0..MAX_RECORDS)
                .map(|number| Record {
                    key: format!("k{number}"),
                    id: number as SecretId,
                    state: [State::Valid, State::Delete][number % 2],
                })
                .collect();
            for number in [10, 20] {
                full[number].state = spare.unwrap_or(State::Delete);
            }

            std::fs::write(place.file(), build(full.clone()).unwrap()).unwrap();
            let begun = place.open().begin("password:p1", 1);
            assert_eq!(begun.is_ok(), spare.is_some());
            if begun.is_ok() {
                full.remove(10);
                full.push(Record {
                    key: "password:p1".to_owned(),
                    id: 1,
                    state: State::Saving,
                });
            }

            assert!(place.open().read().unwrap() == full, "{spare:?}");
        }
    }

    #[test]
    fn two_processes_do_not_erase_what_the_other_one_wrote() {
        let place = Place::new("both");
        let patient = || Registry::new(&place.file(), Duration::from_secs(60), Duration::ZERO);
        std::thread::scope(|scope| {
            for name in ["a", "b"] {
                let registry = patient();
                scope.spawn(move || {
                    for number in 0..40 {
                        registry.begin(&format!("{name}{number}"), number).unwrap();
                        assert!(registry.commit(&format!("{name}{number}"), number).unwrap());
                    }
                });
            }
        });
        assert_eq!(place.open().all_valid().len(), 80);
    }
}
