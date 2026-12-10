//! Ablage für Passwörter und Passphrasen (Spec §12): nie im Klartext auf der Platte.
//!
//! Unter Windows ist das der Credential Manager, unter Linux der Secret Service (`secrets/linux.rs`). Die App sieht
//! gespeicherte Geheimnisse nie – sie gibt nur ein frisch eingegebenes herein, der Kern liest es bei der nächsten
//! Verbindung selbst.

use std::collections::HashMap;
use std::sync::Mutex;

use tokio::sync::{broadcast, watch};

use crate::profiles::Profile;
use crate::protocol::UnlockState;

#[cfg(target_os = "linux")]
mod entry;
#[cfg(target_os = "linux")]
pub(crate) mod linux;
#[cfg(target_os = "linux")]
mod registry;
#[cfg(target_os = "linux")]
mod ring;

/// Woran [`SecretStore::reject`] wiedererkennt, was gelesen wurde.
pub type SecretId = u128;

/// Was zu einem Profil gespeichert sein kann.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Kind {
    /// Das Passwort, samt dem Ziel, für das es gilt.
    Password,
    /// Die Passphrase der Schlüsseldatei.
    Passphrase,
}

/// Laufendes oder beendetes Entsperren des Schlüsselbunds.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct UnlockStatus {
    /// Zählt jedes begonnene Entsperren hoch (ab 1), damit ein Wartender auch ein sehr schnelles Ende erkennt.
    pub round: u64,
    /// Der letzte Stand; `None`, solange in diesem Lauf noch nicht entsperrt wurde.
    pub state: Option<UnlockState>,
}

/// Ein gelesenes Geheimnis.
pub struct Saved {
    /// Das Geheimnis selbst.
    pub secret: String,
    /// `None`: Diese Ablage kennt keine Kennungen und braucht keine.
    pub id: Option<SecretId>,
}

impl Saved {
    fn plain(secret: String) -> Self {
        Self { secret, id: None }
    }
}

/// Schlüssel-Wert-Ablage für Geheimnisse.
///
/// Was unten eine Vorgabe hat, ist aus den ersten drei zusammengesetzt. Anders macht es nur eine Ablage, die scheitern
/// kann: der Dienst eines Desktops, der gesperrt ist, schweigt oder fehlt.
pub trait SecretStore: Send + Sync {
    /// Das Geheimnis zum Schlüssel, falls eines gespeichert ist.
    fn get(&self, key: &str) -> Option<String>;

    /// Speichert oder ersetzt. `label` ist der Text, den die Windows-Anmeldeinformationsverwaltung dazu zeigt.
    fn set(&self, key: &str, label: &str, secret: &str) -> Result<(), String>;

    /// Entfernt den Eintrag; kein Fehler, wenn es keinen gab.
    fn delete(&self, key: &str);

    /// Siehe [`saved_password`]. `current` nennt das Ziel, das das Profil jetzt hat – das übergebene kann älter sein. `Err`:
    /// Es war zu vergessen und ließ sich noch nicht löschen.
    fn saved_password(&self, profile: &Profile, current: &dyn Fn() -> Option<String>) -> Result<Option<Saved>, String> {
        let _ = current;
        Ok(plain::saved_password(self, profile).map(Saved::plain))
    }

    /// Siehe [`save_password`].
    fn save_password(&self, profile: &Profile, label: &str, password: &str) -> Result<(), String> {
        plain::save_password(self, profile, label, password)
    }

    /// Siehe [`have_saved`].
    fn have_saved(&self, profiles: &[Profile]) -> Vec<bool> {
        profiles
            .iter()
            .map(|profile| {
                plain::saved_password(self, profile).is_some() || self.get(&passphrase_key(&profile.id)).is_some()
            })
            .collect()
    }

    /// Die Passphrase der Schlüsseldatei eines Profils.
    fn saved_passphrase(&self, profile_id: &str) -> Option<Saved> {
        self.get(&passphrase_key(profile_id)).map(Saved::plain)
    }

    /// Vergisst ein gelesenes Geheimnis, das nicht stimmte – was seither gespeichert wurde, nicht. `Err` wie bei
    /// [`Self::saved_password`].
    fn reject(&self, kind: Kind, profile_id: &str, id: Option<SecretId>) -> Result<(), String> {
        let _ = id;
        match kind {
            Kind::Password => plain::forget_password(self, profile_id),
            Kind::Passphrase => self.delete(&passphrase_key(profile_id)),
        }

        Ok(())
    }

