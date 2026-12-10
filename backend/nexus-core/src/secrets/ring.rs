//! Die Naht zum Schlüsselbund-Dienst: was [`super::linux`] von ihm braucht, und wie er wirklich zu erreichen ist. Die
//! Regeln (wann gefragt, gespeichert, vergessen wird) stehen dort; die Tests spielen den Dienst und die Zeit hier nach.

use std::collections::HashMap;
use std::time::{Duration, Instant};

use secret_service::{Collection, EncryptionType, Error, SecretService};
use zeroize::Zeroizing;

use super::{SecretId, entry};

/// Woran die Einträge der App zu erkennen sind (dazu `key`).
const APPLICATION: &str = "NexusSSH";

/// Warum der Dienst etwas nicht tat. Was er dazu sagt, kommt nicht mit: Der Grund geht in Ereignisse.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum Fault {
    /// Es gibt keinen Dienst oder keinen Standard-Schlüsselbund.
    Absent,
    Locked,
    Broken,
}

/// Was in einem Eintrag liegt, ungeprüft.
pub(super) type Value = Zeroizing<Vec<u8>>;

/// Eine Verbindung zum Dienst. Alles gilt dem Standard-Schlüsselbund.
pub(super) trait Ring {
    async fn is_locked(&self) -> Result<bool, Fault>;

    /// Lässt den Dienst den Benutzer fragen und wartet auf dessen Antwort.
    async fn unlock(&self) -> Result<(), Fault>;

    /// Alles, was unter dem Schlüssel liegt – von wem auch immer. Gewöhnlich ist es einer.
    async fn read(&self, key: &str) -> Result<Vec<Value>, Fault>;

    /// Legt den Eintrag an oder ersetzt ihn.
    async fn write(&self, key: &str, label: &str, value: &str) -> Result<(), Fault>;

    /// Löscht unter dem Schlüssel, was genau diese Kennung trägt. `false`: Da lag nichts davon.
    async fn remove(&self, key: &str, id: SecretId) -> Result<bool, Fault>;
}

/// Verbindet mit dem Dienst – und nennt die Zeit, nach der Fristen gehen. Sie läuft gleichmäßig und sagt nichts über das
/// Datum; über Geheimnisse entscheidet sie nie.
pub(super) trait Opener: 'static {
    type Ring: Ring + 'static;

    async fn open(&self) -> Result<Self::Ring, Fault>;

    fn now(&self) -> Instant {
        Instant::now()
    }

    async fn sleep_until(&self, when: Instant) {
        tokio::time::sleep_until(when.into()).await;
    }
}

/// Die Fristen.
#[derive(Clone, Copy)]
pub(super) struct Times {
    /// So lange wartet ein Aufrufer höchstens auf den eigenen Thread.
    pub wait: Duration,
    /// So lange dieser auf den Dienst – etwas kürzer: Wer wartet, bekommt dessen Antwort statt eines Ablaufs.
    pub limit: Duration,
    /// So viele Takte muss ein einzelner Aufruf ohne Antwort sein, damit der Dienst als stumm gilt. Gezählt, nicht gemessen:
    /// Kommt der eigene Thread eine Weile nicht dran, hat nicht der Dienst geschwiegen.
    pub silent: u32,
    pub tick: Duration,
    /// So lange wird ein Dienst, der geschwiegen hat, nicht wieder gefragt.
    pub rest: Duration,
    /// So lange hat der Benutzer Zeit, den Schlüsselbund zu entsperren.
    pub unlock: Duration,
    /// So lange wartet ein Prozess höchstens auf einen anderen, der gerade die Datei schreibt …
    pub write: Duration,
    /// … und auf einen, der gerade im Schlüsselbund etwas ändert.
    pub change: Duration,
}

pub(super) const TIMES: Times = Times {
    wait: Duration::from_secs(2),
    limit: Duration::from_millis(1900),
    silent: 10,
    tick: Duration::from_millis(100),
    rest: Duration::from_secs(30),
    unlock: Duration::from_secs(60),
    write: Duration::from_millis(500),
    change: Duration::from_millis(500),
};

/// Der Secret Service des Desktops.
#[derive(Clone)]
pub(super) struct Desktop;

