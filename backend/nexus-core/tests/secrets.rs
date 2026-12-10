//! Passwörter im Schlüsselbund von Linux (Secret Service): Der Kern über seine C-ABI – so, wie die App ihn lädt –
//! gegen einen D-Bus, den der Test bestimmt. Jeder Kern läuft dafür in einem eigenen Prozess (`child`): Der Ort des
//! D-Bus steht in der Umgebung, und ein Neustart ist nur dann einer, wenn es wirklich ein neuer Prozess ist.
//!
//! Den Schlüsselbund des angemeldeten Benutzers fasst kein Test an. Mit einem echten Dienst läuft, was
//! `NEXUS_REAL_SECRET_SERVICE` verlangt – gedacht für einen Wegwerf-Container mit eigenem D-Bus und `gnome-keyring`,
//! dessen Standard-Schlüsselbund offen ist. Was der Test am Dienst tun muss (sperren, die Frage beantworten,
//! anhalten, neu starten), nennt die Umgebung als Befehl (`NEXUS_SECRETS_…`). Diese Tests sind `#[ignore]` und
//! scheitern, wenn etwas davon fehlt: Sie bestehen nie, ohne geprüft zu haben. Dieselben Regeln prüfen an einem
//! nachgespielten Dienst `src/secrets/linux_tests.rs` – überall.

#![cfg(target_os = "linux")]

mod common;

use std::ffi::c_void;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::Arc;
use std::time::{Duration, Instant};

use common::{Fixture, Recorder, with_password};
use nexus_core::core::EventSink;
use nexus_core::ffi;
use serde_json::{Value, json};

/// So lange darf ein Dienst den Kern höchstens aufhalten: 2 s, samt etwas Luft – im Container, wo sonst nichts läuft. In der
/// CI nur „nicht die Minute, die der Benutzer zum Entsperren hat, und nicht für immer“: Dort ist die Maschine ausgelastet.
/// Dass ein Aufrufer nicht auf den Thread wartet, sondern seine Frist ab, prüft `a_thread_that_does_not_answer_holds_nobody_up`
/// in `src/secrets/linux_tests.rs`, ohne eine Dauer zu messen; dass sie 2 s ist, `the_deadlines_are_those_that_are_promised`.
fn limit() -> Duration {
    let real = std::env::var_os("NEXUS_REAL_SECRET_SERVICE").is_some();
    Duration::from_millis(if real { 2900 } else { 30_000 })
}

/// So lange darf ein Kind brauchen. Das längste legt dreihundert Profile an und verbindet mit jedem.
const CHILD: Duration = Duration::from_secs(300);

/// Das Passwort der Tests. Es darf in keinem Ereignis und in keiner Datei stehen.
const PASSWORD: &str = "geheim";

extern "C" fn callback(user_data: *mut c_void, kind: u32, session: u64, data: *const u8, len: usize) {
    // SAFETY: `user_data` ist der Recorder aus [`App::start`], der den Kern überlebt; `data` zeigt auf `len` Bytes.
    let (recorder, bytes) = unsafe { (&*user_data.cast::<Recorder>(), std::slice::from_raw_parts(data, len)) };
    if kind == ffi::CALLBACK_EVENT {
        EventSink::event(recorder, std::str::from_utf8(bytes).unwrap());
    } else {
        EventSink::output(recorder, session, bytes);
    }
}

/// Der Kern, wie ihn die App über die C-ABI lädt.
struct App {
    core: *mut ffi::NexusCore,
    recorder: Arc<Recorder>,
    /// Wie lange `nexus_core_create` gebraucht hat.
    took: Duration,
}

impl App {
    fn start(directory: &Path) -> Self {
        std::fs::create_dir_all(directory.join("ssh")).unwrap();
        let config = json!({ "data_dir": directory.join("data"), "ssh_dir": directory.join("ssh") }).to_string();
        let recorder = Arc::new(Recorder::default());
        let begun = Instant::now();
        // SAFETY: gültiger Puffer; der Recorder lebt, bis der Kern in `drop` zerstört ist.
        let core = unsafe {
            ffi::nexus_core_create(
                config.as_ptr(),
                config.len(),
                callback,
                Arc::as_ptr(&recorder).cast_mut().cast(),
            )
        };
        assert!(!core.is_null());
        Self {
            core,
            recorder,
            took: begun.elapsed(),
        }
    }

    fn ask(&self, request: &Value) -> Value {
        let (request, mut len) = (request.to_string(), 0);
        // SAFETY: lebender Kern, gültiger Puffer; die Antwort wird genau einmal zurückgegeben.
        let response = unsafe {
            let data = ffi::nexus_core_request(self.core, request.as_ptr(), request.len(), &mut len);
            let response = std::slice::from_raw_parts(data, len).to_vec();
            ffi::nexus_core_free(data, len);
            response
        };
        serde_json::from_slice(&response).unwrap()
    }