    /// Siehe [`forget_all`].
    fn forget(&self, profile_id: &str) -> Result<(), String> {
        plain::forget_password(self, profile_id);
        self.delete(&passphrase_key(profile_id));
        Ok(())
    }

    /// Vor dem Löschen eines Profils: Ab hier gilt nichts mehr davon, auch wenn das Programm gleich endet; gelöscht wird es
    /// danach mit [`Self::forget`]. `Err`: Es gilt noch. Zu tun hat hier nur, wer Gelten und Liegen trennt.
    fn revoke(&self, profile_id: &str) -> Result<(), String> {
        let _ = profile_id;
        Ok(())
    }

    /// Siehe [`bind_unbound`].
    fn bind_unbound(&self, profiles: &[Profile]) {
        plain::bind_unbound(self, profiles);
    }

    /// Gleich geht eine Frage nach einem Geheimnis auf, dessen Antwort sich speichern ließe. Ein Schlüsselbund, der seit dem
    /// Start gesperrt ist, bittet jetzt im Hintergrund ums Entsperren – nicht schon beim Start. Der Aufruf selbst wartet
    /// nicht; der Kern wartet anschließend über [`Self::unlock_status`], bis das Entsperren beendet ist.
    fn soon_needed(&self) {}

    /// Ob Gespeichertes das Programmende übersteht, samt jeder Änderung. `None`: Die Ablage kann nicht ausfallen,
    /// die App wird dazu nicht unterrichtet.
    fn persistent(&self) -> Option<watch::Receiver<bool>> {
        None
    }

    /// Stand des Entsperrens, zum Warten innerhalb des Kerns. `None`: Die Ablage kann nicht gesperrt sein (Windows).
    fn unlock_status(&self) -> Option<watch::Receiver<UnlockStatus>> {
        None
    }

    /// Jede Zustandsänderung beim Entsperren, in Reihenfolge, für die App (`secrets.unlock`). `None`: wie
    /// [`Self::unlock_status`].
    fn unlock_events(&self) -> Option<broadcast::Receiver<UnlockState>> {
        None
    }
}

/// Schlüssel für das Passwort eines Profils.
pub fn password_key(profile_id: &str) -> String {
    format!("password:{profile_id}")
}

/// Schlüssel für die Passphrase des privaten Schlüssels eines Profils.
pub fn passphrase_key(profile_id: &str) -> String {
    format!("passphrase:{profile_id}")
}

/// Schlüssel für den Vermerk, für welches Ziel das Passwort eines Profils gespeichert wurde.
pub fn target_key(profile_id: &str) -> String {
    format!("target:{profile_id}")
}

/// Wohin ein Passwort geschickt wird: Protokoll, Benutzer, Host und Port. Ändert sich eines davon, ist es ein
/// anderes Ziel.
pub fn target_of(profile: &Profile) -> String {
    format!(
        "{}|{}@{}:{}",
        profile.protocol.as_deref().unwrap_or("ssh"),
        profile.user,
        profile.host.to_lowercase(),
        profile.port
    )
}

/// Das gespeicherte Passwort eines Profils – aber nur für das Ziel, für das es gespeichert wurde.
///
/// Ein Passwort gehört zu einem Server, nicht zu einer Kennung: Ein Profil kann auf einen anderen Host zeigen,
/// ohne dass der Benutzer es so gewollt hat (eine importierte Datei mit derselben Kennung, ein geänderter Eintrag
/// in `~/.ssh/config`, eine von Hand bearbeitete `profiles.json`). Dann wird das Passwort vergessen statt
/// verschickt, und der Benutzer wird gefragt. Ein Passwort ohne Vermerk (von einer älteren Version gespeichert)
/// gilt für das Ziel, das das Profil jetzt hat, und bekommt den Vermerk.
pub fn saved_password(store: &dyn SecretStore, profile: &Profile) -> Option<String> {
    let saved = store.saved_password(profile, &|| Some(target_of(profile)));
    saved.ok().flatten().map(|saved| saved.secret)
}

/// Zu welchen Profilen ein Passwort oder eine Passphrase gespeichert ist. Wie bei [`saved_password`] wird ein Passwort, das
/// zu einem anderen Ziel gehört, dabei vergessen – außer unter Linux: Dort fragt die Liste den Schlüsselbund nicht.
pub fn have_saved(store: &dyn SecretStore, profiles: &[Profile]) -> Vec<bool> {
    store.have_saved(profiles)
}

