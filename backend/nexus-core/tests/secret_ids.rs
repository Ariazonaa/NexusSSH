//! Vergessen ist an das gebunden, was gelesen wurde: Der Kern gibt die Kennung, die er mit einem Geheimnis bekam, beim
//! Ablehnen genau so zurück, und wo ein Passwort hingehört, sagt ihm das gespeicherte Profil, nicht das der Sitzung.

mod common;

use std::sync::{Arc, Mutex};

use common::{Fixture, authorized, user_key, with_password};
use nexus_core::profiles::Profile;
use nexus_core::secrets::{Kind, MemorySecretStore, Saved, SecretId, SecretStore, passphrase_key, password_key};
use nexus_testserver::{FtpOptions, Options, TimeSetting, start_ftp};
use russh::keys::ssh_key::LineEnding;
use serde_json::json;

const PASSWORD_ID: SecretId = 7;
const PASSPHRASE_ID: SecretId = 8;

/// Gibt zu allem eine Kennung heraus und schreibt mit, was zu vergessen ist und welches Ziel es jetzt gäbe.
#[derive(Default)]
struct Recording {
    memory: MemorySecretStore,
    rejected: Mutex<Vec<(Kind, String, Option<SecretId>)>>,
    current: Mutex<Vec<Option<String>>>,
}

impl SecretStore for Recording {
    fn get(&self, key: &str) -> Option<String> {
        self.memory.get(key)
    }

    fn set(&self, key: &str, label: &str, secret: &str) -> Result<(), String> {
        self.memory.set(key, label, secret)
    }

    fn delete(&self, key: &str) {
        self.memory.delete(key);
    }

    fn saved_password(&self, profile: &Profile, current: &dyn Fn() -> Option<String>) -> Result<Option<Saved>, String> {
        self.current.lock().unwrap().push(current());
        let id = Some(PASSWORD_ID);
        Ok(self.get(&password_key(&profile.id)).map(|secret| Saved { secret, id }))
    }

    fn saved_passphrase(&self, profile_id: &str) -> Option<Saved> {
        let id = Some(PASSPHRASE_ID);
        self.get(&passphrase_key(profile_id)).map(|secret| Saved { secret, id })
    }

    fn reject(&self, kind: Kind, profile_id: &str, id: Option<SecretId>) -> Result<(), String> {
        self.rejected.lock().unwrap().push((kind, profile_id.to_owned(), id));
        Err("it is still there".to_owned())
    }
}

/// Ein Kern über dieser Ablage.
fn recording(options: Options) -> (Fixture, Arc<Recording>) {
    let (mut fixture, secrets) = (Fixture::new(options), Arc::new(Recording::default()));
    fixture.restart_core_with(secrets.clone());
    (fixture, secrets)
}

fn assert_rejected(fixture: &Fixture, secrets: &Recording, profile: &str, kind: Kind, id: SecretId) {
    let rejected = secrets.rejected.lock().unwrap();
    assert_eq!(*rejected, [(kind, profile.to_owned(), Some(id))]);
    fixture.recorder.find("what stays is said", |event| {
        event["event"] == "core.warning" && event["code"] == "secret_not_removed"
    });
}

#[test]
fn a_refused_ssh_password_is_forgotten_by_the_id_it_was_read_with() {
    let (fixture, secrets) = recording(with_password());
    let profile = fixture.profile(json!({}));
    secrets.set(&password_key(&profile), "demo", "veraltet").unwrap();
    fixture.open(1, &profile);
    fixture.trust_host_key();
    fixture.recorder.event("prompt.secret");
    assert_rejected(&fixture, &secrets, &profile, Kind::Password, PASSWORD_ID);
}

#[test]
fn a_refused_ftp_password_is_forgotten_by_the_id_it_was_read_with() {
    let (fixture, secrets) = recording(Options::default());
    let root = fixture.directory.join("ftp");
    std::fs::create_dir_all(&root).unwrap();
    let runtime = tokio::runtime::Runtime::new().unwrap();
    let server = start_ftp(FtpOptions {
        port: 0,
        login: ("demo".to_owned(), "geheim".to_owned()),
        root,
        tls: None,
        plain_list: false,
        active_only: false,
        refuse_active: false,
        blocked_active: false,
        latin1: false,
        forgets_restart: false,
        ipv6: false,
        mfmt: TimeSetting::Sets,
        dated_list: false,
        silent_feat: false,
        undated_mlsd: false,
        ..FtpOptions::default()
    });
    let port = runtime.block_on(server).unwrap().port();
    let profile = fixture.profile(json!({ "port": port, "protocol": "ftp", "ftp_tls": "none" }));
    secrets.set(&password_key(&profile), "demo", "veraltet").unwrap();
    fixture.open(1, &profile);
    fixture.recorder.event("prompt.secret");
    assert_rejected(&fixture, &secrets, &profile, Kind::Password, PASSWORD_ID);
}

#[test]
fn a_wrong_passphrase_is_forgotten_by_the_id_it_was_read_with() {
    let (fixture, secrets) = recording(Options {
        password: None,
        authorized_keys: authorized(),
        ..Options::default()
    });
    let path = fixture.directory.join("mein_schluessel");
    let encrypted = user_key().encrypt(&mut russh::keys::key::safe_rng(), "sesam").unwrap();
    std::fs::write(&path, encrypted.to_openssh(LineEnding::LF).unwrap().as_bytes()).unwrap();
    let profile = fixture.profile(json!({ "key_path": path }));
    secrets.set(&passphrase_key(&profile), "demo", "veraltet").unwrap();
    fixture.open(1, &profile);
    fixture.trust_host_key();
    fixture.recorder.event("prompt.secret");
    assert_rejected(&fixture, &secrets, &profile, Kind::Passphrase, PASSPHRASE_ID);
}

#[test]
fn where_a_password_belongs_is_what_the_stored_profile_says_now() {
    let (fixture, secrets) = recording(with_password());
    let profile = fixture.profile(json!({}));
    fixture.open(1, &profile);
    // Die Sitzung hält das Profil, wie es beim Öffnen war; inzwischen zeigt es woandershin.
    let prompt = fixture.recorder.event("prompt.host_key");
    fixture.profile(json!({ "id": profile, "host": "moved.example" }));
    fixture.answer(&prompt, json!({ "accept": true }));
    fixture.recorder.event("prompt.secret");
    let moved = format!("ssh|demo@moved.example:{}", fixture.port);
    assert_eq!(*secrets.current.lock().unwrap(), [Some(moved)]);
}
