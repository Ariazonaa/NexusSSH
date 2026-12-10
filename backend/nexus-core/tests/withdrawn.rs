//! Die Verbindung endet, während der Benutzer gefragt wird: Der Kern zieht die Frage zurück, statt auf eine Antwort zu warten,
//! die niemand mehr braucht. Dazwischen steht eine Weiterleitung, die der Test abreißt.

mod common;

use std::io::{Read, Write};
use std::net::{Shutdown, TcpListener, TcpStream};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use common::{Fixture, authorized, user_key, with_password};
use nexus_core::secrets::{SecretStore, password_key};
use nexus_testserver::{FtpOptions, Options, start_ftp};
use russh::keys::ssh_key::LineEnding;
use serde_json::{Value, json};

/// So schnell muss es auffallen.
const SOON: Duration = Duration::from_secs(5);

/// Reicht Verbindungen an einen Port weiter, bis der Test sie kappt.
struct Relay {
    port: u16,
    open: Arc<Mutex<Vec<TcpStream>>>,
}

impl Relay {
    fn to(port: u16) -> Self {
        let listener = TcpListener::bind(("127.0.0.1", 0)).unwrap();
        let relay = Self {
            port: listener.local_addr().unwrap().port(),
            open: Arc::default(),
        };
        let open = Arc::clone(&relay.open);
        std::thread::spawn(move || {
            for client in listener.incoming() {
                let (Ok(client), Ok(server)) = (client, TcpStream::connect(("127.0.0.1", port))) else {
                    return;
                };
                open.lock().unwrap().push(client.try_clone().unwrap());
                pass(client.try_clone().unwrap(), server.try_clone().unwrap());
                pass(server, client);
            }
        });
        relay
    }

    fn cut(&self) {
        for stream in self.open.lock().unwrap().drain(..) {
            let _ = stream.shutdown(Shutdown::Both);
        }
    }
}

fn pass(mut from: TcpStream, mut to: TcpStream) {
    std::thread::spawn(move || {
        let mut buffer = [0; 16 * 1024];
        while let Ok(read @ 1..) = from.read(&mut buffer) {
            if to.write_all(&buffer[..read]).is_err() {
                break;
            }
        }
        let _ = to.shutdown(Shutdown::Both);
    });
}

/// Kappt die Verbindung, während diese Frage offen ist, und prüft, was der Kern daraus macht.
fn cut_during(fixture: &Fixture, relay: &Relay, prompt: &Value) {
    let begun = Instant::now();
    relay.cut();
    let withdrawn = fixture
        .recorder
        .find_within(SOON, "die Frage ist zurückgezogen", |event| {
            event["event"] == "prompt.withdrawn"
        });
    assert_eq!(
        (&withdrawn["session"], &withdrawn["prompt"]),
        (&json!(1), &prompt["prompt"]),
        "{withdrawn}"
    );
    let closed = fixture.recorder.find_within(SOON, "das Ende", |event| {
        event["event"] == "session.state" && event["state"] == "closed"
    });
    assert_eq!(closed["reason"], "connection_lost", "{closed}");
    assert!(begun.elapsed() < SOON, "{:?}", begun.elapsed());

    // Wer jetzt noch antwortet, antwortet niemandem, und gefragt wird nichts mehr.
    let late = fixture.request(json!({ "op": "prompt.answer", "prompt": prompt["prompt"], "accept": true }));
    assert_eq!(late["error"], "unknown_prompt");
    let asked = fixture.recorder.everything();
    assert_eq!(
        asked.iter().rposition(|event| event["prompt"] == prompt["prompt"]),
        asked
            .iter()
            .rposition(|event| event["event"].as_str().unwrap().starts_with("prompt."))
    );
    assert_eq!(fixture.recorder.all("prompt.withdrawn").len(), 1);
}

#[test]
fn a_host_key_question_ends_with_the_connection_and_trusts_nobody() {
    let fixture = Fixture::new(with_password());
    let relay = Relay::to(fixture.port);
    let profile = fixture.profile(json!({ "port": relay.port }));
    fixture.open(1, &profile);
    let prompt = fixture.recorder.event("prompt.host_key");
    cut_during(&fixture, &relay, &prompt);
    assert!(!fixture.directory.join("data").join("known_hosts").exists());
}