/// Speichert das Passwort eines Profils samt dem Ziel, für das es gilt.
pub fn save_password(store: &dyn SecretStore, profile: &Profile, label: &str, password: &str) -> Result<(), String> {
    store.save_password(profile, label, password)
}

/// Vergisst alles zu einem Profil: Passwort, Vermerk und Passphrase. Ein Fehler heißt, dass nicht alles gelöscht ist –
/// es gilt trotzdem nicht mehr und wird gelöscht, sobald es geht.
pub fn forget_all(store: &dyn SecretStore, profile_id: &str) -> Result<(), String> {
    store.forget(profile_id)
}

/// Gibt jedem gespeicherten Passwort ohne Vermerk das Ziel, das sein Profil jetzt hat. Läuft beim Start, bevor
/// irgendetwas ein Profil ändern kann – danach folgt kein Passwort mehr einem Profil zu einem anderen Server.
pub fn bind_unbound(store: &dyn SecretStore, profiles: &[Profile]) {
    store.bind_unbound(profiles);
}

/// Wie eine Ablage, die nur Schlüssel und Geheimnisse kennt, Passwort und Vermerk hält.
mod plain {
    use super::{Profile, SecretStore, password_key, target_key, target_of};

    pub(super) fn saved_password<S: SecretStore + ?Sized>(store: &S, profile: &Profile) -> Option<String> {
        let password = store.get(&password_key(&profile.id))?;
        // Ein lokales Terminal meldet niemanden an; was von früher (als Server) daliegt, wird vergessen.
        if profile.is_local() {
            forget_password(store, &profile.id);
            return None;
        }

        let target = target_of(profile);
        match store.get(&target_key(&profile.id)) {
            Some(bound) if bound == target => Some(password),
            Some(_) => {
                forget_password(store, &profile.id);
                None
            }
            None => {
                let _ = store.set(&target_key(&profile.id), "NexusSSH", &target);
                Some(password)
            }
        }
    }

    pub(super) fn save_password<S: SecretStore + ?Sized>(
        store: &S,
        profile: &Profile,
        label: &str,
        password: &str,
    ) -> Result<(), String> {
        if profile.is_local() {
            return Err("a local terminal has no password".to_owned());
        }

        store.set(&password_key(&profile.id), label, password)?;
        store.set(&target_key(&profile.id), "NexusSSH", &target_of(profile))
    }

    pub(super) fn forget_password<S: SecretStore + ?Sized>(store: &S, profile_id: &str) {
        store.delete(&password_key(profile_id));
        store.delete(&target_key(profile_id));
    }

    pub(super) fn bind_unbound<S: SecretStore + ?Sized>(store: &S, profiles: &[Profile]) {
        for profile in profiles {
            if store.get(&password_key(&profile.id)).is_some() && store.get(&target_key(&profile.id)).is_none() {
                let _ = store.set(&target_key(&profile.id), "NexusSSH", &target_of(profile));
            }
        }
    }
}

/// Ablage nur im Arbeitsspeicher – für Tests und Plattformen ohne Schlüsselbund.
#[derive(Default)]
pub struct MemorySecretStore {
    entries: Mutex<HashMap<String, String>>,
}

impl SecretStore for MemorySecretStore {
    fn get(&self, key: &str) -> Option<String> {
        self.entries.lock().ok()?.get(key).cloned()
    }

    fn set(&self, key: &str, _label: &str, secret: &str) -> Result<(), String> {
        self.entries
            .lock()
            .map_err(|_| "secret store is unavailable".to_owned())?
            .insert(key.to_owned(), secret.to_owned());
        Ok(())
    }

    fn delete(&self, key: &str) {
        if let Ok(mut entries) = self.entries.lock() {
            entries.remove(key);
        }
    }
}

/// Für die Zufallstests: was ein Eintrag des Schlüsselbunds und was die Datei enthält, in der steht, was davon gilt.
#[cfg(target_os = "linux")]
pub(crate) fn exercise(entry: bool, data: &[u8]) {
    if entry {
        entry::exercise(data);
    } else {
        registry::exercise(data);
    }
}

#[cfg(windows)]
pub use windows::CredentialManager;

#[cfg(windows)]
mod windows {
    use std::ptr;

    use windows_sys::Win32::Foundation::GetLastError;
    use windows_sys::Win32::Security::Credentials::{
        CRED_PERSIST_LOCAL_MACHINE, CRED_TYPE_GENERIC, CREDENTIALW, CredDeleteW, CredFree, CredReadW, CredWriteW,
    };

    use super::SecretStore;