pub(super) struct DesktopRing(SecretService<'static>);

impl Opener for Desktop {
    type Ring = DesktopRing;

    // Immer verschlüsselt (Diffie-Hellman): Die Bibliothek weicht nicht auf „plain“ aus, und hier bittet niemand darum.
    async fn open(&self) -> Result<DesktopRing, Fault> {
        with_another_key(async || SecretService::connect(EncryptionType::Dh).await.map(DesktopRing)).await
    }
}

/// Versucht es nach einer Ablehnung noch einmal, mit einem neuen Schlüsselpaar: Die Bibliothek (5.2) schickt ihren
/// öffentlichen Schlüssel ohne führende Nullen, und KWallet lehnt einen kürzeren ab – das träfe etwa jede 256.
/// Verbindung.
async fn with_another_key<T>(open: impl AsyncFn() -> Result<T, Error>) -> Result<T, Fault> {
    match open().await {
        Ok(opened) => Ok(opened),
        Err(error) if fault(&error) == Fault::Broken => open().await.map_err(|error| fault(&error)),
        Err(error) => Err(fault(&error)),
    }
}

fn fault(error: &Error) -> Fault {
    match error {
        Error::Locked => Fault::Locked,
        Error::Unavailable | Error::NoResult => Fault::Absent,
        Error::Zbus(_) | Error::ZbusFdo(_) => named(&error.to_string()),
        _ => Fault::Broken,
    }
}

/// Der Name eines Fehlers steht nur im Text.
fn named(text: &str) -> Fault {
    if text.contains("org.freedesktop.Secret.Error.IsLocked") {
        Fault::Locked
    } else if text.contains("DBus.Error.ServiceUnknown") {
        // Kein Programm stellt den Dienst bereit.
        Fault::Absent
    } else {
        Fault::Broken
    }
}

fn attributes(key: &str) -> HashMap<&str, &str> {
    HashMap::from([("application", APPLICATION), ("key", key)])
}

impl DesktopRing {
    async fn collection(&self) -> Result<Collection<'_>, Error> {
        self.0.get_default_collection().await
    }
}

impl Ring for DesktopRing {
    async fn is_locked(&self) -> Result<bool, Fault> {
        let locked = async { self.collection().await?.is_locked().await };
        locked.await.map_err(|error| fault(&error))
    }

    async fn unlock(&self) -> Result<(), Fault> {
        let unlocking = async { self.collection().await?.unlock().await };
        unlocking.await.map_err(|error| fault(&error))
    }

    async fn read(&self, key: &str) -> Result<Vec<Value>, Fault> {
        let reading = async {
            let mut values = Vec::new();
            for item in self.collection().await?.search_items(attributes(key)).await? {
                values.push(Zeroizing::new(item.get_secret().await?));
            }

            Ok(values)
        };
        reading.await.map_err(|error: Error| fault(&error))
    }

    async fn write(&self, key: &str, label: &str, value: &str) -> Result<(), Fault> {
        let writing = async {
            let collection = self.collection().await?;
            let label = format!("{APPLICATION}: {label}");
            collection
                .create_item(&label, attributes(key), value.as_bytes(), true, "text/plain")
                .await
                .map(drop)
        };
        writing.await.map_err(|error: Error| fault(&error))
    }

    async fn remove(&self, key: &str, id: SecretId) -> Result<bool, Fault> {
        let removing = async {
            let mut removed = false;
            for item in self.collection().await?.search_items(attributes(key)).await? {
                let value = Zeroizing::new(item.get_secret().await?);
                if entry::parse(&value).is_some_and(|entry| entry.id == id) {
                    item.delete().await?;
                    removed = true;
                }
            }

            Ok(removed)
        };
        removing.await.map_err(|error: Error| fault(&error))
    }
}

#[cfg(test)]
mod tests {
    use std::cell::Cell;

    use super::*;

    #[test]
    fn a_locked_collection_is_told_from_a_missing_service_and_from_any_other_error() {
        // So antwortet gnome-keyring 48 auf `CreateItem`.
        let locked = "org.freedesktop.Secret.Error.IsLocked: Cannot create an item in a locked collection";
        assert_eq!(named(&format!("zbus error: {locked}")), Fault::Locked);
        let unknown = "org.freedesktop.DBus.Error.ServiceUnknown: The name is not activatable";
        assert_eq!(named(&format!("zbus error: {unknown}")), Fault::Absent);
        let session = "org.freedesktop.Secret.Error.NoSession: The session does not exist";
        assert_eq!(named(&format!("zbus error: {session}")), Fault::Broken);
        assert_eq!(fault(&Error::Locked), Fault::Locked);
    }

    #[tokio::test]
    async fn a_refused_key_is_tried_again_once_with_another_one() {
        let tries = Cell::new(0);
        let outcome = async |answers: &[Result<(), Error>]| {
            tries.set(0);
            with_another_key(async || {
                tries.set(tries.get() + 1);
                match &answers[tries.get() - 1] {
                    Ok(()) => Ok(()),
                    Err(Error::Unavailable) => Err(Error::Unavailable),
                    Err(_) => Err(Error::Crypto("Client public key size is invalid")),
                }
            })
            .await
        };
        let refused = || Err(Error::Crypto("refused"));

        assert_eq!(outcome(&[Ok(())]).await, Ok(()));
        assert_eq!(tries.get(), 1);
        assert_eq!(outcome(&[refused(), Ok(())]).await, Ok(()));
        assert_eq!(tries.get(), 2);
        assert_eq!(outcome(&[refused(), refused()]).await, Err(Fault::Broken));
        assert_eq!(tries.get(), 2);
        // Wo kein Dienst ist, hilft kein anderer Schlüssel.
        assert_eq!(outcome(&[Err(Error::Unavailable)]).await, Err(Fault::Absent));
        assert_eq!(tries.get(), 1);
    }
}