#[test]
fn a_password_question_ends_with_the_connection() {
    let fixture = Fixture::new(with_password());
    let relay = Relay::to(fixture.port);
    let profile = fixture.profile(json!({ "port": relay.port }));
    fixture.open(1, &profile);
    fixture.trust_host_key();
    let prompt = fixture.recorder.event("prompt.secret");
    assert_eq!(prompt["kind"], "password");
    cut_during(&fixture, &relay, &prompt);
}

#[test]
fn questions_of_the_server_end_with_the_connection() {
    let fixture = Fixture::new(Options {
        password: None,
        questions: vec![nexus_testserver::Questions {
            prompts: vec![("Code: ".into(), true)],
            ..Default::default()
        }],
        ..Options::default()
    });
    let relay = Relay::to(fixture.port);
    let profile = fixture.profile(json!({ "port": relay.port }));
    fixture.open(1, &profile);
    fixture.trust_host_key();
    let prompt = fixture.recorder.event("prompt.secret");
    assert_eq!(prompt["kind"], "keyboard_interactive");
    cut_during(&fixture, &relay, &prompt);
}

#[test]
fn a_passphrase_question_ends_with_the_connection() {
    let fixture = Fixture::new(Options {
        password: None,
        authorized_keys: authorized(),
        ..Options::default()
    });
    let relay = Relay::to(fixture.port);
    let key_path = fixture.directory.join("locked");
    let encrypted = user_key().encrypt(&mut russh::keys::key::safe_rng(), "sesam").unwrap();
    std::fs::write(&key_path, encrypted.to_openssh(LineEnding::LF).unwrap().as_bytes()).unwrap();
    let profile = fixture.profile(json!({ "port": relay.port, "key_path": key_path }));
    fixture.open(1, &profile);
    fixture.trust_host_key();
    let prompt = fixture.recorder.event("prompt.secret");
    assert_eq!(prompt["kind"], "passphrase");
    cut_during(&fixture, &relay, &prompt);
}

/// Der Sprung-Server fällt aus, während das Ziel fragt: Dessen Verbindung läuft durch ihn.
#[test]
fn a_question_of_the_target_ends_with_the_jump_host() {
    for host_key in [true, false] {
        let fixture = Fixture::new(Options {
            forwarding: true,
            ..with_password()
        });
        let relay = Relay::to(fixture.port);
        let target = fixture.another_server(2, with_password());
        let bastion = fixture.profile(json!({ "name": "bastion", "port": relay.port }));
        fixture.secrets.set(&password_key(&bastion), "demo", "geheim").unwrap();
        let profile = fixture.profile(json!({ "name": "target", "port": target.address.port(), "jump": bastion }));
        fixture.open(1, &profile);
        fixture.trust_host_key();
        let mut prompt = fixture.recorder.event("prompt.host_key");
        assert_eq!(prompt["port"], target.address.port());
        if !host_key {
            fixture.answer(&prompt, json!({ "accept": true }));
            prompt = fixture.recorder.event("prompt.secret");
        }

        cut_during(&fixture, &relay, &prompt);
    }
}

#[test]
fn a_password_question_of_ftp_ends_with_the_connection() {
    let fixture = Fixture::new(Options::default());
    let runtime = tokio::runtime::Runtime::new().unwrap();
    let address = runtime
        .block_on(start_ftp(FtpOptions {
            root: fixture.directory.clone(),
            ..FtpOptions::default()
        }))
        .unwrap();
    let relay = Relay::to(address.port());
    let profile = fixture.profile(json!({ "port": relay.port, "protocol": "ftp", "ftp_tls": "none" }));
    fixture.open(1, &profile);
    let prompt = fixture.recorder.event("prompt.secret");
    cut_during(&fixture, &relay, &prompt);
}

/// Was der Server schickt, während gefragt wird, geht nicht verloren – auch nicht, wenn es viel ist.
#[test]
fn an_answer_that_takes_its_time_still_connects() {
    let fixture = Fixture::new(with_password());
    let relay = Relay::to(fixture.port);
    let profile = fixture.profile(json!({ "port": relay.port }));
    fixture.open(1, &profile);
    let prompt = fixture.recorder.event("prompt.host_key");
    std::thread::sleep(Duration::from_millis(900));
    fixture.answer(&prompt, json!({ "accept": true }));
    let prompt = fixture.recorder.event("prompt.secret");
    std::thread::sleep(Duration::from_millis(900));
    fixture.answer(&prompt, json!({ "values": ["geheim"] }));
    fixture.recorder.state("connected");
    assert!(!fixture.recorder.saw("prompt.withdrawn"));
}
