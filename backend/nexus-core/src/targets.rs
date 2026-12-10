//! Wo eine Datei am Ziel wirklich ankommt. Zwei Transfers schreiben nie zugleich an dieselbe Stelle
//! ([`crate::transfers::Slots`]); dafür muss dieselbe Stelle auch dann dieselbe sein, wenn sie verschieden geschrieben ist.
//!
//! Verglichen wird zweierlei: **Wer auf wen wartet**, richtet sich danach, ob es dieselbe Stelle sein kann – der Rechner nur
//! nach seinem Namen, der Pfad ohne Rücksicht auf Groß- und Kleinschreibung. Zu Unrecht gewartet kostet nur Zeit. **Ob dort
//! etwas von einem anderen liegt**, richtet sich danach, ob es dieselbe Stelle ist.

use std::collections::HashMap;
use std::path::{Path, PathBuf};

use russh_sftp::client::SftpSession;

use crate::sftp::{Failure, base_name, join};
use crate::transfers::{PARTIAL_SUFFIX, Stop, parent, place};

/// Der Rechner, auf dem ein Transfer schreibt. Ohne Namen: dieser hier.
#[derive(Clone, Debug, Default)]
pub(crate) struct Side {
    /// Der Name des Rechners. Port, Benutzer und Sprung-Server zählen beim Warten nicht: Über zwei davon lässt sich dieselbe
    /// Datei erreichen.
    pub(crate) host: String,
    /// Konto, Rechner und Port, mit den Sprung-Servern davor: Zwei Konten eines Rechners können zwei eingesperrte Bäume sein,
    /// und derselbe Name hinter zwei Sprung-Servern zwei Rechner.
    pub(crate) server: String,
}

impl Side {
    /// `chain`: der Weg zum Server (Benutzer, Rechner, Port), zuletzt er selbst.
    pub(crate) fn new<'a>(chain: impl Iterator<Item = (&'a str, &'a str, u16)>) -> Self {
        let mut side = Self::default();
        for (user, host, port) in chain {
            side.host = host.trim_end_matches('.').to_lowercase();
            side.server = format!("{} {user}@{}:{port}", side.server, side.host);
        }

        side
    }
}

/// Eine Stelle am Ziel, als Zahlen: Ein Ordner kann Millionen Dateien haben.
#[derive(Clone, Copy, Debug, Default)]
pub(crate) struct Point {
    /// Gleich bei allem, was dieselbe Datei oder die Teil-Datei davon sein kann.
    pub(crate) loose: u64,
    /// Die Datei selbst.
    pub(crate) file: u64,
    /// Ihre Teil-Datei.
    pub(crate) partial: u64,
}

/// Wo eine Datei ankommt.
#[derive(Debug, Default)]
pub(crate) struct Spot {
    /// Ihr Ordner und ihr Name.
    pub(crate) at: Point,
    /// Ist der Name am Server ein Link: wohin er führt. Geschrieben wird durch ihn hindurch. Nur bei einer einzelnen Datei; in
    /// einem Ordner müsste dafür nach jeder gefragt werden.
    pub(crate) through: Option<Box<Point>>,
}

impl Spot {
    pub(crate) fn points(&self) -> impl Iterator<Item = &Point> {
        std::iter::once(&self.at).chain(self.through.as_deref())
    }
}

impl From<Point> for Spot {
    fn from(at: Point) -> Self {
        Self { at, through: None }
    }
}

impl Point {
    /// Der Ordner von `path` ist aufgelöst ([`find`], [`local`]).
    pub(crate) fn new(hash: impl Fn(&str, &str) -> u64, side: &Side, path: &str) -> Self {
        let mut folded = path.to_lowercase();
        while let Some(whole) = folded.strip_suffix(PARTIAL_SUFFIX) {
            folded.truncate(whole.len());
        }

        Self {
            loose: hash(&side.host, &folded),
            file: hash(&side.server, path),
            partial: hash(&side.server, &format!("{path}{PARTIAL_SUFFIX}")),
        }
    }
}

/// Ein Ordner am Server: wo er wirklich liegt und ob es ihn gibt.
pub(crate) struct Ground {
    pub(crate) real: String,
    pub(crate) there: bool,
}

/// Ein Pfad am Server, wie er gefunden wurde.
pub(crate) struct Found {
    /// Sein Ordner, aufgelöst, und sein Name. Der ganze Pfad allein genügt nicht: Nicht jeder Server löst einen auf, den es noch
    /// nicht gibt, und mancher antwortet auf jeden mit demselben.
    pub(crate) real: String,
    /// Ist der Name ein Link: wohin er führt.
    pub(crate) link: Option<String>,
    there: bool,
}

impl Found {
    fn ways(&self) -> impl Iterator<Item = &String> {
        std::iter::once(&self.real).chain(&self.link)
    }