    fn ok(&self, request: Value) -> Value {
        let response = self.ask(&request);
        assert_eq!(response["ok"], true, "{request} -> {response}");
        response
    }

    /// Vergisst, was zum Profil gespeichert ist; es ging nicht, und das sagt die Antwort – nur sie.
    fn forget_refused(&self) {
        let id = self.profile()["id"].clone();
        let response = self.ask(&json!({ "op": "secrets.forget", "id": id }));
        assert_eq!(response["error"], "secret_not_removed", "{response}");
        assert!(!self.warned("secret_not_removed"), "sonst stünde es zweimal da");
    }

    fn answer(&self, prompt: &Value, answer: Value) {
        let mut request = json!({ "op": "prompt.answer", "prompt": prompt["prompt"] });
        for (key, value) in answer.as_object().unwrap() {
            request[key] = value.clone();
        }

        self.ok(request);
    }

    /// Das Profil dieses Datenordners, beim ersten Mal angelegt.
    fn profile(&self) -> Value {
        let listed = self.ok(json!({ "op": "profiles.list" }));
        if let Some(profile) = listed["profiles"].get(0) {
            return profile.clone();
        }

        let port: u16 = std::env::var("NEXUS_SECRETS_PORT").unwrap().parse().unwrap();
        self.ok(json!({ "op": "profiles.save", "profile": {
            "name": "test", "host": "127.0.0.1", "port": port, "user": "demo", "use_agent": false,
        } }))["profile"]
            .clone()
    }

    /// Was die Liste dazu sagt – sofort: Sie fragt den Schlüsselbund nicht.
    fn has_saved(&self, expected: bool) {
        assert_eq!(self.profile()["saved_secret"], expected);
    }

    /// Wie lange die Anfrage nach der Liste dauert – so lange hält die App ihr Schloss vor dem Kern.
    fn list(&self) -> Duration {
        let begun = Instant::now();
        self.ok(json!({ "op": "profiles.list" }));
        begun.elapsed()
    }

    fn warnings(&self, code: &str) -> usize {
        self.recorder
            .all("core.warning")
            .iter()
            .filter(|event| event["code"] == code)
            .count()
    }

    /// Verbindet und meldet, ob dabei nach dem Passwort gefragt wurde. Gefragt, wird es mit `save` beantwortet.
    fn connect(&self, session: u64, save: bool) -> bool {
        self.connect_to(&self.profile()["id"], session, save)
    }

    fn connect_to(&self, id: &Value, session: u64, save: bool) -> bool {
        self.start_session(id, session);
        let asked = self.until_connected(session, save);
        self.ok(json!({ "op": "session.close", "session": session }));
        asked
    }

    fn start_session(&self, id: &Value, session: u64) {
        self.ok(json!({ "op": "session.open", "session": session, "profile_id": id, "cols": 80, "rows": 24 }));
    }

    fn until_connected(&self, session: u64, save: bool) -> bool {
        let mut answered = Vec::new();
        loop {
            let event = self.recorder.find("Rückfrage oder verbunden", |event| {
                event["session"] == session
                    && match event["event"].as_str() {
                        Some("prompt.host_key" | "prompt.secret") => !answered.contains(&event["prompt"]),
                        Some("session.state") => event["state"] == "connected" || event["state"] == "closed",
                        _ => false,
                    }
            });
            match event["event"].as_str() {
                Some("prompt.host_key") => self.answer(&event, json!({ "accept": true })),
                Some("prompt.secret") => self.answer(&event, json!({ "values": [PASSWORD], "save": save })),
                _ => {
                    assert_eq!(event["state"], "connected", "{event}");
                    let asked = self
                        .recorder
                        .all("prompt.secret")
                        .iter()
                        .any(|prompt| prompt["session"] == session);
                    return asked;
                }
            }

            answered.push(event["prompt"].clone());
        }
    }

    fn write(&self, session: u64, data: &[u8]) -> bool {
        // SAFETY: lebender Kern, gültiger Puffer.
        unsafe { ffi::nexus_core_write(self.core, session, data.as_ptr(), data.len()) == 1 }
    }

    /// Wartet, bis der Kern zuletzt genau das gemeldet hat – und sieht nach, dass auch die Profilliste es so nennt.
    fn persistent(&self, expected: bool) {
        let deadline = Instant::now() + common::patience();
        loop {
            let told = self.recorder.all("secrets.persistent");
            if told.last().is_some_and(|event| event["persistent"] == expected) {
                break;
            }

            assert!(
                Instant::now() < deadline,
                "secrets.persistent wurde nicht {expected}: {told:?}"
            );
            std::thread::sleep(Duration::from_millis(20));
        }

        let listed = self.ok(json!({ "op": "profiles.list" }));
        assert_eq!(listed["secrets_persistent"], expected, "{listed}");
    }

