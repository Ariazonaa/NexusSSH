//! Der Datenordner. Darin steht, welchen Servern die App traut und wohin ein Profil führt – unter Unix kommt dort nur der
//! Benutzer hinein. Unter Windows schützt ihn der Benutzerordner, in dem er liegt.

use std::io;
use std::path::Path;

/// Legt den Ordner an, samt denen darüber, die noch fehlen. Was es schon gibt, bleibt, wie es ist: Das kann der Benutzer
/// so gewollt haben, und die App warnt, wenn dort andere schreiben dürfen.
pub(crate) fn create_private(folder: &Path) -> io::Result<()> {
    let mut builder = std::fs::DirBuilder::new();
    builder.recursive(true);
    // Mit den Rechten anlegen, nicht erst danach setzen: Dazwischen stünde er offen.
    #[cfg(unix)]
    std::os::unix::fs::DirBuilderExt::mode(&mut builder, 0o700);
    builder.create(folder)
}

/// Eine neue Datei, unter Unix nur für den Benutzer – mit den Rechten angelegt, nicht erst danach: Dazwischen stünde sie nach der
/// `umask` offen, mit 002 (Debian) auch zum Schreiben für die Gruppe. Was unter dem Namen schon liegt (eine Nachbardatei, die ein
/// Absturz liegen ließ, vielleicht offener), wird vorher weggenommen; beim Überschreiben blieben seine Rechte.
pub(crate) fn create_private_file(path: &Path) -> io::Result<std::fs::File> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;

        match std::fs::remove_file(path) {
            Err(error) if error.kind() != io::ErrorKind::NotFound => return Err(error),
            _ => {}
        }
        std::fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .mode(0o600)
            .open(path)
    }
    #[cfg(not(unix))]
    {
        std::fs::File::create(path)
    }
}

/// Für Tests: eine andere `umask`, solange der Wert lebt. Sie gilt für den ganzen Prozess – deshalb hat sie immer nur ein Test,
/// und die übrigen Tests merken nichts davon, was sie prüfen.
#[cfg(all(test, unix))]
pub(crate) struct Umask {
    before: libc::mode_t,
    _alone: std::sync::MutexGuard<'static, ()>,
}

#[cfg(all(test, unix))]
impl Umask {
    pub(crate) fn set(mask: libc::mode_t) -> Self {
        static ONE: std::sync::Mutex<()> = std::sync::Mutex::new(());
        let alone = ONE.lock().unwrap_or_else(std::sync::PoisonError::into_inner);
        // SAFETY: `umask` setzt nur eine Zahl und scheitert nie.
        let before = unsafe { libc::umask(mask) };
        Self { before, _alone: alone }
    }
}

#[cfg(all(test, unix))]
impl Drop for Umask {
    fn drop(&mut self) {
        // SAFETY: wie oben.
        unsafe { libc::umask(self.before) };
    }
}

#[cfg(all(test, unix))]
mod tests {
    use std::os::unix::fs::PermissionsExt;

    use super::*;

    fn mode(path: &Path) -> u32 {
        std::fs::metadata(path).unwrap().permissions().mode() & 0o7777
    }

    fn place(name: &str) -> std::path::PathBuf {
        let place = std::env::temp_dir().join(format!("nexus-folder-{}-{name}", std::process::id()));
        let _ = std::fs::remove_dir_all(&place);
        std::fs::create_dir(&place).unwrap();
        std::fs::set_permissions(&place, std::fs::Permissions::from_mode(0o755)).unwrap();
        place
    }

    #[test]
    fn a_new_folder_and_the_new_ones_above_it_are_for_the_user_alone() {
        let place = place("new");
        let folder = place.join("share").join("NexusSSH");
        create_private(&folder).unwrap();
        assert_eq!(mode(&folder), 0o700);
        assert_eq!(mode(&place.join("share")), 0o700);
        assert_eq!(mode(&place), 0o755, "this one was there before");
        std::fs::remove_dir_all(place).unwrap();
    }

    #[test]
    fn a_folder_that_exists_stays_as_it_is() {
        let place = place("existing");
        create_private(&place).unwrap();
        assert_eq!(mode(&place), 0o755);
        std::fs::remove_dir_all(place).unwrap();
    }

    #[test]
    fn the_core_creates_its_data_folder_for_the_user_alone() {
        let place = place("core");
        let data = place.join("a").join("data");
        let config = crate::core::CoreConfig {
            data_dir: data.clone(),
            ssh_dir: None,
            agent: None,
            x11: None,
        };
        let core = crate::core::Core::new(
            config,
            std::sync::Arc::new(crate::secrets::MemorySecretStore::default()),
            std::sync::Arc::new(Nobody),
        );
        assert!(core.is_ok());
        assert_eq!((mode(&data), mode(&place.join("a"))), (0o700, 0o700));
        std::fs::remove_dir_all(place).unwrap();
    }

    #[test]
    fn what_is_written_into_a_folder_that_is_gone_brings_it_back_for_the_user_alone() {
        let place = place("written");
        let file = place.join("data").join("profiles.json");
        crate::profiles::write_atomically(&file, "{}").unwrap();
        assert_eq!(mode(file.parent().unwrap()), 0o700);
        std::fs::remove_dir_all(place).unwrap();
    }

    /// Unter einer umask wie 002 (Debian) dürfte die Gruppe sonst in Profile, Host-Schlüssel und Spuren schreiben. Auch eine Datei,
    /// die offener war, und eine Nachbardatei, die ein Absturz liegen ließ, ändern daran nichts.
    #[test]
    fn what_the_core_writes_into_its_folder_is_for_the_user_alone_whatever_the_umask() {
        let _umask = super::Umask::set(0o002);
        let place = place("umask");
        let file = place.join("data").join("profiles.json");
        crate::profiles::write_atomically(&file, "{}").unwrap();
        assert_eq!((mode(&file), mode(file.parent().unwrap())), (0o600, 0o700));

        for open in [file.clone(), file.with_extension("tmp")] {
            std::fs::write(&open, "old").unwrap();
            std::fs::set_permissions(&open, std::fs::Permissions::from_mode(0o666)).unwrap();
        }
        crate::profiles::write_atomically(&file, "{}").unwrap();
        assert_eq!(mode(&file), 0o600);
        assert_eq!(std::fs::read_to_string(&file).unwrap(), "{}");
        std::fs::remove_dir_all(place).unwrap();
    }

    struct Nobody;

    impl crate::core::EventSink for Nobody {
        fn event(&self, _: &str) {}
        fn output(&self, _: u64, _: &[u8]) {}
    }
}
