//! SFTP-Teil des Testservers: ein echtes Verzeichnis als Wurzel `/`.
//!
//! Genug für die Tests des Kerns und zum Ausprobieren der App – kein vollständiger SFTP-Server. Pfade können
//! die Wurzel nicht verlassen.

use std::collections::HashMap;
use std::fs::{self, OpenOptions};
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

use crate::TimeSetting;
use russh_sftp::protocol::{
    Attrs, Data, ExtendedReply, File, FileAttributes, Handle, Name, OpenFlags, Packet, SftpHandle, Status, StatusCode,
    Version,
};

/// So viele Einträge eines Verzeichnisses gehen in eine Antwort.
const READDIR_CHUNK: usize = 200;

/// So viele Einträge nennt ein Verzeichnis namens `million` – knapp über einer Million, erfunden statt gelesen.
pub const MILLION: u64 = 1_000_100;

/// Die Attribute eines erfundenen Eintrags: eine leere, gewöhnliche Datei.
fn made_attributes() -> FileAttributes {
    FileAttributes {
        size: Some(0),
        uid: Some(OWNER_ID),
        gid: Some(OWNER_ID),
        permissions: Some(0o100_644),
        ..FileAttributes::empty()
    }
}

enum Open {
    File(fs::File),
    /// Die Einträge werden einmal geliefert, danach kommt EOF.
    Directory(Option<Vec<File>>),
    /// Ein erfundenes Verzeichnis ([`MILLION`]): so viele Einträge sind noch zu nennen.
    Made(u64),
}

pub(crate) struct Sftp {
    root: PathBuf,
    handles: HashMap<SftpHandle, Open>,
    next_handle: u64,
    /// Offene Dateien, deren Inhalt langsam kommt ([`is_slow`]).
    slow: std::collections::HashSet<SftpHandle>,
    /// Mit `setstat` gesetzte Rechte. Sie gelten nur für diese Verbindung: Das Dateisystem des Rechners kennt
    /// unter Windows keine Unix-Rechte, also merkt der Testserver sie sich selbst.
    modes: HashMap<PathBuf, u32>,
    /// Mit `setstat` gesetzte Besitzer und Gruppen, wie [`Sftp::modes`].
    owners: HashMap<PathBuf, (u32, u32)>,
    /// Was aus einer Änderungszeit in `setstat` wird.
    times: TimeSetting,
    on_open: Option<crate::OpenHook>,
    refuses: Refuses,
    gate: crate::Gate,
    /// Siehe [`crate::Options::one_realpath`].
    one_realpath: Option<&'static str>,
    /// Siehe [`crate::Options::looked_at`].
    looked_at: Arc<Mutex<Vec<String>>>,
    /// Welche Datei hinter einem Handle steht.
    paths: HashMap<SftpHandle, PathBuf>,
}

fn ok(id: u32) -> Status {
    Status {
        id,
        status_code: StatusCode::Ok,
        error_message: "Ok".to_owned(),
        language_tag: "en-US".to_owned(),
    }
}

/// Besitzer und Gruppe, die der Testserver für jede Datei nennt.
pub const OWNER_ID: u32 = 1000;

/// Attribute, die auf jedem Betriebssystem gleich aussehen: Besitzer und Gruppe [`OWNER_ID`], Ordner `rwxr-xr-x`,
/// Dateien `rw-r--r--`, Links `rwxrwxrwx`. Was das Dateisystem des Rechners dazu sagt, wäre unter Windows und
/// Linux verschieden.
fn portable(metadata: &fs::Metadata) -> FileAttributes {
    // Art der Datei, wie Unix sie in den oberen Bits führt (S_IFLNK, S_IFDIR, S_IFREG).
    let mode = if metadata.file_type().is_symlink() {
        0o120_777
    } else if metadata.is_dir() {
        0o040_755
    } else {
        0o100_644
    };
    let mut attributes = FileAttributes::from(metadata);
    attributes.permissions = Some(mode);
    attributes.uid = Some(OWNER_ID);
    attributes.gid = Some(OWNER_ID);
    attributes
}

/// Ob der Fehler „zu viele Ebenen symbolischer Links“ ist (`ELOOP`) – eine Schleife. Die Nummer hängt vom System ab;
/// `ErrorKind::FilesystemLoop` gibt es in Rust noch nicht stabil.
fn is_loop(error: &std::io::Error) -> bool {
    const ELOOP: i32 = if cfg!(any(
        target_os = "macos",
        target_os = "freebsd",
        target_os = "openbsd",
        target_os = "netbsd"
    )) {
        62
    } else {
        40
    };
    cfg!(unix) && error.raw_os_error() == Some(ELOOP)
}

