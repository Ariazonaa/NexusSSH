//! Entsperren eines gesperrten Schlüsselbunds über den Kern (SSH-Passwort, Passphrase und FTP). Läuft auf jedem
//! Betriebssystem gegen eine nachgespielte Ablage, ohne echte Wartezeiten.

mod common;

use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use common::{Fixture, authorized, user_key, with_password};
use nexus_core::profiles::Profile;
use nexus_core::protocol::UnlockState;
use nexus_core::secrets::{MemorySecretStore, Saved, SecretStore, UnlockStatus, passphrase_key, password_key};
use nexus_testserver::{FtpOptions, Options, TimeSetting, start_ftp};
use russh::keys::ssh_key::LineEnding;
use serde_json::json;
use tokio::sync::{broadcast, watch};

type Hook = Box<dyn FnOnce() + Send>;

/// Ablage, die gesperrt startet und erst entsperrt, wenn der Test [`LockedStore::finish`] ruft.
struct LockedStore {
    memory: MemorySecretStore,
    locked: AtomicBool,
    declined: AtomicBool,
    locked_reads: AtomicUsize,
    persistent: watch::Sender<bool>,
    unlock: watch::Sender<UnlockStatus>,
    unlock_events: broadcast::Sender<UnlockState>,
    gate: Mutex<()>,
    /// Einmaliger Haken direkt nach einem gesperrten Leseversuch – stellt das Zeitfenster zwischen
    /// `saved_password == None` und `wait_for_unlock` nach.
    after_locked_read: Mutex<Option<Hook>>,
}

impl LockedStore {
    fn new() -> Self {
        let (persistent, _) = watch::channel(false);
        let (unlock, _) = watch::channel(UnlockStatus::default());
        let (unlock_events, _) = broadcast::channel(16);
        Self {
            memory: MemorySecretStore::default(),
            locked: AtomicBool::new(true),
            declined: AtomicBool::new(false),
            locked_reads: AtomicUsize::new(0),
            persistent,
            unlock,
            unlock_events,
            gate: Mutex::new(()),
            after_locked_read: Mutex::new(None),
        }
    }

    fn seed(&self, key: &str, secret: &str) {
        self.memory.set(key, "test", secret).unwrap();
    }

    fn wait_for_locked_reads(&self, expected: usize) {
        let deadline = Instant::now() + common::patience();
        while self.locked_reads.load(Ordering::Acquire) < expected {
            assert!(
                Instant::now() < deadline,
                "erwartet {expected} gesperrte Leseversuche, gesehen {}",
                self.locked_reads.load(Ordering::Acquire)
            );
            std::thread::sleep(Duration::from_millis(5));
        }
    }

    fn begin_unlock(&self) {
        let _guard = self.gate.lock().unwrap();
        if !self.locked.load(Ordering::Acquire)
            || self.declined.load(Ordering::Acquire)
            || self.unlock.borrow().state == Some(UnlockState::Unlocking)
        {
            return;
        }

        let round = self.unlock.borrow().round + 1;
        // send_replace setzt den Wert auch ohne Zuhörer (wie send_if_modified im echten Speicher).
        self.unlock.send_replace(UnlockStatus {
            round,
            state: Some(UnlockState::Unlocking),
        });
        let _ = self.unlock_events.send(UnlockState::Unlocking);
    }

    fn finish(&self, unlocked: bool) {
        let _guard = self.gate.lock().unwrap();
        if unlocked {
            self.locked.store(false, Ordering::Release);
            self.persistent.send_replace(true);
        } else {
            self.declined.store(true, Ordering::Release);
        }

        let state = if unlocked {
            UnlockState::Unlocked
        } else {
            UnlockState::Declined
        };
        let round = self.unlock.borrow().round;
        // send_replace setzt den Wert auch ohne Zuhörer (wie send_if_modified im echten Speicher).
        self.unlock.send_replace(UnlockStatus {
            round,
            state: Some(state),
        });
        let _ = self.unlock_events.send(state);
    }
}

impl SecretStore for LockedStore {
    fn get(&self, key: &str) -> Option<String> {
        if self.locked.load(Ordering::Acquire) {
            return None;
        }

        self.memory.get(key)
    }

    fn set(&self, key: &str, label: &str, secret: &str) -> Result<(), String> {
        if self.locked.load(Ordering::Acquire) {
            return Err("locked".to_owned());
        }

        self.memory.set(key, label, secret)
    }

    fn delete(&self, key: &str) {
        self.memory.delete(key);
    }