    fn warned(&self, code: &str) -> bool {
        self.recorder
            .all("core.warning")
            .iter()
            .any(|event| event["code"] == code)
    }
}

impl Drop for App {
    fn drop(&mut self) {
        // SAFETY: Zeiger aus nexus_core_create, danach nicht mehr benutzt.
        unsafe { ffi::nexus_core_destroy(self.core) };
        if !std::thread::panicking() {
            for event in self.recorder.everything() {
                assert!(!event.to_string().contains(PASSWORD), "ein Geheimnis in {event}");
            }
        }
    }
}

/// Ein Testserver, ein Datenordner und der D-Bus, gegen die Kerne in eigenen Prozessen laufen.
struct Stage {
    fixture: Fixture,
    directory: PathBuf,
    bus: Option<String>,
}

impl Stage {
    /// `bus`: die Adresse des D-Bus – `None` nimmt den der Umgebung (nur in den Tests mit echtem Dienst).
    fn new(bus: impl FnOnce(&Path) -> Option<String>) -> Self {
        let fixture = Fixture::new(with_password());
        let directory = fixture.directory.join("app");
        std::fs::create_dir_all(&directory).unwrap();
        let bus = bus(&directory);
        Self {
            fixture,
            directory,
            bus,
        }
    }

    /// Ein Kern in seinem eigenen Prozess, der tut, was seine Rolle verlangt ([`child`]).
    fn run(&self, role: &str) {
        let log = self.fixture.directory.join("child.log");
        let said = std::fs::File::create(&log).unwrap();
        let mut command = Command::new(std::env::current_exe().unwrap());
        command
            .args(["--exact", "child", "--ignored", "--nocapture"])
            .env("NEXUS_SECRETS_ROLE", role)
            .env("NEXUS_SECRETS_DIR", &self.directory)
            .env("NEXUS_SECRETS_PORT", self.fixture.port.to_string())
            .stdout(Stdio::from(said.try_clone().unwrap()))
            .stderr(Stdio::from(said));
        if let Some(bus) = &self.bus {
            command
                .env("DBUS_SESSION_BUS_ADDRESS", bus)
                .env("XDG_RUNTIME_DIR", &self.directory);
        }

        let (mut child, begun) = (command.spawn().unwrap(), Instant::now());
        let status = loop {
            match child.try_wait().unwrap() {
                Some(status) => break Some(status),
                None if begun.elapsed() > CHILD => break child.kill().ok().and_then(|()| child.wait().ok()),
                None => std::thread::sleep(Duration::from_millis(10)),
            }
        };
        let said = String::from_utf8_lossy(&std::fs::read(log).unwrap()).into_owned();
        assert!(
            status.is_some_and(|status| status.success()) && said.contains("1 passed"),
            "{role}: {status:?}\n{said}"
        );
        for line in said.lines().filter(|line| line.starts_with("measured:")) {
            println!("{role}: {line}");
        }
    }

    /// Nichts, was der Kern geschrieben hat, enthält das Passwort.
    fn assert_nothing_written(&self) {
        let mut open = vec![self.directory.clone()];
        while let Some(directory) = open.pop() {
            for entry in std::fs::read_dir(directory).unwrap() {
                let path = entry.unwrap().path();
                if path.is_dir() {
                    open.push(path);
                } else if path.is_file() {
                    let bytes = std::fs::read(&path).unwrap();
                    assert!(
                        !bytes
                            .windows(PASSWORD.len())
                            .any(|window| window == PASSWORD.as_bytes()),
                        "{}",
                        path.display()
                    );
                }
            }
        }
    }
}