    /// Windows Credential Manager, Einträge vom Typ „Generisch“ unter `NexusSSH:<schlüssel>`.
    ///
    /// Die Einträge gehören dem angemeldeten Windows-Benutzer und sind mit dessen Anmeldung geschützt (DPAPI).
    #[derive(Default)]
    pub struct CredentialManager;

    fn target(key: &str) -> Vec<u16> {
        format!("NexusSSH:{key}").encode_utf16().chain(Some(0)).collect()
    }

    impl SecretStore for CredentialManager {
        fn get(&self, key: &str) -> Option<String> {
            let target = target(key);
            let mut credential: *mut CREDENTIALW = ptr::null_mut();

            // SAFETY: `target` ist NUL-terminiert und lebt über den Aufruf hinaus. Bei Erfolg zeigt
            // `credential` auf einen von Windows angelegten Block, den wir lesen und mit CredFree freigeben.
            unsafe {
                if CredReadW(target.as_ptr(), CRED_TYPE_GENERIC, 0, &mut credential) == 0 || credential.is_null() {
                    return None;
                }

                let blob = (*credential).CredentialBlob;
                let size = (*credential).CredentialBlobSize as usize;
                let secret = if blob.is_null() {
                    None
                } else {
                    String::from_utf8(std::slice::from_raw_parts(blob, size).to_vec()).ok()
                };
                CredFree(credential.cast());
                secret
            }
        }

        fn set(&self, key: &str, label: &str, secret: &str) -> Result<(), String> {
            let mut target = target(key);
            let mut user: Vec<u16> = label.encode_utf16().chain(Some(0)).collect();
            let mut blob = secret.as_bytes().to_vec();
            let blob_size = u32::try_from(blob.len()).map_err(|_| "secret is too long".to_owned())?;

            // SAFETY: Alle Zeiger in `credential` zeigen auf Puffer, die bis nach dem Aufruf leben; die
            // übrigen Felder sind laut Dokumentation mit 0 gültig.
            let written = unsafe {
                let mut credential: CREDENTIALW = std::mem::zeroed();
                credential.Type = CRED_TYPE_GENERIC;
                credential.TargetName = target.as_mut_ptr();
                credential.UserName = user.as_mut_ptr();
                credential.CredentialBlob = blob.as_mut_ptr();
                credential.CredentialBlobSize = blob_size;
                credential.Persist = CRED_PERSIST_LOCAL_MACHINE;
                CredWriteW(&credential, 0)
            };

            // Die Kopie des Geheimnisses nicht länger als nötig im Speicher lassen.
            blob.fill(0);

            if written == 0 {
                // SAFETY: liest nur den Fehlercode des aufrufenden Threads.
                return Err(format!("CredWriteW failed with error {}", unsafe { GetLastError() }));
            }

            Ok(())
        }

        fn delete(&self, key: &str) {
            let target = target(key);
            // SAFETY: `target` ist NUL-terminiert und lebt über den Aufruf hinaus.
            unsafe {
                CredDeleteW(target.as_ptr(), CRED_TYPE_GENERIC, 0);
            }
        }
    }

    #[cfg(test)]
    mod tests {
        use super::*;