    fn saved_password(
        &self,
        profile: &Profile,
        _current: &dyn Fn() -> Option<String>,
    ) -> Result<Option<Saved>, String> {
        let key = password_key(&profile.id);
        if self.locked.load(Ordering::Acquire) {
            self.locked_reads.fetch_add(1, Ordering::AcqRel);
            if self.memory.get(&key).is_some() {
                self.begin_unlock();
            }
            let hook = self.after_locked_read.lock().unwrap().take();
            if let Some(hook) = hook {
                hook();
            }

            return Ok(None);
        }

        Ok(self.memory.get(&key).map(|secret| Saved { secret, id: None }))
    }

    fn save_password(&self, profile: &Profile, label: &str, password: &str) -> Result<(), String> {
        self.set(&password_key(&profile.id), label, password)
    }

    fn have_saved(&self, profiles: &[Profile]) -> Vec<bool> {
        profiles
            .iter()
            .map(|profile| {
                self.memory.get(&password_key(&profile.id)).is_some()
                    || self.memory.get(&passphrase_key(&profile.id)).is_some()
            })
            .collect()
    }

    fn saved_passphrase(&self, profile_id: &str) -> Option<Saved> {
        let key = passphrase_key(profile_id);
        if self.locked.load(Ordering::Acquire) {
            if self.memory.get(&key).is_some() {
                self.begin_unlock();
            }

            return None;
        }

        self.memory.get(&key).map(|secret| Saved { secret, id: None })
    }

    fn bind_unbound(&self, _profiles: &[Profile]) {}

    fn forget(&self, profile_id: &str) -> Result<(), String> {
        if self.locked.load(Ordering::Acquire) {
            if self.memory.get(&password_key(profile_id)).is_some()
                || self.memory.get(&passphrase_key(profile_id)).is_some()
            {
                self.begin_unlock();
                return Err("the keyring is locked".to_owned());
            }

            return Ok(());
        }

        self.memory.forget(profile_id)
    }

    fn soon_needed(&self) {
        if self.locked.load(Ordering::Acquire) {
            self.begin_unlock();
        }
    }

    fn persistent(&self) -> Option<watch::Receiver<bool>> {
        Some(self.persistent.subscribe())
    }

    fn unlock_status(&self) -> Option<watch::Receiver<UnlockStatus>> {
        Some(self.unlock.subscribe())
    }

    fn unlock_events(&self) -> Option<broadcast::Receiver<UnlockState>> {
        Some(self.unlock_events.subscribe())
    }
}

fn fixture_with_locked(options: Options) -> (Fixture, Arc<LockedStore>) {
    let (mut fixture, store) = (Fixture::new(options), Arc::new(LockedStore::new()));
    fixture.restart_core_with(store.clone());
    (fixture, store)
}

#[test]
fn ssh_waits_for_keyring_unlock_and_uses_saved_password_without_prompt() {
    let (fixture, store) = fixture_with_locked(with_password());
    let profile = fixture.profile(json!({}));
    store.seed(&password_key(&profile), "geheim");

    fixture.open(1, &profile);
    fixture.trust_host_key();
    fixture.recorder.find("unlocking", |event| {
        event["event"] == "secrets.unlock" && event["state"] == "unlocking"
    });
    assert!(!fixture.recorder.saw("prompt.secret"));

    store.finish(true);
    fixture.recorder.find("connected", |event| {
        event["event"] == "session.state" && event["state"] == "connected"
    });
    fixture.recorder.find("unlocked", |event| {
        event["event"] == "secrets.unlock" && event["state"] == "unlocked"
    });

    assert!(!fixture.recorder.saw("prompt.secret"));
    let all = fixture.recorder.everything();
    let persistent_at = all
        .iter()
        .position(|event| event["event"] == "secrets.persistent" && event["persistent"] == true)
        .expect("secrets.persistent: true");
    let unlocked_at = all
        .iter()
        .position(|event| event["event"] == "secrets.unlock" && event["state"] == "unlocked")
        .expect("secrets.unlock: unlocked");
    assert!(persistent_at < unlocked_at, "{all:#?}");
    assert!(all.iter().all(|event| !event.to_string().contains("geheim")));
}