/// Was ein Kern in seinem eigenen Prozess tut. Für sich allein ist das kein Test.
#[test]
#[ignore = "läuft nur als Kind der anderen Tests"]
fn child() {
    let role = std::env::var("NEXUS_SECRETS_ROLE").expect("läuft nur als Kind der anderen Tests");
    let app = App::start(Path::new(&std::env::var("NEXUS_SECRETS_DIR").unwrap()));
    println!("measured: start {:?}", app.took);
    assert!(app.took < limit(), "der Start wartete {:?}", app.took);
    match role.as_str() {
        "save" => {
            app.persistent(true);
            assert!(app.connect(1, true), "ohne gespeichertes Passwort wird gefragt");
            assert!(!app.warned("secret_not_saved"));
            app.has_saved(true);
        }
        "load" => {
            app.persistent(true);
            app.has_saved(true);
            assert!(!app.connect(1, false), "das gespeicherte Passwort gilt");
        }
        "forget" => {
            let id = app.profile()["id"].clone();
            app.ok(json!({ "op": "secrets.forget", "id": id }));
            app.has_saved(false);
            assert!(!app.warned("secret_not_removed"));
        }
        "gone" => {
            app.persistent(true);
            app.has_saved(false);
            assert!(app.connect(1, false), "vergessen heißt: Es wird wieder gefragt");
        }
        // Kein Dienst: bis zum Programmende im Speicher, und die App weiß es.
        "session_only" => {
            app.persistent(false);
            assert!(app.connect(1, true), "von früher ist nichts da");
            assert!(!app.connect(2, false), "in diesem Lauf gilt die Eingabe weiter");
        }
        // Ein Lauf, der nicht ordentlich endet: Sein vorläufiges Profil („Schnellverbinden“) bleibt liegen.
        "leave_a_transient_profile" => {
            app.ok(json!({ "op": "profiles.save", "profile": {
                "name": "quick", "host": "127.0.0.1", "port": 22, "user": "demo", "transient": true,
            } }));
        }
        // Der nächste räumt es weg. Was der Schlüsselbund dazu hat, kann er nicht löschen – und sagt es.
        "clear_the_transient_profile" => {
            assert_eq!(app.warnings("secret_not_removed"), 1);
        }
        // Gesperrt, und niemand antwortet auf die Frage: Der Start wartet nicht darauf und fragt nicht – wer die App
        // nur öffnet, sieht keine Frage. Erst eine Sitzung löst das Entsperren aus, fragt währenddessen nicht selbst
        // und lässt sich sauber schließen.
        "locked" => {
            app.persistent(false);
            run("NEXUS_SECRETS_QUIET");
            let id = app.profile()["id"].clone();
            app.start_session(&id, 1);
            app.recorder.find("entsperren startet", |event| {
                event["event"] == "secrets.unlock" && event["state"] == "unlocking"
            });
            assert!(
                !app.recorder.saw("prompt.secret"),
                "während des Entsperrens wird nicht gefragt"
            );
            app.ok(json!({ "op": "session.close", "session": 1 }));
            app.recorder.find("geschlossen", |event| {
                event["event"] == "session.state" && event["session"] == 1 && event["state"] == "closed"
            });
            assert!(!app.recorder.saw("prompt.secret"));
        }
        "unlocked_by_the_prompt" => {
            app.persistent(false);
            app.has_saved(true);
            run("NEXUS_SECRETS_QUIET");
            // Das Gespeicherte wird gebraucht: Die Sitzung wartet auf das Entsperren und fragt nicht zusätzlich.
            let id = app.profile()["id"].clone();
            app.start_session(&id, 1);
            app.recorder.find("entsperren startet", |event| {
                event["event"] == "secrets.unlock" && event["state"] == "unlocking"
            });
            assert!(
                !app.recorder.saw("prompt.secret"),
                "während des Entsperrens wird nicht gefragt"
            );
            run("NEXUS_SECRETS_ACCEPT");
            app.recorder.find("entsperren beendet", |event| {
                event["event"] == "secrets.unlock" && event["state"] == "unlocked"
            });
            app.persistent(true);
            assert!(
                !app.until_connected(1, false),
                "entsperrt: Das Gespeicherte gilt ohne Passwortfrage"
            );
            app.ok(json!({ "op": "session.close", "session": 1 }));
            assert!(!app.connect(2, false));
        }
        "declined_at_the_prompt" => {
            app.persistent(false);
            let id = app.profile()["id"].clone();
            app.start_session(&id, 1);
            app.recorder.find("entsperren startet", |event| {
                event["event"] == "secrets.unlock" && event["state"] == "unlocking"
            });
            assert!(
                !app.recorder.saw("prompt.secret"),
                "während des Entsperrens wird nicht gefragt"
            );
            run("NEXUS_SECRETS_DECLINE");
            app.recorder.find("entsperren abgelehnt", |event| {
                event["event"] == "secrets.unlock" && event["state"] == "declined"
            });
            assert!(app.until_connected(1, true), "abgelehnt: Es wird gefragt");
            app.ok(json!({ "op": "session.close", "session": 1 }));
            app.persistent(false);
            assert!(
                !app.connect(2, false),
                "abgelehnt heißt: bis zum Programmende, wie ohne Dienst"
            );
        }
        "deleted_while_asked" => {
            app.persistent(false);
            app.forget_refused();
            run("NEXUS_SECRETS_DECLINE");
            std::thread::sleep(Duration::from_secs(1));
            app.forget_refused();
        }
        // Der nächste Lauf holt nach, was im vorigen nicht ging.
        "removed_at_the_next_start" => {
            app.persistent(false);
            run("NEXUS_SECRETS_QUIET");
            // Erst eine Frage, deren Antwort sich speichern ließe, lässt ihn fragen; sie wartet auf das Entsperren.
            let id = app.profile()["id"].clone();
            app.start_session(&id, 2);
            app.recorder.find("entsperren startet", |event| {
                event["event"] == "secrets.unlock" && event["state"] == "unlocking"
            });
            assert!(
                !app.recorder.saw("prompt.secret"),
                "während des Entsperrens wird nicht gefragt"
            );
            run("NEXUS_SECRETS_ACCEPT");
            app.recorder.find("entsperren beendet", |event| {
                event["event"] == "secrets.unlock" && event["state"] == "unlocked"
            });
            assert!(app.until_connected(2, false));
            app.ok(json!({ "op": "session.close", "session": 2 }));
            app.persistent(true);
            let file = Path::new(&std::env::var("NEXUS_SECRETS_DIR").unwrap()).join("data/keyring.json");
            let deadline = Instant::now() + common::patience();
            while std::fs::read_to_string(&file).unwrap().contains("\"delete\"") {
                assert!(Instant::now() < deadline, "noch nicht gelöscht");
                std::thread::sleep(Duration::from_millis(20));
            }

            app.has_saved(false);
            assert!(app.connect(1, false));
            assert!(!app.warned("secret_not_removed"));
        }
        "forgotten_while_locked" => {
            app.persistent(false);
            app.forget_refused();
            run("NEXUS_SECRETS_ACCEPT");
            app.persistent(true);
            app.has_saved(false);
            assert!(app.connect(1, false));
        }
        // Der Dienst hängt, während der Kern läuft: Eine Sitzung wartet nie länger als die Frist, nichts landet
        // anderswo, und danach geht es weiter wie vorher.
        "hangs_later" => {
            app.persistent(true);
            assert!(!app.connect(1, false));
            run("NEXUS_SECRETS_STOP");
            let took = app.list();
            println!("measured: profiles.list while the service hangs {took:?}");
            assert!(
                took < Duration::from_millis(100),
                "die Liste wartet auf nichts: {took:?}"
            );

            let begun = Instant::now();
            assert!(app.connect(2, true), "der Dienst schweigt, also wird gefragt");
            println!(
                "measured: the first session while the service hangs {:?}",
                begun.elapsed()
            );
            assert!(
                begun.elapsed() < limit() + Duration::from_secs(1),
                "{:?}",
                begun.elapsed()
            );
            app.persistent(false);
            app.recorder
                .find("secret_not_saved", |event| event["code"] == "secret_not_saved");
            let begun = Instant::now();
            assert!(app.connect(3, false), "nichts ist still im Speicher gelandet");
            println!(
                "measured: the next session while the service hangs {:?}",
                begun.elapsed()
            );
            assert!(
                begun.elapsed() < Duration::from_secs(1),
                "ein schweigender Dienst wird nicht jedes Mal gefragt"
            );

            run("NEXUS_SECRETS_CONT");
            std::thread::sleep(Duration::from_secs(31));
            assert!(
                !app.connect(4, false),
                "der Dienst antwortet wieder, das Gespeicherte gilt"
            );
            app.persistent(true);
        }
        // Eine Sitzung, die als Erste merkt, dass der Dienst hängt.
        "hangs_at_a_session" => {
            app.persistent(true);
            let id = app.profile()["id"].clone();
            run("NEXUS_SECRETS_STOP");
            let begun = Instant::now();
            let asked = app.connect_to(&id, 1, true);
            println!("measured: a session while the service hangs {:?}", begun.elapsed());
            run("NEXUS_SECRETS_CONT");
            assert!(asked);
            assert!(
                begun.elapsed() < limit() + Duration::from_secs(1),
                "{:?}",
                begun.elapsed()
            );
        }
        // Niemand antwortet auf die Frage: Erst nach Ablauf der 60-s-Frist fragt die Sitzung selbst, und danach gilt
        // alles wie ohne Dienst bis zum Programmende.
        "unanswered" => {
            app.persistent(false);
            let id = app.profile()["id"].clone();
            app.start_session(&id, 1);
            app.recorder.find("entsperren startet", |event| {
                event["event"] == "secrets.unlock" && event["state"] == "unlocking"
            });
            assert!(
                !app.recorder.saw("prompt.secret"),
                "während der 60-s-Frist wird nicht gefragt"
            );
            app.recorder
                .find_within(Duration::from_secs(75), "entsperren abgelaufen", |event| {
                    event["event"] == "secrets.unlock" && event["state"] == "declined"
                });
            assert!(app.until_connected(1, true), "nach der Frist wird gefragt");
            app.ok(json!({ "op": "session.close", "session": 1 }));
            app.persistent(false);
            assert!(!app.connect(2, false), "wie ohne Dienst: bis zum Programmende");
        }
        // Drei Sitzungen warten zugleich auf einen Dienst, der schweigt. Der Kern hat zwei Threads: Eine Sitzung, die
        // nichts vom Schlüsselbund will, merkt davon trotzdem nichts.
        "hangs_for_some" => {
            app.persistent(true);
            let id = app.profile()["id"].clone();
            app.start_session(&id, 9);
            app.until_connected(9, false);
            app.recorder.output(9, "$ ");
            run("NEXUS_SECRETS_STOP");
            for session in 1..=3 {
                app.start_session(&id, session);
            }

            std::thread::sleep(Duration::from_millis(600));
            let begun = Instant::now();
            assert!(app.write(9, b"echo still here\r"));
            app.recorder.output(9, "\r\nstill here");
            println!("measured: an echo while three sessions wait {:?}", begun.elapsed());
            assert!(begun.elapsed() < Duration::from_millis(600), "{:?}", begun.elapsed());
            for session in 1..=3 {
                assert!(app.until_connected(session, false));
            }

            println!("measured: all three connected after {:?}", begun.elapsed());
            run("NEXUS_SECRETS_CONT");
        }
        // Gesperrt, während der Kern läuft (KWallet tut das von selbst): Die Sitzung wartet auf das Entsperren;
        // wird abgelehnt, wird gefragt, und Speichern scheitert mit `secret_not_saved` (nichts weicht still aus).
        "locked_later" => {
            app.persistent(true);
            let id = app.profile()["id"].clone();
            run("NEXUS_SECRETS_LOCK");
            app.start_session(&id, 1);
            app.recorder.find("entsperren startet", |event| {
                event["event"] == "secrets.unlock" && event["state"] == "unlocking"
            });
            app.persistent(false);
            assert!(
                !app.recorder.saw("prompt.secret"),
                "während des Entsperrens wird nicht gefragt"
            );
            run("NEXUS_SECRETS_ACCEPT");
            app.recorder.find("entsperren beendet", |event| {
                event["event"] == "secrets.unlock" && event["state"] == "unlocked"
            });
            app.persistent(true);
            assert!(
                !app.until_connected(1, false),
                "entsperrt: Das Gespeicherte gilt wieder ohne Rückfrage"
            );
            app.ok(json!({ "op": "session.close", "session": 1 }));

            run("NEXUS_SECRETS_LOCK");
            app.start_session(&id, 2);
            let deadline = Instant::now() + common::patience();
            while app
                .recorder
                .all("secrets.unlock")
                .iter()
                .filter(|event| event["state"] == "unlocking")
                .count()
                < 2
            {
                assert!(Instant::now() < deadline, "zweites Entsperren startete nicht");
                std::thread::sleep(Duration::from_millis(20));
            }
            assert!(!app.recorder.saw("prompt.secret"));
            run("NEXUS_SECRETS_DECLINE");
            app.recorder.find("entsperren abgelehnt", |event| {
                event["event"] == "secrets.unlock" && event["state"] == "declined"
            });
            assert!(app.until_connected(2, true), "abgelehnt: Es wird gefragt");
            app.ok(json!({ "op": "session.close", "session": 2 }));
            app.recorder
                .find("wer speichern wollte, erfährt, dass es nicht ging", |event| {
                    event["code"] == "secret_not_saved"
                });
            assert!(app.connect(3, false), "nichts ist still im Speicher gelandet");
        }
        // Der Dienst beginnt neu und kennt die verschlüsselte Sitzung von vorher nicht mehr.
        "restarted" => {
            app.persistent(true);
            run("NEXUS_SECRETS_RESTART");
            assert!(
                !app.connect(1, false),
                "die Verbindung zum Dienst entsteht von selbst neu"
            );
        }
        // Gemessen, nicht geschätzt: dreihundert Profile mit gespeichertem Passwort.
        "save_many" => {
            app.persistent(true);
            let port: u16 = std::env::var("NEXUS_SECRETS_PORT").unwrap().parse().unwrap();
            for number in 0..300 {
                let saved = app.ok(json!({ "op": "profiles.save", "profile": {
                    "name": format!("p{number}"), "host": "127.0.0.1", "port": port, "user": "demo", "use_agent": false,
                } }));
                assert!(app.connect_to(&saved["profile"]["id"], number + 1, true));
            }
        }
        "many" => {
            // Vor allem anderen: `persistent` fragt schon nach der Liste, danach wäre es nicht mehr die erste.
            let first = app.list();
            println!("measured: the first list {first:?}");
            assert!(first < Duration::from_millis(300), "first {first:?}");
            app.persistent(true);
            let profiles = app.ok(json!({ "op": "profiles.list" }))["profiles"].clone();
            let mine = profiles[150]["id"].clone();
            assert_eq!(profiles.as_array().unwrap().len(), 300);
            let saved = profiles.as_array().unwrap();
            assert!(saved.iter().all(|profile| profile["saved_secret"] == true));
            let connecting = Instant::now();
            assert!(!app.connect_to(&mine, 1, false), "das gespeicherte Passwort gilt");
            println!("measured: a session {:?}", connecting.elapsed());
            let mut took: Vec<Duration> = (0..200).map(|_| app.list()).collect();
            took.push(first);
            took.sort();
            // Nicht die längste an 150 ms: Wo der Wirt der VM Rechenzeit wegnimmt, dauert etwa eine von dreitausend
            // länger, ohne dass jemand wartet. Was alle aufhält oder jede zwanzigste, sehen Mitte und 99 %. Eine
            // einzelne darf sich dahinter nicht verstecken: Wer auf eine fremde Anfrage an den Dienst wartet, wartet 2 s.
            let (median, most) = (took[took.len() / 2], took[took.len() * 99 / 100]);
            let longest = took[took.len() - 1];
            println!("measured: profiles.list, median {median:?}, 99 % {most:?}, longest {longest:?}");
            assert!(median < Duration::from_millis(60), "median {median:?}");
            assert!(most < Duration::from_millis(150), "99 % {most:?}");
            assert!(longest < Duration::from_secs(1), "longest {longest:?}");
            app.persistent(true);
        }
        "delete_many" => {
            for profile in app.ok(json!({ "op": "profiles.list" }))["profiles"].as_array().unwrap() {
                app.ok(json!({ "op": "profiles.delete", "id": profile["id"] }));
            }
            assert!(!app.warned("secret_not_removed"));
        }
        other => panic!("unbekannte Rolle {other}"),
    }
}