    /// Ob hierher zu schreiben das träfe, was dort liegt: dieselbe Datei, ihre Teil-Datei oder – ist es ein Ordner – etwas
    /// darin. Nur beim Ordner: Ein Server, der jeden Pfad mit demselben beantwortet, machte sonst aus jedem Transfer einen auf
    /// sich selbst.
    pub(crate) fn leads_to(&self, own: &str, folder: bool) -> bool {
        let inside = format!("{}/", own.trim_end_matches('/'));
        let partial_of = |way: &String| format!("{way}{PARTIAL_SUFFIX}") == own;
        self.ways()
            .any(|way| way == own || (folder && way.starts_with(&inside)) || partial_of(way))
    }
}

/// Wie der Server einen Pfad auflöst. Kann er es nicht, bleibt er, wie er ist; FTP und der Dateizugriff über Befehle ordnen ihn
/// nur.
pub(crate) async fn resolve(sftp: &SftpSession, path: &str) -> Result<String, Stop> {
    match sftp.canonicalize(path).await.map_err(Stop::from) {
        Err(stop) if !stop.lost() => Ok(path.to_owned()),
        real => real,
    }
}

/// Was unter einem Pfad liegt: nichts, ein Link (`true`) oder etwas anderes.
async fn seen(sftp: &SftpSession, path: &str) -> Result<Option<bool>, Stop> {
    match sftp.symlink_metadata(path).await.map_err(Failure::from) {
        Ok(seen) => Ok(Some(seen.file_type().is_symlink())),
        Err(failure) if failure.code == "not_found" => Ok(None),
        Err(failure) => Err(failure.into()),
    }
}

/// Wohin ein Link am Server führt; `None`: Es ist keiner.
pub(crate) async fn link(sftp: &SftpSession, path: &str) -> Result<Option<String>, Stop> {
    match seen(sftp, path).await? {
        Some(true) => Ok(Some(resolve(sftp, path).await?)),
        _ => Ok(None),
    }
}

pub(crate) async fn find(sftp: &SftpSession, path: &str) -> Result<Found, Stop> {
    let folder = Some(parent(path)).filter(|folder| !folder.is_empty()).unwrap_or("/");
    let real = join(&resolve(sftp, folder).await?, base_name(path));
    let seen = seen(sftp, path).await?;
    let link = match seen {
        Some(true) => Some(resolve(sftp, path).await?),
        _ => None,
    };
    Ok(Found {
        real,
        link,
        there: seen.is_some(),
    })
}

/// Wo die Ordner eines Baums am Server wirklich liegen, Eltern vor Kindern; `top` ist der oberste. Das kostet je Ordner nicht
/// mehr als die Frage, ob es ihn gibt: Nur einen Link löst der Server noch auf.
pub(crate) async fn grounds<'a>(
    sftp: &SftpSession,
    top: Found,
    folders: impl Iterator<Item = &'a str>,
    check: impl Fn() -> Result<(), Stop>,
) -> Result<HashMap<&'a str, Ground>, Stop> {
    let mut top = Some(Ground {
        there: top.there,
        real: top.link.unwrap_or(top.real),
    });
    let mut grounds: HashMap<&str, Ground> = HashMap::new();
    for path in folders {
        check()?;
        let ground = match (top.take(), grounds.get(parent(path))) {
            (Some(top), _) => top,
            (None, above) => {
                let (above, there) = above.map_or((parent(path), true), |above| (above.real.as_str(), above.there));
                let real = join(above, base_name(path));
                let seen = if there { seen(sftp, path).await? } else { None };
                Ground {
                    real: match seen {
                        Some(true) => resolve(sftp, path).await?,
                        _ => real,
                    },
                    there: seen.is_some(),
                }
            }
        };
        grounds.insert(path, ground);
    }

    Ok(grounds)
}

/// Wo ein Ordner auf diesem Rechner wirklich liegt, auch einer, den es noch nicht gibt.
pub(crate) async fn local(folder: &Path) -> PathBuf {
    let absolute = std::path::absolute(folder).unwrap_or_else(|_| folder.to_owned());
    for there in absolute.ancestors() {
        if let Ok(real) = tokio::fs::canonicalize(there).await {
            return match absolute.strip_prefix(there) {
                Ok(missing) if !missing.as_os_str().is_empty() => real.join(missing),
                _ => real,
            };
        }
    }

    absolute
}