#[test]
fn ssh_prompts_only_after_keyring_unlock_is_declined() {
    let (fixture, store) = fixture_with_locked(with_password());
    let profile = fixture.profile(json!({}));
    store.seed(&password_key(&profile), "geheim");

    fixture.open(1, &profile);
    fixture.trust_host_key();
    fixture.recorder.find("unlocking", |event| {
        event["event"] == "secrets.unlock" && event["state"] == "unlocking"
    });
    assert!(!fixture.recorder.saw("prompt.secret"));

    store.finish(false);
    fixture.recorder.find("declined", |event| {
        event["event"] == "secrets.unlock" && event["state"] == "declined"
    });
    let prompt = fixture.recorder.event("prompt.secret");
    fixture.answer(&prompt, json!({ "values": ["geheim"], "save": false }));
    fixture.recorder.find("connected", |event| {
        event["event"] == "session.state" && event["state"] == "connected"
    });
}

#[test]
fn ssh_waits_for_keyring_unlock_for_saved_passphrase_without_prompt() {
    let (fixture, store) = fixture_with_locked(Options {
        password: None,
        authorized_keys: authorized(),
        ..Options::default()
    });
    let path = fixture.directory.join("mein_schluessel");
    let encrypted = user_key().encrypt(&mut russh::keys::key::safe_rng(), "sesam").unwrap();
    std::fs::write(&path, encrypted.to_openssh(LineEnding::LF).unwrap().as_bytes()).unwrap();
    let profile = fixture.profile(json!({ "key_path": path }));
    store.seed(&passphrase_key(&profile), "sesam");

    fixture.open(1, &profile);
    fixture.trust_host_key();
    fixture.recorder.find("unlocking", |event| {
        event["event"] == "secrets.unlock" && event["state"] == "unlocking"
    });
    assert!(!fixture.recorder.saw("prompt.secret"));

    store.finish(true);
    fixture.recorder.find("connected", |event| {
        event["event"] == "session.state" && event["state"] == "connected"
    });
    fixture.recorder.find("unlocked", |event| {
        event["event"] == "secrets.unlock" && event["state"] == "unlocked"
    });
    assert!(!fixture.recorder.saw("prompt.secret"));
    let all = fixture.recorder.everything();
    assert!(all.iter().all(|event| !event.to_string().contains("sesam")));
}

#[test]
fn ftp_waits_for_keyring_unlock_and_uses_saved_password_without_prompt() {
    let (fixture, store) = fixture_with_locked(Options::default());
    let root = fixture.directory.join("ftp");
    std::fs::create_dir_all(&root).unwrap();
    let runtime = tokio::runtime::Runtime::new().unwrap();
    let server = start_ftp(FtpOptions {
        port: 0,
        login: ("demo".to_owned(), "geheim".to_owned()),
        root,
        tls: None,
        mfmt: TimeSetting::Sets,
        ..FtpOptions::default()
    });
    let port = runtime.block_on(server).unwrap().port();
    let profile = fixture.profile(json!({ "port": port, "protocol": "ftp", "ftp_tls": "none" }));
    store.seed(&password_key(&profile), "geheim");

    fixture.open(1, &profile);
    fixture.recorder.find("unlocking", |event| {
        event["event"] == "secrets.unlock" && event["state"] == "unlocking"
    });
    assert!(!fixture.recorder.saw("prompt.secret"));

    store.finish(true);
    fixture.recorder.find("connected", |event| {
        event["event"] == "session.state" && event["state"] == "connected"
    });
    fixture.recorder.find("unlocked", |event| {
        event["event"] == "secrets.unlock" && event["state"] == "unlocked"
    });
    assert!(!fixture.recorder.saw("prompt.secret"));
    let all = fixture.recorder.everything();
    assert!(all.iter().all(|event| !event.to_string().contains("geheim")));
}

#[test]
fn ssh_without_saved_password_waits_for_keyring_before_prompting() {
    let (fixture, store) = fixture_with_locked(with_password());
    let profile = fixture.profile(json!({}));

    fixture.open(1, &profile);
    fixture.trust_host_key();
    fixture.recorder.find("unlocking", |event| {
        event["event"] == "secrets.unlock" && event["state"] == "unlocking"
    });
    assert!(!fixture.recorder.saw("prompt.secret"));

    store.finish(true);
    fixture.recorder.find("unlocked", |event| {
        event["event"] == "secrets.unlock" && event["state"] == "unlocked"
    });
    let prompt = fixture.recorder.event("prompt.secret");
    fixture.answer(&prompt, json!({ "values": ["geheim"], "save": true }));
    fixture.recorder.find("connected", |event| {
        event["event"] == "session.state" && event["state"] == "connected"
    });

    assert_eq!(store.get(&password_key(&profile)).as_deref(), Some("geheim"));
}