/// Führt einen Befehl aus, den die Umgebung nennt – damit der Test nicht wissen muss, welcher Dienst läuft.
fn run(variable: &str) {
    let command = std::env::var(variable).unwrap_or_else(|_| panic!("{variable} fehlt"));
    let status = Command::new("sh").args(["-c", &command]).status().unwrap();
    assert!(status.success(), "{variable}: {status}");
}

/// Verlangt einen echten Dienst und alles, womit dieser Test ihn bedient. Fehlt etwas, scheitert der Test.
fn real(needs: &[&str]) {
    for name in ["NEXUS_REAL_SECRET_SERVICE"].iter().chain(needs) {
        assert!(std::env::var_os(name).is_some(), "{name} fehlt");
    }
}

/// Die Tests mit echtem Dienst teilen ihn sich – einer nach dem anderen.
fn alone() -> std::sync::MutexGuard<'static, ()> {
    static ONE: std::sync::Mutex<()> = std::sync::Mutex::new(());
    ONE.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
}

#[test]
fn without_a_secret_service_nothing_is_written_and_the_app_is_told() {
    let stage = Stage::new(|directory| Some(format!("unix:path={}", directory.join("no-bus").display())));
    stage.run("session_only");
    stage.assert_nothing_written();
    // Ein neuer Prozess weiß nichts mehr davon.
    stage.run("session_only");
}