/// Eine Datei in einem Ordner dieses Rechners ([`local`]), wie [`Point::new`] sie nimmt.
pub(crate) fn in_local(folder: &Path, file: &Path) -> String {
    let path = folder.join(file.file_name().unwrap_or_default());
    place(&path).to_string_lossy().into_owned()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn side(host: &str, port: u16) -> Side {
        Side::new([("demo", host, port)].into_iter())
    }

    fn point(side: &Side, path: &str) -> Point {
        use std::hash::{DefaultHasher, Hash, Hasher};
        let hash = |server: &str, path: &str| {
            let mut hasher = DefaultHasher::new();
            (server, path).hash(&mut hasher);
            hasher.finish()
        };
        Point::new(hash, side, path)
    }

    /// Gewartet wird, sobald es dieselbe Datei sein kann; dieselbe ist es nur, wenn alles übereinstimmt.
    #[test]
    fn what_can_be_the_same_file_waits_and_only_the_same_one_counts() {
        let here = side("Server.example.", 22);
        let other_user = Side::new([("anna", "server.example", 22)].into_iter());
        let behind = |jump: &str| Side::new([("demo", jump, 22), ("demo", "server.example", 22)].into_iter());
        let one = point(&here, "/in/x.bin");
        for (other, waits, same) in [
            (point(&here, "/in/x.bin"), true, true),
            (point(&side("server.example", 22), "/in/x.bin"), true, true),
            (point(&side("server.example", 21), "/in/x.bin"), true, false),
            (point(&other_user, "/in/x.bin"), true, false),
            (point(&behind("jump"), "/in/x.bin"), true, false),
            (point(&here, "/In/X.BIN"), true, false),
            (point(&here, "/in/x.bin.nexus-part"), true, false),
            (point(&here, "/in/X.bin.nexus-part.nexus-part"), true, false),
            (point(&here, "/in/y.bin"), false, false),
            (point(&side("other.example", 22), "/in/x.bin"), false, false),
            (point(&Side::default(), "/in/x.bin"), false, false),
        ] {
            assert_eq!((one.loose == other.loose, one.file == other.file), (waits, same));
        }

        assert_eq!(behind("jump").server, behind("JUMP.").server);
        assert_ne!(behind("jump").server, behind("other").server);
        // Die Teil-Datei des einen ist die Datei des anderen.
        assert_eq!(one.partial, point(&here, "/in/x.bin.nexus-part").file);
    }

    /// Wohin ein Transfer von Server zu Server nicht führen darf.
    #[test]
    fn a_path_leads_to_what_lies_there() {
        let found = |real: &str, link: Option<&str>| Found {
            real: real.to_owned(),
            link: link.map(str::to_owned),
            there: true,
        };
        // Was dort läge, ob es ein Ordner ist, und ob das Ziel es träfe.
        for (own, folder, leads) in [
            ("/in/x", false, true),
            ("/in/x", true, true),
            ("/in", true, true),
            ("/in", false, false),
            ("/", true, true),
            ("/", false, false),
            ("/in/x.nexus-part", false, true),
            ("/IN/x", false, false),
            ("/in/x/deeper", true, false),
            ("/i", true, false),
            ("/in/y", false, false),
        ] {
            let seen = [found("/in/x", None), found("/elsewhere/z", Some("/in/x"))];
            for found in seen {
                assert_eq!(found.leads_to(own, folder), leads, "{own}, folder {folder}");
            }
        }
    }

    #[tokio::test]
    async fn a_folder_that_does_not_exist_yet_lies_in_the_one_that_does() {
        let base = std::env::temp_dir().join(format!("nexus-targets-{}", std::process::id()));
        std::fs::create_dir_all(base.join("there")).unwrap();
        let real = std::fs::canonicalize(&base).unwrap();
        for (spelled, expected) in [
            (base.join("there"), real.join("there")),
            (
                base.join("there").join("new").join("er"),
                real.join("there").join("new").join("er"),
            ),
            (base.join(".").join("there").join(""), real.join("there")),
            (base.join("there").join("..").join("there"), real.join("there")),
        ] {
            assert_eq!(local(&spelled).await, expected, "{}", spelled.display());
        }
        #[cfg(unix)]
        std::os::unix::fs::symlink(base.join("there"), base.join("link")).unwrap();
        #[cfg(windows)]
        {
            // Eine Verbindung statt eines Links: Dafür braucht es keine besonderen Rechte.
            let made = std::process::Command::new("cmd")
                .args(["/C", "mklink", "/J"])
                .args([base.join("link"), base.join("there")])
                .stdout(std::process::Stdio::null())
                .status();
            assert!(made.unwrap().success());
        }
        assert_eq!(
            local(&base.join("link").join("new")).await,
            real.join("there").join("new")
        );
        #[cfg(windows)]
        {
            let upper = PathBuf::from(base.join("there").to_string_lossy().to_uppercase());
            let file = Path::new("X.bin");
            assert_eq!(
                in_local(&local(&upper).await, file),
                in_local(&real.join("there"), file)
            );
        }
        std::fs::remove_dir_all(&base).unwrap();
    }
}