        #[test]
        fn a_secret_round_trips_through_the_credential_manager() {
            let store = CredentialManager;
            let key = format!("test:{}", std::process::id());
            store.delete(&key);
            assert_eq!(store.get(&key), None);

            store.set(&key, "nexus-core test", "pässwörd ✓").unwrap();
            assert_eq!(store.get(&key).as_deref(), Some("pässwörd ✓"));

            store.set(&key, "nexus-core test", "second").unwrap();
            assert_eq!(store.get(&key).as_deref(), Some("second"));

            store.delete(&key);
            assert_eq!(store.get(&key), None);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_memory_store_keeps_and_forgets() {
        let store = MemorySecretStore::default();
        assert_eq!(store.get("a"), None);

        store.set("a", "label", "one").unwrap();
        assert_eq!(store.get("a").as_deref(), Some("one"));

        store.delete("a");
        assert_eq!(store.get("a"), None);
    }

    #[test]
    fn a_saved_password_does_not_follow_its_profile_to_another_target() {
        let store = MemorySecretStore::default();
        let profile = crate::profiles::Profile {
            id: "p1".to_owned(),
            host: "Web.Example".to_owned(),
            user: "deploy".to_owned(),
            port: 22,
            ..crate::profiles::Profile::default()
        };
        save_password(&store, &profile, "deploy@web.example", "geheim").unwrap();
        assert_eq!(saved_password(&store, &profile).as_deref(), Some("geheim"));

        // Groß- und Kleinschreibung des Hosts ist kein anderes Ziel.
        let same = crate::profiles::Profile {
            host: "web.example".to_owned(),
            ..profile.clone()
        };
        assert_eq!(saved_password(&store, &same).as_deref(), Some("geheim"));

        // Ein anderer Host, Port, Benutzer oder ein anderes Protokoll: Das Passwort wird vergessen, nicht verschickt
        // – und kommt auch nicht wieder, wenn das Profil zurückgestellt wird.
        for moved in [
            crate::profiles::Profile {
                host: "attacker.example".to_owned(),
                ..profile.clone()
            },
            crate::profiles::Profile {
                port: 2222,
                ..profile.clone()
            },
            crate::profiles::Profile {
                user: "root".to_owned(),
                ..profile.clone()
            },
            crate::profiles::Profile {
                protocol: Some("ftp".to_owned()),
                ..profile.clone()
            },
        ] {
            save_password(&store, &profile, "deploy@web.example", "geheim").unwrap();
            assert_eq!(saved_password(&store, &moved), None, "{}", target_of(&moved));
            assert_eq!(saved_password(&store, &profile), None);
            assert_eq!(store.get(&password_key("p1")), None);
        }
    }

    #[test]
    fn a_local_terminal_has_no_password() {
        let store = MemorySecretStore::default();
        let local = crate::profiles::Profile {
            id: "p1".to_owned(),
            protocol: Some("local".to_owned()),
            host: "cmd".to_owned(),
            ..crate::profiles::Profile::default()
        };

        assert!(save_password(&store, &local, "cmd", "geheim").is_err());
        assert_eq!(store.get(&password_key("p1")), None);

        // Auch eines aus der Zeit, als das Profil noch ein Server war, kommt nicht zum Vorschein – auch ohne Vermerk.
        store.set(&password_key("p1"), "x", "alt").unwrap();
        assert_eq!(saved_password(&store, &local), None);
        assert_eq!(store.get(&password_key("p1")), None);
    }

    #[test]
    fn a_password_from_an_older_version_is_bound_to_the_target_it_has_now() {
        let store = MemorySecretStore::default();
        let profile = crate::profiles::Profile {
            id: "p1".to_owned(),
            host: "web.example".to_owned(),
            user: "deploy".to_owned(),
            port: 22,
            ..crate::profiles::Profile::default()
        };
        store.set(&password_key("p1"), "label", "geheim").unwrap();
        bind_unbound(&store, std::slice::from_ref(&profile));
        assert_eq!(
            store.get(&target_key("p1")).as_deref(),
            Some("ssh|deploy@web.example:22")
        );

        let moved = crate::profiles::Profile {
            host: "attacker.example".to_owned(),
            ..profile.clone()
        };
        assert_eq!(saved_password(&store, &moved), None);

        // Ohne den Durchgang beim Start: Der erste Gebrauch bindet.
        store.set(&password_key("p1"), "label", "geheim").unwrap();
        assert_eq!(saved_password(&store, &profile).as_deref(), Some("geheim"));
        assert_eq!(saved_password(&store, &moved), None);

        forget_all(&store, "p1").unwrap();
        assert_eq!(store.get(&target_key("p1")), None);
    }

    #[test]
    fn the_list_of_profiles_knows_whose_password_or_passphrase_is_saved() {
        let store = MemorySecretStore::default();
        let profile = |id: &str| crate::profiles::Profile {
            id: id.to_owned(),
            host: "web.example".to_owned(),
            user: "deploy".to_owned(),
            port: 22,
            ..crate::profiles::Profile::default()
        };
        let profiles = [profile("a"), profile("b"), profile("c"), profile("d")];
        save_password(&store, &profiles[0], "label", "geheim").unwrap();
        store.set(&passphrase_key("b"), "label", "sesam").unwrap();
        // Für ein anderes Ziel gespeichert: zählt nicht – und ist danach vergessen.
        save_password(
            &store,
            &crate::profiles::Profile {
                port: 2222,
                ..profile("d")
            },
            "label",
            "geheim",
        )
        .unwrap();

        assert_eq!(have_saved(&store, &profiles), [true, true, false, false]);
        assert_eq!(store.get(&password_key("d")), None);
    }

    #[test]
    fn password_and_passphrase_use_different_keys() {
        assert_ne!(password_key("p1"), passphrase_key("p1"));
    }
}