#[test]
fn a_bus_that_never_answers_does_not_hold_up_the_start() {
    // Wer hier lauscht, nimmt die Verbindung an und schweigt.
    let stage = Stage::new(|directory| Some(format!("unix:path={}", directory.join("silent").display())));
    let listener = std::os::unix::net::UnixListener::bind(stage.directory.join("silent")).unwrap();
    std::thread::spawn(move || {
        let mut held = Vec::new();
        for stream in listener.incoming() {
            held.push(stream);
        }
    });
    stage.run("session_only");
    stage.assert_nothing_written();

    stage.run("leave_a_transient_profile");
    // Wie von einem früheren Lauf, der zu diesem Profil ein Passwort gespeichert hat.
    let profiles = std::fs::read_to_string(stage.directory.join("data/profiles.json")).unwrap();
    let transient = find_transient(&serde_json::from_str(&profiles).unwrap()).expect("das vorläufige Profil");
    let file = stage.directory.join("data/keyring.json");
    let record = json!({ "key": format!("password:{transient}"), "id": "0".repeat(32), "state": "valid" });
    std::fs::write(&file, json!({ "version": 1, "secrets": [record] }).to_string()).unwrap();
    stage.run("clear_the_transient_profile");
    let left = std::fs::read_to_string(file).unwrap();
    assert!(left.contains(&transient) && left.contains("\"delete\""), "{left}");
    assert!(!left.contains("127.0.0.1") && !left.contains("demo"), "{left}");
}