fn status(error: std::io::Error) -> StatusCode {
    match error.kind() {
        std::io::ErrorKind::NotFound => StatusCode::NoSuchFile,
        std::io::ErrorKind::PermissionDenied => StatusCode::PermissionDenied,
        // Wie `sftp-server` von OpenSSH (`errno_to_portable`): Auch eine Schleife von Links heißt „No such file“ –
        // ein Client kann sie am Status nicht von einem Link ins Leere unterscheiden.
        _ if is_loop(&error) => StatusCode::NoSuchFile,
        _ => StatusCode::Failure,
    }
}

/// Pfad des Clients als Liste seiner Teile, ohne `.` und `..` – `..` kann die Wurzel nicht verlassen.
fn parts(path: &str) -> Vec<&str> {
    let mut parts = Vec::new();
    for part in path.split('/') {
        match part {
            "" | "." => {}
            ".." => {
                parts.pop();
            }
            part => parts.push(part),
        }
    }

    parts
}

type Refuses = std::sync::Arc<std::sync::Mutex<Vec<(&'static str, bool)>>>;

impl Sftp {
    pub(crate) fn new(root: PathBuf, times: TimeSetting, on_open: Option<crate::OpenHook>, refuses: Refuses) -> Self {
        Self {
            root,
            handles: HashMap::new(),
            next_handle: 0,
            slow: std::collections::HashSet::new(),
            modes: HashMap::new(),
            owners: HashMap::new(),
            times,
            on_open,
            refuses,
            gate: crate::Gate::default(),
            one_realpath: None,
            looked_at: Arc::default(),
            paths: HashMap::new(),
        }
    }

    pub(crate) fn noting(self, looked_at: Arc<Mutex<Vec<String>>>) -> Self {
        Self { looked_at, ..self }
    }

    /// Siehe [`crate::Options::looked_at`].
    fn look_at(&self, path: &str) {
        let mut looked_at = self.looked_at.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        looked_at.push(format!("/{}", parts(path).join("/")));
    }

    pub(crate) fn behind(self, gate: crate::Gate) -> Self {
        Self { gate, ..self }
    }

    pub(crate) fn answering(self, one_realpath: Option<&'static str>) -> Self {
        Self { one_realpath, ..self }
    }

    /// Wie OpenSSH (`realpath`): Links sind aufgelöst, und nur der letzte Teil darf fehlen. `None`: Es geht nicht.
    fn resolved(&self, path: &str) -> Option<String> {
        let (root, local) = (fs::canonicalize(&self.root).ok()?, self.local(path));
        let real = match fs::canonicalize(&local) {
            Ok(real) => real,
            Err(_) => fs::canonicalize(local.parent()?).ok()?.join(local.file_name()?),
        };
        let below = real.strip_prefix(&root).ok()?;
        let names: Vec<_> = below.iter().map(std::ffi::OsStr::to_string_lossy).collect();
        Some(format!("/{}", names.join("/")))
    }

    /// Siehe [`crate::Options::refuses`].
    fn allowed(&self, what: &str) -> Result<(), StatusCode> {
        let refuses = self.refuses.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        match refuses.iter().find(|(refused, _)| *refused == what) {
            Some((_, true)) => Err(StatusCode::ConnectionLost),
            Some((_, false)) => Err(StatusCode::Failure),
            None => Ok(()),
        }
    }

    /// Wo ein Pfad des Clients auf der Platte liegt. Unter Windows ist ein Teil mit `\` oder `:` kein Name: Er führte aus dem
    /// Ordner heraus (`..\x`, `C:x`). Dann ein Pfad, an dem jeder Zugriff scheitert. Unter Unix sind es gewöhnliche Namen.
    fn local(&self, path: &str) -> PathBuf {
        let parts = parts(path);
        if cfg!(windows) && parts.iter().any(|part| part.contains(['\\', ':'])) {
            return self.root.join("\0");
        }

        let mut local = self.root.clone();
        local.extend(parts);
        local
    }

    fn remember(&mut self, open: Open) -> SftpHandle {
        self.next_handle += 1;
        let handle = SftpHandle::from(self.next_handle.to_string());
        self.handles.insert(handle.clone(), open);
        handle
    }

    /// Attribute dessen, worauf der Pfad zeigt – ein Link wird verfolgt (`stat`).
    fn attributes(&self, path: &Path) -> Result<FileAttributes, StatusCode> {
        fs::metadata(path)
            .map(|metadata| self.with_mode(path, portable(&metadata)))
            .map_err(status)
    }

    /// Attribute des Eintrags selbst – ein Link bleibt ein Link, auch ein toter (`lstat`, Verzeichnisliste).
    fn own_attributes(&self, path: &Path) -> Result<FileAttributes, StatusCode> {
        fs::symlink_metadata(path)
            .map(|metadata| self.with_mode(path, portable(&metadata)))
            .map_err(status)
    }

    /// Setzt die mit `setstat` gemerkten Rechte ein; die Art der Datei (obere Bits) bleibt – außer bei einer
    /// vorgespielten Pipe ([`is_pipe`]), die sich als solche ausgibt (`S_IFIFO`).
    fn with_mode(&self, path: &Path, mut attributes: FileAttributes) -> FileAttributes {
        if let (Some(mode), Some(current)) = (self.modes.get(path), attributes.permissions) {
            attributes.permissions = Some((current & !0o7777) | mode);
        }

        if let Some((uid, gid)) = self.owners.get(path) {
            (attributes.uid, attributes.gid) = (Some(*uid), Some(*gid));
        }

        if let (true, Some(current)) = (is_pipe(path), attributes.permissions)
            && current & 0o170_000 == 0o100_000
        {
            attributes.permissions = Some(0o010_000 | (current & 0o7777));
        }

        attributes
    }
}

/// Dateien mit der Endung `.fifo` spielt der Testserver als Named Pipe vor – echte gibt es unter Windows nicht.
fn is_pipe(path: &Path) -> bool {
    path.extension().is_some_and(|extension| extension == "fifo")
}

/// Dateien mit der Endung `.slow` kommen wie über eine langsame Leitung: Jede Leseanfrage wartet [`SLOW_READ`],
/// und weil der Server eine nach der anderen beantwortet, wartet die sechzehnte vorausgeschickte sechzehnmal so
/// lange. Ein Client, der jeder Anfrage ab dem Absenden nur zehn Sekunden gibt, scheitert daran. Auch ihr Löschen
/// dauert ([`SLOW_REMOVE`]).
fn is_slow(path: &Path) -> bool {
    path.extension().is_some_and(|extension| extension == "slow")
}

/// So lange braucht jede Leseanfrage an eine langsame Datei ([`is_slow`]).
pub const SLOW_READ: std::time::Duration = std::time::Duration::from_millis(800);

/// So lange braucht das Löschen einer langsamen Datei ([`is_slow`]) – damit ein Löschvorgang lange genug läuft, um
/// ihm beim Zählen zuzusehen und ihn mittendrin anzuhalten.
pub const SLOW_REMOVE: std::time::Duration = std::time::Duration::from_millis(30);

impl russh_sftp::server::Handler for Sftp {
    type Error = StatusCode;

    fn unimplemented(&self) -> Self::Error {
        StatusCode::OpUnsupported
    }

    async fn init(&mut self, _version: u32, _extensions: HashMap<String, String>) -> Result<Version, Self::Error> {
        let mut version = Version::new();
        version
            .extensions
            .insert(russh_sftp::extensions::STATVFS.to_owned(), "2".to_owned());
        Ok(version)
    }

    /// `statvfs@openssh.com`: wie viel Platz ist. Keiner, solange der Server `space` ablehnt ([`crate::Options::refuses`]).
    async fn extended(&mut self, id: u32, request: String, _data: Vec<u8>) -> Result<Packet, Self::Error> {
        if request != russh_sftp::extensions::STATVFS {
            return Err(StatusCode::OpUnsupported);
        }

        let free = if self.allowed("space").is_ok() { 1 << 20 } else { 0 };
        // Blockgröße, Einheit, Blöcke, freie Blöcke (alle, für Benutzer), dann Inodes und Angaben zum Dateisystem.
        let numbers: [u64; 11] = [4096, 4096, 1 << 20, free, free, 0, 0, 0, 0, 0, 255];
        let data = numbers.iter().flat_map(|number| number.to_be_bytes()).collect();
        Ok(Packet::ExtendedReply(ExtendedReply { id, data }))
    }

    async fn realpath(&mut self, id: u32, path: String) -> Result<Name, Self::Error> {
        if let Some(always) = self.one_realpath {
            return Ok(Name {
                id,
                files: vec![File::dummy(always)],
            });
        }

        Ok(Name {
            id,
            files: vec![File::dummy(
                self.resolved(&path)
                    .unwrap_or_else(|| format!("/{}", parts(&path).join("/"))),
            )],
        })
    }

    async fn opendir(&mut self, id: u32, path: String) -> Result<Handle, Self::Error> {
        if parts(&path).last() == Some(&"stuck") {
            // Wie ein Server, dessen Dateisystem hängt (ein totes Netzlaufwerk): Diese Anfrage wird nie beantwortet,
            // und alle weiteren auf diesem Kanal auch nicht.
            return std::future::pending().await;
        }

        if parts(&path).last() == Some(&"million") {
            // Ein Server, der schneller Einträge nennt, als ein echtes Dateisystem es könnte – ohne eine Million
            // Dateien auf der Platte. Daran greift die Obergrenze der Einträge, nicht die Frist.
            return Ok(Handle {
                id,
                handle: self.remember(Open::Made(MILLION)),
            });
        }

        let mut files = Vec::new();
        for entry in fs::read_dir(self.local(&path)).map_err(status)? {
            let entry = entry.map_err(status)?;
            // Wie ein echter Server: Die Liste nennt die Einträge selbst, ohne Links zu folgen.
            let attributes = self.own_attributes(&entry.path())?;
            files.push(File::new(entry.file_name().to_string_lossy(), attributes));
        }

        Ok(Handle {
            id,
            handle: self.remember(Open::Directory(Some(files))),
        })
    }

    async fn readdir(&mut self, id: u32, handle: SftpHandle) -> Result<Name, Self::Error> {
        match self.handles.get_mut(&handle) {
            // In Stücken, wie ein echter Server: Ein ganzes Verzeichnis in einem einzigen Paket sprengt bei sehr
            // vielen Einträgen die Größe, die die Gegenseite für ein Paket annimmt.
            Some(Open::Directory(files)) => match files.take() {
                // Vom Ende her: Das kostet je Stück nur das Stück, nicht den ganzen Rest. Die Reihenfolge einer
                // Verzeichnisliste bedeutet nichts – wer sie braucht, sortiert.
                Some(mut left) if left.len() > READDIR_CHUNK => {
                    let chunk = left.split_off(left.len() - READDIR_CHUNK);
                    *files = Some(left);
                    Ok(Name { id, files: chunk })
                }
                Some(last) => Ok(Name { id, files: last }),
                None => Err(StatusCode::Eof),
            },
            Some(Open::Made(0)) => Err(StatusCode::Eof),
            Some(Open::Made(left)) => {
                let count = (*left).min(READDIR_CHUNK as u64);
                let files = (*left - count..*left)
                    .map(|number| File::new(format!("entry-{number}"), made_attributes()))
                    .collect();
                *left -= count;
                Ok(Name { id, files })
            }
            _ => Err(StatusCode::Failure),
        }
    }

    async fn open(
        &mut self,
        id: u32,
        filename: String,
        flags: OpenFlags,
        _attributes: FileAttributes,
    ) -> Result<Handle, Self::Error> {
        let local = self.local(&filename);
        if is_pipe(&local) && local.is_file() {
            // Wie ein echter Server: Er bleibt im Öffnen der Pipe stehen, bis jemand am anderen Ende ist – hier
            // also für immer. Antworten auf spätere Anfragen kommen dann auch nicht mehr.
            return std::future::pending().await;
        }

        self.gate.pass(&local, 0).await;
        if !flags.contains(OpenFlags::WRITE) {
            self.allowed("open")?;
        } else if flags.contains(OpenFlags::TRUNCATE) {
            self.allowed("create")?;
        } else if !flags.contains(OpenFlags::TRUNCATE) && !flags.contains(OpenFlags::EXCLUDE) {
            self.allowed("update")?;
        }

        if let Some(hook) = self.on_open.as_ref().filter(|_| !flags.contains(OpenFlags::WRITE)) {
            hook(&local);
        }

        let file = OpenOptions::new()
            .read(flags.contains(OpenFlags::READ))
            .write(flags.contains(OpenFlags::WRITE))
            .append(flags.contains(OpenFlags::APPEND))
            .create(flags.contains(OpenFlags::CREATE))
            .truncate(flags.contains(OpenFlags::TRUNCATE))
            .open(&local)
            .map_err(status)?;
        let handle = self.remember(Open::File(file));
        self.paths.insert(handle.clone(), local.clone());
        if is_slow(&local) {
            self.slow.insert(handle.clone());
        }

        Ok(Handle { id, handle })
    }

    async fn read(&mut self, id: u32, handle: SftpHandle, offset: u64, length: u32) -> Result<Data, Self::Error> {
        if let Some(path) = self.paths.get(&handle) {
            self.gate.pass(path, offset).await;
        }

        self.allowed("read")?;
        if self.slow.contains(&handle) {
            tokio::time::sleep(SLOW_READ).await;
        }

        let Some(Open::File(file)) = self.handles.get_mut(&handle) else {
            return Err(StatusCode::Failure);
        };

        let mut data = vec![0; length as usize];
        file.seek(SeekFrom::Start(offset)).map_err(status)?;
        let read = file.read(&mut data).map_err(status)?;
        if read == 0 {
            return Err(StatusCode::Eof);
        }

        data.truncate(read);
        Ok(Data { id, data })
    }

    async fn write(&mut self, id: u32, handle: SftpHandle, offset: u64, data: Vec<u8>) -> Result<Status, Self::Error> {
        if let Some(path) = self.paths.get(&handle) {
            self.gate.pass(path, offset).await;
        }

        self.allowed("write")?;
        let Some(Open::File(file)) = self.handles.get_mut(&handle) else {
            return Err(StatusCode::Failure);
        };

        file.seek(SeekFrom::Start(offset)).map_err(status)?;
        file.write_all(&data).map_err(status)?;
        Ok(ok(id))
    }

    async fn close(&mut self, id: u32, handle: SftpHandle) -> Result<Status, Self::Error> {
        self.handles.remove(&handle);
        self.slow.remove(&handle);
        self.paths.remove(&handle);
        Ok(ok(id))
    }

    async fn stat(&mut self, id: u32, path: String) -> Result<Attrs, Self::Error> {
        self.look_at(&path);
        self.allowed("stat")?;
        self.allowed(&format!("stat {path}"))?;
        Ok(Attrs {
            id,
            attrs: self.attributes(&self.local(&path))?,
        })
    }

    async fn lstat(&mut self, id: u32, path: String) -> Result<Attrs, Self::Error> {
        self.look_at(&path);
        Ok(Attrs {
            id,
            attrs: self.own_attributes(&self.local(&path))?,
        })
    }

    async fn fstat(&mut self, id: u32, handle: SftpHandle) -> Result<Attrs, Self::Error> {
        self.allowed("fstat")?;
        match self.handles.get(&handle) {
            Some(Open::File(file)) => Ok(Attrs {
                id,
                attrs: portable(&file.metadata().map_err(status)?),
            }),
            _ => Err(StatusCode::Failure),
        }
    }

    async fn setstat(&mut self, id: u32, path: String, attributes: FileAttributes) -> Result<Status, Self::Error> {
        let local = self.local(&path);
        fs::metadata(&local).map_err(status)?;
        if let Some(mode) = attributes.permissions {
            self.modes.insert(local.clone(), mode & 0o7777);
        }

        if let (Some(uid), Some(gid)) = (attributes.uid, attributes.gid) {
            self.owners.insert(local.clone(), (uid, gid));
        }

        // Die Änderungszeit geht wirklich an die Datei – das kann jedes Dateisystem, anders als Unix-Rechte.
        match (attributes.mtime, self.times) {
            (Some(_), TimeSetting::Unknown) => return Err(StatusCode::OpUnsupported),
            (Some(_), TimeSetting::Refuses) => return Err(StatusCode::PermissionDenied),
            (Some(_), TimeSetting::RefusesForeign)
                if local
                    .file_name()
                    .is_some_and(|name| name.to_string_lossy().starts_with("foreign")) =>
            {
                return Err(StatusCode::PermissionDenied);
            }
            (Some(_), TimeSetting::Vanishes) => {
                let _ = fs::remove_file(&local);
                return Err(StatusCode::Failure);
            }
            _ => {}
        }

        if let Some(mtime) = attributes.mtime
            && matches!(self.times, TimeSetting::Sets | TimeSetting::RefusesForeign)
        {
            OpenOptions::new()
                .write(true)
                .open(&local)
                .and_then(|file| {
                    file.set_modified(std::time::UNIX_EPOCH + std::time::Duration::from_secs(u64::from(mtime)))
                })
                .map_err(status)?;
        }

        Ok(ok(id))
    }

    async fn fsetstat(
        &mut self,
        id: u32,
        _handle: SftpHandle,
        _attributes: FileAttributes,
    ) -> Result<Status, Self::Error> {
        Ok(ok(id))
    }

    async fn mkdir(&mut self, id: u32, path: String, _attributes: FileAttributes) -> Result<Status, Self::Error> {
        fs::create_dir(self.local(&path)).map_err(status)?;
        Ok(ok(id))
    }

    async fn rmdir(&mut self, id: u32, path: String) -> Result<Status, Self::Error> {
        fs::remove_dir(self.local(&path)).map_err(status)?;
        Ok(ok(id))
    }

    async fn remove(&mut self, id: u32, filename: String) -> Result<Status, Self::Error> {
        let local = self.local(&filename);
        if is_slow(&local) {
            tokio::time::sleep(SLOW_REMOVE).await;
        }

        fs::remove_file(local).map_err(status)?;
        Ok(ok(id))
    }

    /// Wohin ein Link zeigt, wörtlich wie im Link (auch ein absolutes Ziel bleibt, wie es dasteht). Etwas, das kein
    /// Link ist, scheitert – die vorgespielten Links von `symlink` unten sind keine.
    async fn readlink(&mut self, id: u32, path: String) -> Result<Name, Self::Error> {
        let target = fs::read_link(self.local(&path)).map_err(status)?;
        Ok(Name {
            id,
            files: vec![File::dummy(target.to_string_lossy())],
        })
    }

    /// Ein Link wird nur vorgespielt (unter Windows bräuchte ein echter besondere Rechte): eine leere Datei an
    /// seiner Stelle und eine Zeile in `symlinks.log`. Liegt im Wurzelverzeichnis eine Datei `openssh-order`,
    /// liest der Server die beiden Pfade vertauscht – wie OpenSSH.
    async fn symlink(&mut self, id: u32, linkpath: String, targetpath: String) -> Result<Status, Self::Error> {
        let (link, target) = if self.root.join("openssh-order").exists() {
            (targetpath, linkpath)
        } else {
            (linkpath, targetpath)
        };
        let local = self.local(&link);
        if local.exists() {
            return Err(StatusCode::Failure);
        }

        fs::write(&local, b"").map_err(status)?;
        let mut log = OpenOptions::new()
            .create(true)
            .append(true)
            .open(self.root.join("symlinks.log"))
            .map_err(status)?;
        writeln!(log, "{link} -> {target}").map_err(status)?;
        Ok(ok(id))
    }

    async fn rename(&mut self, id: u32, old_path: String, new_path: String) -> Result<Status, Self::Error> {
        self.allowed("rename")?;
        let target = self.local(&new_path);
        // Wie SFTP v3: Umbenennen überschreibt nicht.
        if target.exists() {
            return Err(StatusCode::Failure);
        }

        fs::rename(self.local(&old_path), target).map_err(status)?;
        Ok(ok(id))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn paths_cannot_leave_the_root() {
        let sftp = Sftp::new(PathBuf::from("root"), TimeSetting::Sets, None, Refuses::default());
        assert_eq!(sftp.local("/"), PathBuf::from("root"));
        assert_eq!(sftp.local("/a/./b"), PathBuf::from("root").join("a").join("b"));
        assert_eq!(
            sftp.local("/../../etc/passwd"),
            PathBuf::from("root").join("etc").join("passwd")
        );
        assert_eq!(sftp.local("a/../.."), PathBuf::from("root"));

        // Was unter Windows aus der Wurzel führte, führt dort nirgends hin; unter Unix sind es Namen wie andere.
        for path in ["/..\\..\\x", "/a\\b", "/C:x", "/C:\\Windows", "/a/b:c"] {
            let local = sftp.local(path);
            let expected = match cfg!(windows) {
                true => PathBuf::from("root").join("\0"),
                false => PathBuf::from("root").join(path.trim_start_matches('/')),
            };
            assert_eq!(local, expected, "{path}");
            if cfg!(windows) {
                assert!(fs::metadata(&local).is_err(), "{path}");
            }
        }
    }
}