#[test]
fn two_parallel_sessions_both_wait_for_unlock_and_connect_without_prompt() {
    let (fixture, store) = fixture_with_locked(with_password());
    let profile = fixture.profile(json!({}));
    store.seed(&password_key(&profile), "geheim");

    fixture.open(1, &profile);
    fixture.trust_host_key();
    fixture.recorder.find("unlocking", |event| {
        event["event"] == "secrets.unlock" && event["state"] == "unlocking"
    });

    // Zweite Sitzung öffnet parallel, während das Entsperren noch läuft (Host-Schlüssel ist schon bekannt).
    fixture.ok(json!({ "op": "session.open", "session": 2, "profile_id": profile, "cols": 80, "rows": 24 }));
    store.wait_for_locked_reads(2);
    assert!(!fixture.recorder.saw("prompt.secret"));

    store.finish(true);
    for session in [1, 2] {
        fixture.recorder.find("connected", |event| {
            event["event"] == "session.state" && event["session"] == session && event["state"] == "connected"
        });
    }

    assert!(!fixture.recorder.saw("prompt.secret"));
    let all = fixture.recorder.everything();
    let unlock_states: Vec<_> = all
        .iter()
        .filter(|event| event["event"] == "secrets.unlock")
        .map(|event| event["state"].as_str().unwrap())
        .collect();
    assert_eq!(unlock_states, ["unlocking", "unlocked"]);
    assert!(all.iter().all(|event| !event.to_string().contains("geheim")));
}

#[test]
fn second_session_rereads_when_unlock_finishes_right_after_locked_read() {
    let (fixture, store) = fixture_with_locked(with_password());
    let profile = fixture.profile(json!({}));
    store.seed(&password_key(&profile), "geheim");

    fixture.open(1, &profile);
    fixture.trust_host_key();
    fixture.recorder.find("unlocking", |event| {
        event["event"] == "secrets.unlock" && event["state"] == "unlocking"
    });

    // Genau zwischen dem gesperrten Leseversuch von Sitzung 2 und `wait_for_unlock` endet dieselbe Entsperr-Runde.
    let finish_store = Arc::clone(&store);
    *store.after_locked_read.lock().unwrap() = Some(Box::new(move || finish_store.finish(true)));

    fixture.ok(json!({ "op": "session.open", "session": 2, "profile_id": profile, "cols": 80, "rows": 24 }));
    for session in [1, 2] {
        fixture.recorder.find("connected", |event| {
            event["event"] == "session.state" && event["session"] == session && event["state"] == "connected"
        });
    }

    assert!(!fixture.recorder.saw("prompt.secret"));
}

#[test]
fn core_started_while_unlock_is_running_reports_it_in_events_and_profiles_list() {
    let mut fixture = Fixture::new(with_password());
    let store = Arc::new(LockedStore::new());
    store.begin_unlock();
    fixture.restart_core_with(store.clone());

    let listed = fixture.ok(json!({ "op": "profiles.list" }));
    assert_eq!(listed["secrets_unlocking"], true, "{listed}");
    fixture.recorder.find("initial unlocking", |event| {
        event["event"] == "secrets.unlock" && event["state"] == "unlocking"
    });

    store.finish(true);
    fixture.recorder.find("unlocked", |event| {
        event["event"] == "secrets.unlock" && event["state"] == "unlocked"
    });
    let listed = fixture.ok(json!({ "op": "profiles.list" }));
    assert!(listed.get("secrets_unlocking").is_none(), "{listed}");
}

#[test]
fn transient_profile_cleanup_at_start_reports_unlocking_event() {
    let mut fixture = Fixture::new(with_password());
    let transient = fixture.profile(json!({ "transient": true }));
    let store = Arc::new(LockedStore::new());
    store.seed(&password_key(&transient), "geheim");

    // Beim Start räumt `Core::new` das vorläufige Profil ab; das dabei ausgelöste Entsperren muss ankommen.
    fixture.restart_core_with(store.clone());

    let listed = fixture.ok(json!({ "op": "profiles.list" }));
    assert_eq!(listed["secrets_unlocking"], true, "{listed}");
    fixture.recorder.find("unlocking from drop_transient", |event| {
        event["event"] == "secrets.unlock" && event["state"] == "unlocking"
    });
    store.finish(false);
    fixture.recorder.find("declined", |event| {
        event["event"] == "secrets.unlock" && event["state"] == "declined"
    });
}