/// Die Kennung des vorläufigen Profils, wo immer sie in der Datei steht.
fn find_transient(value: &Value) -> Option<String> {
    if value["transient"] == true {
        return value["id"].as_str().map(str::to_owned);
    }

    match value {
        Value::Array(values) => values.iter().find_map(find_transient),
        Value::Object(values) => values.values().find_map(find_transient),
        _ => None,
    }
}

#[test]
#[ignore = "braucht einen echten Secret Service (NEXUS_REAL_SECRET_SERVICE)"]
fn a_password_saved_in_the_secret_service_comes_back_after_a_restart() {
    real(&[]);

    let _alone = alone();
    let stage = Stage::new(|_| None);
    stage.run("save");
    stage.run("load");
    stage.assert_nothing_written();
    // Ein zweiter Datenordner am selben Schlüsselbund, mit demselben Profil: Er leiht sich nichts und nimmt nichts weg.
    let other = Stage::new(|_| None);
    std::fs::create_dir_all(other.directory.join("data")).unwrap();
    let profiles = |stage: &Stage| stage.directory.join("data/profiles.json");
    std::fs::copy(profiles(&stage), profiles(&other)).unwrap();
    other.run("gone");
    // Auch nicht, wenn er unter demselben Schlüssel selbst etwas zu löschen hat: Es ist nicht diese Kennung.
    let file = stage.directory.join("data/keyring.json");
    let mut records: Value = serde_json::from_slice(&std::fs::read(file).unwrap()).unwrap();
    for record in records["secrets"].as_array_mut().unwrap() {
        record["id"] = json!("0".repeat(32));
    }
    std::fs::write(other.directory.join("data/keyring.json"), records.to_string()).unwrap();
    other.run("forget");
    stage.run("load");
    stage.run("forget");
    stage.run("gone");
}

#[test]
#[ignore = "braucht einen echten Secret Service (NEXUS_REAL_SECRET_SERVICE)"]
fn a_locked_keyring_is_unlocked_in_the_background() {
    real(&[
        "NEXUS_SECRETS_LOCK",
        "NEXUS_SECRETS_ACCEPT",
        "NEXUS_SECRETS_DECLINE",
        "NEXUS_SECRETS_CLEAR",
        "NEXUS_SECRETS_QUIET",
    ]);

    let _alone = alone();
    let stage = Stage::new(|_| None);
    stage.run("save");
    run("NEXUS_SECRETS_LOCK");
    stage.run("declined_at_the_prompt");
    stage.run("locked");
    // Der Prozess ist weg, seine Frage geht mit ihm; bleibt sie stehen, wird sie hier abgelehnt.
    run("NEXUS_SECRETS_CLEAR");
    stage.run("unanswered");
    run("NEXUS_SECRETS_CLEAR");
    stage.run("unlocked_by_the_prompt");
    stage.run("locked_later");
    run("NEXUS_SECRETS_LOCK");
    stage.run("forgotten_while_locked");
    stage.run("gone");
    stage.run("save");
    run("NEXUS_SECRETS_LOCK");
    stage.run("deleted_while_asked");
    let file = stage.directory.join("data/keyring.json");
    let backup = std::fs::read(&file).unwrap();
    stage.run("removed_at_the_next_start");
    stage.run("gone");
    // Kommt die Datei aus einer Sicherung zurück, gilt nicht mehr, was danach gespeichert ist – aber es nimmt auch niemand
    // etwas davon weg: Auch am echten Dienst wird nur gelöscht, was genau die Kennung trägt.
    stage.run("save");
    let now = std::fs::read(&file).unwrap();
    std::fs::write(&file, backup).unwrap();
    stage.run("gone");
    std::fs::write(&file, now).unwrap();
    stage.run("load");
    stage.run("forget");
    stage.run("gone");
    stage.assert_nothing_written();
}

#[test]
#[ignore = "braucht einen echten Secret Service (NEXUS_REAL_SECRET_SERVICE)"]
fn a_service_that_stops_answering_is_reported_and_replaced_by_nothing() {
    real(&["NEXUS_SECRETS_STOP", "NEXUS_SECRETS_CONT"]);

    let _alone = alone();
    let stage = Stage::new(|_| None);
    stage.run("save");
    stage.run("hangs_later");
    stage.run("forget");
    stage.run("hangs_at_a_session");
    stage.run("hangs_for_some");
    stage.assert_nothing_written();
}

#[test]
#[ignore = "braucht einen echten Secret Service (NEXUS_REAL_SECRET_SERVICE)"]
fn a_service_that_restarts_is_found_again() {
    real(&["NEXUS_SECRETS_RESTART"]);

    let _alone = alone();
    let stage = Stage::new(|_| None);
    stage.run("save");
    stage.run("restarted");
    stage.run("forget");
}

#[test]
#[ignore = "braucht einen echten Secret Service (NEXUS_REAL_SECRET_SERVICE)"]
fn three_hundred_profiles_hold_nobody_up() {
    real(&[]);
    let _alone = alone();
    let stage = Stage::new(|_| None);
    stage.run("save_many");
    stage.run("many");
    stage.run("delete_many");
}
