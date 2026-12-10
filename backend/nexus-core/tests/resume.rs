//! Ein neuer Versuch setzt nur fort, wo feststeht, dass die Quelle noch dieselbe ist: Nennt der Server ihre Zeit gar
//! nicht (1970) oder nur auf die Minute bzw. den Tag, entscheidet die Zeit der einzelnen Datei – oder er beginnt von
//! vorn. Sonst entstünde eine Datei aus zwei Fassungen.

mod common;

use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use std::time::{Duration, SystemTime};

use common::{Fixture, with_password};
use nexus_core::secrets::{SecretStore, password_key};
use nexus_testserver::{CommandHook, FtpOptions, MdtmAnswer, MdtmPlay, OpenHook, Options, Running, start_ftp};
use serde_json::{Value, json};
use tokio::runtime::Runtime;

const MIB: usize = 1024 * 1024;

/// So groß sind die Dateien, und so schnell gehen sie über die Leitung, bis der Transfer angehalten wird.
const SIZE: usize = 16 * MIB;
const RATE: usize = 4 * MIB;

struct Place {
    fixture: Fixture,
    remote: PathBuf,
    local: PathBuf,
    home: String,
    commands: Arc<Mutex<Vec<String>>>,
    /// Was der FTP-Server auf `MDTM` tut.
    mdtm: MdtmPlay,
    /// Was beim Öffnen einer Datei am SFTP-Server geschieht.
    opening: Arc<Mutex<Option<OpenHook>>>,
    /// Womit ein Befehl endet, ohne etwas zu sagen.
    breaks: Arc<Mutex<Option<String>>>,
    /// Was der SFTP-Server ablehnt.
    refuses: Arc<Mutex<Vec<(&'static str, bool)>>>,
    /// Welchen Befehl der FTP-Server ablehnt.
    ftp_refuses: Arc<Mutex<Option<&'static str>>>,
    profile: String,
    session: std::cell::Cell<u64>,
    next: std::cell::Cell<u64>,
    _runtime: Runtime,
}

impl Place {
    fn over(fixture: Fixture, extra: Value, commands: Arc<Mutex<Vec<String>>>, runtime: Runtime) -> Self {
        let remote = fixture.directory.join("remote");
        let local = fixture.directory.join("local");
        std::fs::create_dir_all(&local).unwrap();
        let ftp = extra["protocol"] == "ftp";
        let profile = fixture.profile(extra);
        fixture.secrets.set(&password_key(&profile), "demo", "geheim").unwrap();
        fixture.open(1, &profile);
        if !ftp {
            fixture.trust_host_key();
        }
        let connected = fixture.recorder.find("connected", |event| {
            event["event"] == "session.state"
                && event["session"] == 1
                && matches!(event["state"].as_str(), Some("connected" | "closed"))
        });
        Self {
            home: connected["home"].as_str().expect("files").to_owned(),
            fixture,
            remote,
            local,
            commands,
            mdtm: MdtmPlay::default(),
            opening: Arc::default(),
            breaks: Arc::default(),
            refuses: Arc::default(),
            ftp_refuses: Arc::default(),
            profile,
            session: std::cell::Cell::new(1),
            next: std::cell::Cell::new(1),
            _runtime: runtime,
        }
    }

    /// Eine neue Verbindung zum selben Server; von da an laufen die Transfers über sie.
    fn reconnect(&self) {
        let session = self.session.get() + 10;
        self.session.set(session);
        self.fixture.ok(
            json!({ "op": "session.open", "session": session, "profile_id": self.profile, "cols": 80, "rows": 24 }),
        );
        self.fixture.recorder.find("connected again", |event| {
            event["event"] == "session.state" && event["session"] == session && event["state"] == "connected"
        });
    }

    fn ftp(options: FtpOptions) -> Self {
        let fixture = Fixture::new(Options::default());
        let remote = fixture.directory.join("remote");
        std::fs::create_dir_all(&remote).unwrap();
        let (runtime, commands) = (Runtime::new().unwrap(), Arc::new(Mutex::new(Vec::new())));
        let (mdtm, ftp_refuses) = (options.mdtm.clone(), Arc::clone(&options.refuses));
        let address = runtime
            .block_on(start_ftp(FtpOptions {
                login: ("demo".to_owned(), "geheim".to_owned()),
                root: remote,
                dated_list: true,
                commands: Some(Arc::clone(&commands)),
                ..options
            }))
            .unwrap();
        let extra = json!({ "port": address.port(), "protocol": "ftp", "ftp_tls": "none" });
        Self {
            mdtm,
            ftp_refuses,
            ..Self::over(fixture, extra, commands, runtime)
        }
    }

    fn sftp() -> Self {
        let opening: Arc<Mutex<Option<OpenHook>>> = Arc::default();
        let refuses: Arc<Mutex<Vec<(&'static str, bool)>>> = Arc::default();
        let fixture = Fixture::with(|directory| {
            std::fs::create_dir_all(directory.join("remote")).unwrap();
            let hooks = Arc::clone(&opening);
            Options {
                sftp_root: Some(directory.join("remote")),
                refuses: Arc::clone(&refuses),
                on_open: Some(Arc::new(move |path: &Path| {
                    let hook = hooks.lock().unwrap().clone();
                    if let Some(hook) = hook {
                        hook(path);
                    }
                })),
                ..with_password()
            }
        });
        Self {
            opening,
            refuses,
            ..Self::over(fixture, json!({}), Arc::default(), Runtime::new().unwrap())
        }
    }

    /// Ohne SFTP, über Befehle. `None`, wenn dieser Rechner kein `sh` hat.
    fn shell() -> Option<Self> {
        if !nexus_testserver::has_shell() {
            eprintln!("no sh on this machine – skipped");
            return None;
        }

        let breaks: Arc<Mutex<Option<String>>> = Arc::default();
        let fixture = Fixture::with(|directory| {
            std::fs::create_dir_all(directory.join("remote")).unwrap();
            Options {
                sftp_root: None,
                real_shell: Some(directory.join("remote")),
                breaks_command: Arc::clone(&breaks),
                ..with_password()
            }
        });
        Some(Self {
            breaks,
            ..Self::over(fixture, json!({}), Arc::default(), Runtime::new().unwrap())
        })
    }

    /// Ein zweiter Server mit SFTP als Sitzung 2, sein Ordner ist `root`.
    fn second(&self, root: &Path) -> Running {
        std::fs::create_dir_all(root).unwrap();
        let server = self.fixture.another_server(
            2,
            Options {
                sftp_root: Some(root.to_path_buf()),
                ..with_password()
            },
        );
        let target = self
            .fixture
            .profile(json!({ "name": "target", "port": server.address.port() }));
        self.fixture
            .secrets
            .set(&password_key(&target), "demo", "geheim")
            .unwrap();
        self.fixture
            .ok(json!({ "op": "session.open", "session": 2, "profile_id": target, "cols": 80, "rows": 24 }));
        self.fixture.trust_host_key();
        self.fixture.recorder.find("connected", |event| {
            event["event"] == "session.state" && event["session"] == 2 && event["state"] == "connected"
        });
        server
    }

    fn there(&self, name: &str) -> String {
        format!("{}/{name}", self.home.trim_end_matches('/'))
    }

    fn limit(&self, bytes_per_second: usize) {
        self.fixture
            .ok(json!({ "op": "transfer.limit", "bytes_per_second": bytes_per_second }));
    }

    fn start(&self, request: &Value, resume: Option<u64>) -> u64 {
        let number = self.next.get();
        self.next.set(number + 1);
        let mut request = request.clone();
        request["op"] = json!("transfer.start");
        if request["session"].is_null() {
            request["session"] = json!(self.session.get());
        }
        request["transfer"] = json!(number);
        if let Some(resume) = resume {
            request["resume"] = json!(resume);
        }
        self.fixture.ok(request);
        number
    }

    fn finished(&self, transfer: u64) -> Value {
        self.fixture.recorder.find_within(
            // 16 MiB über die Shell (ohne SFTP) brauchten auf einem ausgelasteten Windows-Rechner der CI gut 120 s;
            // die Grenze fängt nur einen Transfer, der nie endet.
            common::patience().max(Duration::from_secs(300)),
            "the end of the transfer",
            |event| {
                event["event"] == "transfer.state"
                    && event["transfer"] == transfer
                    && matches!(event["state"].as_str(), Some("completed" | "failed" | "cancelled"))
            },
        )
    }

    /// Beginnt einen Transfer und hält ihn mittendrin an, wie ein Abriss; liefert, wie weit er kam.
    fn halted(&self, request: &Value) -> u64 {
        self.halted_when(request, || true)
    }

    /// Wie [`Place::halted`], frühestens, wenn `ready` gilt.
    fn halted_when(&self, request: &Value, ready: impl Fn() -> bool) -> u64 {
        self.limit(RATE);
        let transfer = self.start(request, None);
        self.fixture.recorder.find("so many bytes", |event| {
            event["event"] == "transfer.state"
                && event["transfer"] == transfer
                && event["bytes"].as_u64().is_some_and(|bytes| bytes >= 3 * MIB as u64)
        });
        let patience = std::time::Instant::now();
        while !ready() {
            assert!(patience.elapsed() < common::patience(), "never ready to be halted");
            std::thread::sleep(Duration::from_millis(5));
        }

        self.fixture.ok(json!({ "op": "transfer.suspend" }));
        let end = self.finished(transfer);
        assert_eq!(end["state"], "failed", "{end}");
        self.limit(0);
        end["bytes"].as_u64().unwrap()
    }

    /// Der neue Versuch; liefert, wie viel er nicht noch einmal übertrug.
    fn again(&self, request: &Value, bytes: u64) -> u64 {
        let transfer = self.start(request, Some(bytes));
        let end = self.finished(transfer);
        assert_eq!(end["state"], "completed", "{end}");
        end["resumed"].as_u64().unwrap_or(0)
    }

    /// Ein neuer Versuch, der scheitert.
    fn fails(&self, request: &Value, bytes: u64) -> Value {
        let transfer = self.start(request, Some(bytes));
        let end = self.finished(transfer);
        assert_eq!(end["state"], "failed", "{end}");
        end
    }

    fn reached(&self, transfer: u64, bytes: usize) {
        self.fixture.recorder.find("so many bytes", |event| {
            event["event"] == "transfer.state"
                && event["transfer"] == transfer
                && event["bytes"].as_u64().is_some_and(|done| done >= bytes as u64)
        });
    }

    fn count(&self, verb: &str) -> usize {
        let commands = self.commands.lock().unwrap();
        commands.iter().filter(|command| *command == verb).count()
    }

    fn download(&self) -> Value {
        json!({ "direction": "download", "local": self.local, "remote": self.there("big.bin") })
    }
}

fn pattern(length: usize) -> Vec<u8> {
    (0..length).map(|index| (index * 31 + index / 251) as u8).collect()
}

/// Ersetzt eine Datei durch eine gleich große, die sich nur ganz am Anfang unterscheidet.
fn change(path: &Path) {
    let mut content = std::fs::read(path).unwrap();
    content[0] ^= 0xff;
    std::fs::write(path, content).unwrap();
}

fn aged(path: &Path, seconds: u64) {
    std::fs::File::options()
        .write(true)
        .open(path)
        .unwrap()
        .set_modified(SystemTime::UNIX_EPOCH + Duration::from_secs(seconds))
        .unwrap();
}

fn now() -> u64 {
    SystemTime::now()
        .duration_since(SystemTime::UNIX_EPOCH)
        .unwrap()
        .as_secs()
}

/// Fünf Sekunden nach der vollen Minute, vor zwei Stunden.
fn lately() -> u64 {
    (now() - 7_200) / 60 * 60 + 5
}

/// Ein halber Download, dann ändert sich die Datei dort vielleicht, dann der neue Versuch. Was danach hier liegt, ist
/// immer genau das, was am Server liegt; geliefert wird, wie viel der Versuch davor beitrug.
fn downloaded(place: &Place, before: u64, after: Option<u64>) -> u64 {
    let file = place.remote.join("big.bin");
    std::fs::write(&file, pattern(SIZE)).unwrap();
    aged(&file, before);
    let bytes = place.halted(&place.download());
    if let Some(after) = after {
        change(&file);
        aged(&file, after);
        // Eine gemerkte Liste des Verzeichnisses gilt drei Sekunden.
        std::thread::sleep(Duration::from_millis(3_800));
    }

    let resumed = place.again(&place.download(), bytes);
    assert!(
        std::fs::read(place.local.join("big.bin")).unwrap() == std::fs::read(&file).unwrap(),
        "a file of two versions"
    );
    resumed
}

fn plain_list(no_mdtm: bool) -> FtpOptions {
    FtpOptions {
        plain_list: true,
        silent_feat: true,
        no_mdtm,
        ..FtpOptions::default()
    }
}

/// `LIST` nennt die Minute: Geändert wurde in derselben.
#[test]
fn a_change_within_the_minute_the_listing_names_does_not_mix_two_versions() {
    for no_mdtm in [false, true] {
        let place = Place::ftp(plain_list(no_mdtm));
        assert_eq!(
            downloaded(&place, lately(), Some(lately() + 20)),
            0,
            "no_mdtm {no_mdtm}"
        );
    }
}

/// Bei alten Dateien nennt `LIST` nur den Tag.
#[test]
fn a_change_within_the_day_the_listing_names_does_not_mix_two_versions() {
    for no_mdtm in [false, true] {
        let place = Place::ftp(plain_list(no_mdtm));
        let long_ago = (now() - 400 * 86_400) / 86_400 * 86_400 + 3_600;
        assert_eq!(
            downloaded(&place, long_ago, Some(long_ago + 7_200)),
            0,
            "no_mdtm {no_mdtm}"
        );
    }
}

/// `MLSD` ohne `modify` nennt jede Datei 1970.
#[test]
fn a_change_under_a_listing_without_times_does_not_mix_two_versions() {
    for no_mdtm in [false, true] {
        let place = Place::ftp(FtpOptions {
            undated_mlsd: true,
            no_mdtm,
            ..FtpOptions::default()
        });
        assert_eq!(
            downloaded(&place, lately(), Some(lately() + 3_600)),
            0,
            "no_mdtm {no_mdtm}"
        );
    }
}

/// Auch ein SFTP-Server kann 1970 nennen – dort weiß auch die einzelne Datei nichts Genaueres.
#[test]
fn a_change_under_1970_over_sftp_does_not_mix_two_versions() {
    let place = Place::sftp();
    assert_eq!(downloaded(&place, 0, Some(0)), 0);
}

#[test]
fn a_change_within_the_minute_over_the_shell_does_not_mix_two_versions() {
    let Some(place) = Place::shell() else { return };
    assert_eq!(downloaded(&place, lately(), Some(lately() + 20)), 0);
}

/// Was sich nicht geändert hat, geht weiter, wo der Server die Zeit der einzelnen Datei genau nennt – und kostet dafür
/// einen Befehl je Versuch, wo die Liste es nicht tut, sonst keinen.
#[test]
fn an_unchanged_download_goes_on_wherever_the_server_can_say_so() {
    let dated = Place::ftp(FtpOptions::default());
    assert!(downloaded(&dated, lately(), None) >= 3 * MIB as u64);
    assert_eq!(dated.count("MDTM"), 0);

    let plain = Place::ftp(plain_list(false));
    assert!(downloaded(&plain, lately(), None) >= 3 * MIB as u64);
    assert_eq!(plain.count("MDTM"), 2);

    let undated = Place::ftp(FtpOptions {
        undated_mlsd: true,
        ..FtpOptions::default()
    });
    assert!(downloaded(&undated, lately(), None) >= 3 * MIB as u64);
    assert_eq!(undated.count("MDTM"), 2);

    assert!(downloaded(&Place::sftp(), lately(), None) >= 3 * MIB as u64);
    if let Some(shell) = Place::shell() {
        assert!(downloaded(&shell, lately(), None) >= 3 * MIB as u64);
    }
}

/// Wo niemand sagen kann, ob die Datei noch dieselbe ist, beginnt der neue Versuch von vorn. Kleine Dateien kostet die
/// Frage mehr, als sie spart: Dort wird nicht gefragt.
#[test]
fn without_a_way_to_tell_a_download_starts_over() {
    let place = Place::ftp(plain_list(true));
    assert_eq!(downloaded(&place, lately(), None), 0);
    assert_eq!(place.count("MDTM"), 0);

    let place = Place::ftp(plain_list(false));
    std::fs::write(place.remote.join("small.txt"), "small").unwrap();
    let request = json!({ "direction": "download", "local": place.local, "remote": place.there("small.txt") });
    assert_eq!(place.again(&request, 1), 0);
    assert_eq!(place.count("MDTM"), 0);
}

/// Eine Spur von 0.7.0 nennt nur die Zeit der Liste – auf einer Liste ohne Sekunden sagt das nichts.
#[test]
fn a_trail_of_an_older_version_is_not_trusted_where_the_listing_is_rough() {
    let mut place = Place::ftp(plain_list(false));
    let file = place.remote.join("big.bin");
    std::fs::write(&file, pattern(SIZE)).unwrap();
    // Genau auf die volle Minute: So steht die Zeit der Liste und die der Datei gleich da.
    let minute = lately() / 60 * 60;
    aged(&file, minute);
    let bytes = place.halted(&place.download());

    // Wie die ältere Fassung sie geschrieben hätte: ohne das, was sie nicht kannte.
    let trails = place.fixture.directory.join("data").join("trails.json");
    let mut saved: Value = serde_json::from_str(&std::fs::read_to_string(&trails).unwrap()).unwrap();
    for trail in saved["trails"].as_array_mut().unwrap() {
        for (_, mark) in trail["files"].as_object_mut().unwrap() {
            let source = mark["source"].as_object_mut().unwrap();
            source.retain(|key, _| key == "size" || key == "modified");
        }
    }
    place.fixture.restart_core();
    std::fs::write(&trails, saved.to_string()).unwrap();
    place.fixture.restart_core();
    let profiles = place.fixture.ok(json!({ "op": "profiles.list" }));
    let profile = profiles["profiles"][0]["id"].as_str().unwrap().to_owned();
    place
        .fixture
        .ok(json!({ "op": "session.open", "session": 7, "profile_id": profile, "cols": 80, "rows": 24 }));
    place.fixture.recorder.find("connected again", |event| {
        event["event"] == "session.state" && event["session"] == 7 && event["state"] == "connected"
    });
    let mut request = place.download();
    request["op"] = json!("transfer.start");
    request["session"] = json!(7);
    request["transfer"] = json!(50);
    request["resume"] = json!(bytes);
    place.fixture.ok(request);
    let end = place.finished(50);
    assert_eq!(end["state"], "completed", "{end}");
    assert_eq!(end["resumed"], Value::Null, "{end}");
    assert!(std::fs::read(place.local.join("big.bin")).unwrap() == pattern(SIZE));
}

/// Hinauf zählt die lokale Datei; nennt ihr Laufwerk 1970, ist das keine Zeit.
#[test]
fn an_upload_of_a_file_without_a_time_starts_over() {
    let place = Place::sftp();
    let file = place.local.join("big.bin");
    std::fs::write(&file, pattern(SIZE)).unwrap();
    aged(&file, 0);
    let request = json!({ "direction": "upload", "local": file, "remote": place.home });
    let bytes = place.halted(&request);
    change(&file);
    aged(&file, 0);
    assert_eq!(place.again(&request, bytes), 0);
    assert!(std::fs::read(place.remote.join("big.bin")).unwrap() == std::fs::read(&file).unwrap());
}

/// Von Server zu Server genügt es nicht, dass das letzte Stück passt: Die Quelle muss noch dieselbe sein.
#[test]
fn a_relay_whose_source_changed_does_not_mix_two_versions() {
    // Die Liste der Quelle nennt die Zeit genau, auf die Minute, auf die Minute ohne `MDTM`.
    for (place, later) in [
        (Place::sftp(), 600),
        (Place::ftp(plain_list(false)), 20),
        (Place::ftp(plain_list(true)), 20),
    ] {
        let other = place.fixture.directory.join("other");
        let _server = place.second(&other);
        let file = place.remote.join("big.bin");
        std::fs::write(&file, pattern(SIZE)).unwrap();
        aged(&file, lately());
        let request =
            json!({ "direction": "relay", "local": "/", "remote": place.there("big.bin"), "target_session": 2 });
        let bytes = place.halted(&request);
        change(&file);
        aged(&file, lately() + later);
        std::thread::sleep(Duration::from_millis(3_800));
        assert_eq!(place.again(&request, bytes), 0, "{later}");
        assert!(
            std::fs::read(other.join("big.bin")).unwrap() == std::fs::read(&file).unwrap(),
            "a file of two versions"
        );
    }
}

#[test]
fn a_relay_whose_source_is_the_same_goes_on() {
    for (place, questions) in [(Place::sftp(), 0), (Place::ftp(plain_list(false)), 2)] {
        let other = place.fixture.directory.join("other");
        let _server = place.second(&other);
        let file = place.remote.join("big.bin");
        std::fs::write(&file, pattern(SIZE)).unwrap();
        aged(&file, lately());
        let request =
            json!({ "direction": "relay", "local": "/", "remote": place.there("big.bin"), "target_session": 2 });
        let bytes = place.halted(&request);
        assert!(place.again(&request, bytes) >= 2 * MIB as u64);
        assert!(std::fs::read(other.join("big.bin")).unwrap() == pattern(SIZE));
        assert_eq!(place.count("MDTM"), questions);
    }
}

/// Eine gleich große Datei mit gleichem Ende, die der Versuch davor gar nicht erst erreicht hat, ist nicht die
/// übertragene.
#[test]
fn a_relay_does_not_leave_an_old_version_it_never_touched() {
    let place = Place::sftp();
    let other = place.fixture.directory.join("other");
    let _server = place.second(&other);
    std::fs::create_dir_all(place.remote.join("set")).unwrap();
    std::fs::create_dir_all(other.join("set")).unwrap();
    std::fs::write(place.remote.join("set").join("a.bin"), pattern(2 * MIB)).unwrap();
    std::fs::write(other.join("set").join("a.bin"), pattern(2 * MIB)).unwrap();
    change(&place.remote.join("set").join("a.bin"));
    let request = json!({ "direction": "relay", "local": "/", "remote": "/set", "target_session": 2 });
    assert_eq!(place.again(&request, 1), 0);
    assert!(
        std::fs::read(other.join("set").join("a.bin")).unwrap()
            == std::fs::read(place.remote.join("set").join("a.bin")).unwrap()
    );
}

/// Zwei Dateien gleichen Namens, in denselben Ordner geholt (von zwei Servern oder aus zwei Ordnern): Die Teil-Datei gehört
/// immer nur der, die zuletzt in sie schrieb.
#[test]
fn a_partial_file_another_download_wrote_into_is_not_continued() {
    let place = Place::sftp();
    for (folder, flip) in [("one", 0u8), ("two", 0xff)] {
        std::fs::create_dir_all(place.remote.join(folder)).unwrap();
        let content: Vec<u8> = pattern(SIZE).iter().map(|byte| byte ^ flip).collect();
        std::fs::write(place.remote.join(folder).join("big.bin"), content).unwrap();
    }
    let from = |folder: &str| {
        let remote = place.there(&format!("{folder}/big.bin"));
        json!({ "direction": "download", "local": place.local, "remote": remote })
    };
    let bytes = place.halted(&from("one"));
    let other = place.halted(&from("two"));

    assert_eq!(place.again(&from("one"), bytes), 0);
    let arrived = || std::fs::read(place.local.join("big.bin")).unwrap();
    assert!(
        arrived() == std::fs::read(place.remote.join("one").join("big.bin")).unwrap(),
        "a file of two versions"
    );
    // Und die andere fängt dann auch von vorn an.
    assert_eq!(place.again(&from("two"), other), 0);
    assert!(arrived() == std::fs::read(place.remote.join("two").join("big.bin")).unwrap());
}

/// Bricht die Verbindung, während der Kern nach der Zeit der Datei fragt, hat sich an der Datei nichts geändert: Was schon
/// hier liegt, bleibt, und der nächste Versuch macht darin weiter.
#[test]
fn a_connection_that_breaks_at_the_question_costs_nothing() {
    for answer in [MdtmAnswer::Breaks, MdtmAnswer::Hangs] {
        let place = Place::ftp(plain_list(false));
        std::fs::write(place.remote.join("big.bin"), pattern(SIZE)).unwrap();
        aged(&place.remote.join("big.bin"), lately());
        let bytes = place.halted(&place.download());
        let partial = place.local.join("big.bin.nexus-part");
        let left = std::fs::metadata(&partial).unwrap().len();

        place.mdtm.set(0, answer);
        place.fails(&place.download(), bytes);
        assert_eq!(
            std::fs::metadata(&partial).map(|left| left.len()).ok(),
            Some(left),
            "{answer:?}"
        );

        place.mdtm.set(0, MdtmAnswer::Answers);
        place.reconnect();
        assert_eq!(place.again(&place.download(), bytes), left, "{answer:?}");
        assert!(std::fs::read(place.local.join("big.bin")).unwrap() == pattern(SIZE));
    }
}

/// Geht nur eine Antwort verloren, fragt der Kern über eine neue Verbindung noch einmal.
#[test]
fn a_question_that_is_lost_once_is_asked_again() {
    let place = Place::ftp(plain_list(false));
    std::fs::write(place.remote.join("big.bin"), pattern(SIZE)).unwrap();
    aged(&place.remote.join("big.bin"), lately());
    let bytes = place.halted(&place.download());
    let left = std::fs::metadata(place.local.join("big.bin.nexus-part")).unwrap().len();
    let before = place.count("MDTM");
    place.mdtm.set(0, MdtmAnswer::Hangs);
    let transfer = place.start(&place.download(), Some(bytes));
    while place.count("MDTM") == before {
        std::thread::sleep(Duration::from_millis(20));
    }
    std::thread::sleep(Duration::from_millis(500));
    place.mdtm.set(0, MdtmAnswer::Answers);
    let end = place.finished(transfer);
    assert_eq!(
        (&end["state"], &end["resumed"]),
        (&json!("completed"), &json!(left)),
        "{end}"
    );
    assert_eq!(place.count("MDTM"), before + 2);
}

/// Über die Shell dasselbe: Ein Befehl, der ohne Rückgabewert endet, sagt nichts.
#[test]
fn a_command_that_breaks_at_the_question_costs_nothing() {
    let Some(place) = Place::shell() else { return };
    std::fs::write(place.remote.join("big.bin"), pattern(SIZE)).unwrap();
    aged(&place.remote.join("big.bin"), lately());
    let bytes = place.halted(&place.download());
    let partial = place.local.join("big.bin.nexus-part");
    let left = std::fs::metadata(&partial).unwrap().len();

    *place.breaks.lock().unwrap() = Some("stat -Lc".to_owned());
    place.fails(&place.download(), bytes);
    assert_eq!(std::fs::metadata(&partial).map(|left| left.len()).ok(), Some(left));

    *place.breaks.lock().unwrap() = None;
    assert_eq!(place.again(&place.download(), bytes), left);
    assert!(std::fs::read(place.local.join("big.bin")).unwrap() == pattern(SIZE));
}

/// Und von Server zu Server fällt die Spur nicht.
#[test]
fn a_connection_that_breaks_at_the_question_does_not_cost_the_trail_of_a_relay() {
    let place = Place::ftp(plain_list(false));
    let other = place.fixture.directory.join("other");
    let _server = place.second(&other);
    std::fs::write(place.remote.join("big.bin"), pattern(SIZE)).unwrap();
    aged(&place.remote.join("big.bin"), lately());
    let request = json!({ "direction": "relay", "local": "/", "remote": place.there("big.bin"), "target_session": 2 });
    let bytes = place.halted(&request);

    place.mdtm.set(0, MdtmAnswer::Breaks);
    place.fails(&request, bytes);
    place.mdtm.set(0, MdtmAnswer::Answers);
    place.reconnect();
    assert!(place.again(&request, bytes) >= 2 * MIB as u64);
    assert!(std::fs::read(other.join("big.bin")).unwrap() == pattern(SIZE));
}

/// Ein einzelner seltsamer Name, den der Server nicht versteht (501), sagt nichts über die übrigen Dateien.
#[test]
fn one_odd_name_does_not_end_resuming() {
    let place = Place::ftp(plain_list(false));
    std::fs::write(place.remote.join("odd.bin"), pattern(2 * MIB)).unwrap();
    let odd = json!({ "direction": "download", "local": place.local, "remote": place.there("odd.bin") });
    assert_eq!(place.again(&odd, 1), 0);
    // Eine gemerkte Liste des Verzeichnisses gilt drei Sekunden.
    std::thread::sleep(Duration::from_millis(3_800));
    assert!(downloaded(&place, lately(), None) >= 3 * MIB as u64);
}

/// Auch eine Antwort, als kennte der Server den Befehl nicht (500), zählt nicht, wenn er ihn schon einmal beantwortet hat.
#[test]
fn a_server_that_answered_once_knows_the_question() {
    let place = Place::ftp(plain_list(false));
    for name in ["x.bin", "y.bin"] {
        std::fs::write(place.remote.join(name), pattern(2 * MIB)).unwrap();
        place.mdtm.set(
            0,
            if name == "x.bin" {
                MdtmAnswer::Answers
            } else {
                MdtmAnswer::Unknown
            },
        );
        let request = json!({ "direction": "download", "local": place.local, "remote": place.there(name) });
        std::thread::sleep(Duration::from_millis(3_800));
        assert_eq!(place.again(&request, 1), 0);
    }
    place.mdtm.set(0, MdtmAnswer::Answers);
    std::thread::sleep(Duration::from_millis(3_800));
    assert!(downloaded(&place, lately(), None) >= 3 * MIB as u64);
}

/// Die Spur eines Transfers, der noch wartet, gehört auch dazu: Schreibt inzwischen ein anderer in dieselbe Teil-Datei,
/// macht er nicht in dessen Bytes weiter.
#[test]
fn a_waiting_transfer_does_not_go_on_in_what_another_wrote() {
    let place = Place::sftp();
    for (folder, flip) in [("one", 0u8), ("two", 0xff)] {
        std::fs::create_dir_all(place.remote.join(folder)).unwrap();
        let content: Vec<u8> = pattern(SIZE).iter().map(|byte| byte ^ flip).collect();
        std::fs::write(place.remote.join(folder).join("big.bin"), content).unwrap();
    }
    for name in ["x.bin", "y.bin"] {
        std::fs::write(place.remote.join(name), pattern(SIZE)).unwrap();
    }
    let from = |path: &str| json!({ "direction": "download", "local": place.local, "remote": place.there(path) });
    let bytes = place.halted(&from("one/big.bin"));

    // Beide Plätze sind belegt; T1 wartet schon mit seiner Spur, T2 rückt vor ihn.
    place.limit(RATE);
    let busy = [place.start(&from("x.bin"), None), place.start(&from("y.bin"), None)];
    place.reached(busy[1], 1);
    let waiting = place.start(&from("one/big.bin"), Some(bytes));
    let passing = place.start(&from("two/big.bin"), None);
    place.fixture.recorder.find("queued", |event| {
        event["event"] == "transfer.state" && event["transfer"] == passing && event["state"] == "queued"
    });
    place
        .fixture
        .ok(json!({ "op": "transfer.move", "transfer": passing, "before": waiting }));
    place
        .fixture
        .ok(json!({ "op": "transfer.cancel", "transfer": busy[0] }));
    place.reached(passing, MIB);
    place
        .fixture
        .ok(json!({ "op": "transfer.cancel", "transfer": passing }));
    assert_eq!(place.finished(passing)["state"], "cancelled");
    place.limit(0);
    let end = place.finished(waiting);
    assert_eq!(end["state"], "completed", "{end}");
    assert!(
        std::fs::read(place.local.join("big.bin")).unwrap()
            == std::fs::read(place.remote.join("one").join("big.bin")).unwrap(),
        "a file of two versions: {end}"
    );
}

/// Kennt die Spur die Datei und passt sie nicht, gilt auch nicht, was die App nennt.
#[test]
fn an_upload_whose_trail_does_not_match_starts_over() {
    let place = Place::sftp();
    let file = place.local.join("big.bin");
    std::fs::write(&file, pattern(SIZE)).unwrap();
    aged(&file, lately());
    let request = json!({ "direction": "upload", "local": file, "remote": place.home });
    let bytes = place.halted(&request);
    change(&file);
    aged(&file, lately() + 600);
    assert_eq!(place.again(&request, bytes), 0);
    assert!(std::fs::read(place.remote.join("big.bin")).unwrap() == std::fs::read(&file).unwrap());
}

/// Dieselben Pfade an zwei Servern sind zwei Transfers: Was der eine bekam, hat der andere nicht.
#[test]
fn what_one_server_got_is_not_done_at_another() {
    let place = Place::sftp();
    let other = place.fixture.directory.join("other");
    let _server = place.second(&other);
    let fill = |folder: &Path, flip: u8| {
        std::fs::create_dir_all(folder).unwrap();
        let content = |size: usize| pattern(size).iter().map(|byte| byte ^ flip).collect::<Vec<u8>>();
        std::fs::write(folder.join("a.bin"), content(MIB)).unwrap();
        std::fs::write(folder.join("big.bin"), content(SIZE)).unwrap();
        for name in ["a.bin", "big.bin"] {
            aged(&folder.join(name), lately());
        }
    };
    let same = |one: &Path, two: &Path| std::fs::read(one).unwrap() == std::fs::read(two).unwrap();

    // Hinauf: Am ersten Server liegt eine alte, gleich große Fassung; der zweite bekommt a.bin.
    let site = place.local.join("site");
    fill(&site, 0);
    std::fs::create_dir_all(place.remote.join("site")).unwrap();
    std::fs::write(place.remote.join("site").join("a.bin"), vec![7u8; MIB]).unwrap();
    let up = json!({ "direction": "upload", "local": site, "remote": "/", "session": 2 });
    let bytes = place.halted_when(&up, || other.join("site").join("a.bin").exists());
    assert!(same(&site.join("a.bin"), &other.join("site").join("a.bin")));
    let mut first = up.clone();
    first["session"] = json!(1);
    assert_eq!(place.again(&first, bytes), 0);
    assert!(
        same(&site.join("a.bin"), &place.remote.join("site").join("a.bin")),
        "an old version stayed at the first server"
    );

    // Herunter: Beide Server haben denselben Ordner, verschieden gefüllt, gleich alt.
    fill(&place.remote.join("set"), 1);
    fill(&other.join("set"), 2);
    let down = json!({ "direction": "download", "local": place.local, "remote": "/set", "session": 2 });
    let bytes = place.halted_when(&down, || place.local.join("set").join("a.bin").exists());
    let mut first = down.clone();
    first["session"] = json!(1);
    assert_eq!(place.again(&first, bytes), 0);
    for name in ["a.bin", "big.bin"] {
        let here = place.local.join("set").join(name);
        assert!(same(&here, &place.remote.join("set").join(name)), "{name}");
    }
}

/// Auch von Server zu Server zählt, woher und wohin.
#[test]
fn what_went_to_one_server_did_not_go_to_another() {
    let place = Place::sftp();
    let roots = ["other", "third"].map(|name| place.fixture.directory.join(name));
    let _second = place.second(&roots[0]);
    std::fs::create_dir_all(&roots[1]).unwrap();
    let third = place.fixture.another_server(
        3,
        Options {
            sftp_root: Some(roots[1].clone()),
            ..with_password()
        },
    );
    let profile = place
        .fixture
        .profile(json!({ "name": "third", "port": third.address.port() }));
    place
        .fixture
        .secrets
        .set(&password_key(&profile), "demo", "geheim")
        .unwrap();
    place
        .fixture
        .ok(json!({ "op": "session.open", "session": 3, "profile_id": profile, "cols": 80, "rows": 24 }));
    place.fixture.trust_host_key();
    place.fixture.recorder.find("connected", |event| {
        event["event"] == "session.state" && event["session"] == 3 && event["state"] == "connected"
    });

    // Gleiche Größe, gleiches Ende, gleiche Zeit – nur der Anfang ist an jedem Server ein anderer.
    for (root, flip) in [(&place.remote, 1u8), (&roots[0], 2), (&roots[1], 3)] {
        std::fs::create_dir_all(root.join("set")).unwrap();
        for (name, size) in [("a.bin", MIB + 1), ("big.bin", SIZE)] {
            let mut content = pattern(size);
            content[0] ^= flip;
            if name == "a.bin" || flip == 1 {
                std::fs::write(root.join("set").join(name), content).unwrap();
                aged(&root.join("set").join(name), lately());
            }
        }
    }
    let to = |target: u64| json!({ "direction": "relay", "local": "/", "remote": "/set", "target_session": target, "session": 1 });
    let same = |one: &Path, two: &Path| std::fs::read(one).unwrap() == std::fs::read(two).unwrap();
    let a = |root: &Path| root.join("set").join("a.bin");
    let bytes = place.halted_when(&to(2), || same(&a(&place.remote), &a(&roots[0])));
    assert!(same(
        &place.remote.join("set").join("a.bin"),
        &roots[0].join("set").join("a.bin")
    ));
    assert_eq!(place.again(&to(3), bytes), 0);
    assert!(
        same(
            &place.remote.join("set").join("a.bin"),
            &roots[1].join("set").join("a.bin")
        ),
        "an old version stayed at the third server"
    );
}

/// Zwischen dem Auflisten und dem Öffnen kann sich eine Datei ändern. Wer mitten in ihr weitermacht, sieht noch einmal hin.
#[test]
fn a_file_that_changes_between_listing_and_opening_starts_over() {
    for relay in [false, true] {
        let place = Place::sftp();
        let other = place.fixture.directory.join("other");
        let _server = place.second(&other);
        let file = place.remote.join("big.bin");
        std::fs::write(&file, pattern(SIZE)).unwrap();
        aged(&file, lately());
        let request = if relay {
            json!({ "direction": "relay", "local": "/", "remote": "/big.bin", "target_session": 2 })
        } else {
            place.download()
        };
        let bytes = place.halted(&request);

        let (once, changing) = (Mutex::new(true), file.clone());
        let hook: OpenHook = Arc::new(move |path: &Path| {
            if path.ends_with("big.bin") && std::mem::take(&mut *once.lock().unwrap()) {
                change(&changing);
                aged(&changing, lately() + 600);
            }
        });
        *place.opening.lock().unwrap() = Some(hook);
        assert_eq!(place.again(&request, bytes), 0, "relay {relay}");
        let arrived = if relay { &other } else { &place.local }.join("big.bin");
        assert!(
            std::fs::read(arrived).unwrap() == std::fs::read(&file).unwrap(),
            "a file of two versions, relay {relay}"
        );
    }
}

/// Dasselbe hinauf: Die lokale Datei ändert sich, während der Kern am Server nachsieht, was von ihr dort liegt.
#[test]
fn a_local_file_that_changes_before_it_is_opened_starts_over() {
    let place = Place::sftp();
    let file = place.local.join("big.bin");
    std::fs::write(&file, pattern(SIZE)).unwrap();
    aged(&file, lately());
    let request = json!({ "direction": "upload", "local": file, "remote": place.home });
    let bytes = place.halted(&request);

    let changing = file.clone();
    let hook: OpenHook = Arc::new(move |path: &Path| {
        if path.ends_with("big.bin.nexus-part") {
            change(&changing);
            aged(&changing, lately() + 600);
        }
    });
    *place.opening.lock().unwrap() = Some(hook);
    assert_eq!(place.again(&request, bytes), 0);
    assert!(std::fs::read(place.remote.join("big.bin")).unwrap() == std::fs::read(&file).unwrap());
}

/// Über FTP mit `MLSD`: In einem Ordner liegen zwischen dem Auflisten und einer späten Datei die Dateien davor.
#[test]
fn a_late_file_of_a_folder_over_ftp_is_looked_at_again() {
    let place = Place::ftp(FtpOptions::default());
    let set = place.remote.join("set");
    std::fs::create_dir_all(&set).unwrap();
    for (name, size) in [("a.bin", 1_000), ("b.bin", 1_000), ("big.bin", SIZE)] {
        std::fs::write(set.join(name), pattern(size)).unwrap();
        aged(&set.join(name), lately());
    }
    let request = json!({ "direction": "download", "local": place.local, "remote": place.there("set") });
    let bytes = place.halted(&request);

    // Die beiden ersten sind inzwischen groß und belegen beide Plätze, bis die gemerkte Liste alt ist.
    for name in ["a.bin", "b.bin"] {
        std::fs::write(set.join(name), pattern(SIZE)).unwrap();
        aged(&set.join(name), lately() + 60);
    }
    std::thread::sleep(Duration::from_millis(3_800));
    place.limit(2 * RATE);
    let transfer = place.start(&request, Some(bytes));
    place.reached(transfer, 4 * MIB);
    change(&set.join("big.bin"));
    aged(&set.join("big.bin"), lately() + 600);
    place.reached(transfer, SIZE + 4 * MIB);
    place.limit(0);
    let end = place.finished(transfer);
    assert_eq!(end["state"], "completed", "{end}");
    let arrived = std::fs::read(place.local.join("set").join("big.bin")).unwrap();
    assert!(
        arrived == std::fs::read(set.join("big.bin")).unwrap(),
        "a file of two versions: {end}"
    );
}

impl Place {
    /// Schreibt `trails.json` so um, wie 0.7.0 sie hinterließe, und startet den Kern neu. `twice`: Dieselbe Spur steht
    /// zweimal da.
    fn as_before(&mut self, twice: bool) {
        let trails = self.fixture.directory.join("data").join("trails.json");
        self.fixture.restart_core();
        let mut saved: Value = serde_json::from_str(&std::fs::read_to_string(&trails).unwrap()).unwrap();
        let list = saved["trails"].as_array_mut().unwrap();
        for trail in list.iter_mut() {
            let known = ["direction", "local", "remote", "name", "files"];
            trail
                .as_object_mut()
                .unwrap()
                .retain(|key, _| known.contains(&key.as_str()));
            for (_, mark) in trail["files"].as_object_mut().unwrap() {
                let source = mark["source"].as_object_mut().unwrap();
                source.retain(|key, _| key == "size" || key == "modified");
            }
        }
        if twice {
            let again = list[0].clone();
            list.push(again);
        }
        std::fs::write(&trails, saved.to_string()).unwrap();
        self.fixture.restart_core();
        self.reconnect();
    }

    fn job(&self, profile: Option<&str>) -> Value {
        json!({
            "direction": "download", "local": self.local, "remote": self.there("big.bin"), "profile": profile,
        })
    }

    fn retain(&self, jobs: &[Value]) {
        self.fixture.ok(json!({ "op": "transfer.retain", "jobs": jobs }));
    }
}

/// Nach dem Update von 0.7.0: Eine Spur ohne Server bekommt den ihres Transfers, wenn es keinen Zweifel gibt – auch wenn
/// zwischendurch wieder die alte Fassung lief.
#[test]
fn a_trail_of_an_older_version_gets_the_server_of_its_transfer() {
    let mut place = Place::sftp();
    std::fs::write(place.remote.join("big.bin"), pattern(SIZE)).unwrap();
    aged(&place.remote.join("big.bin"), lately());
    let bytes = place.halted(&place.download());
    let partial = place.local.join("big.bin.nexus-part");
    let left = std::fs::metadata(&partial).unwrap().len();

    for _ in 0..2 {
        place.as_before(false);
        place.retain(&[place.job(Some(&place.profile))]);
        assert_eq!(std::fs::metadata(&partial).map(|left| left.len()).ok(), Some(left));
        place.fixture.restart_core();
    }

    place.reconnect();
    assert_eq!(place.again(&place.download(), bytes), left);
    assert!(std::fs::read(place.local.join("big.bin")).unwrap() == pattern(SIZE));
}

/// Ist es nicht eindeutig, wird nicht fortgesetzt – und nichts weggeräumt, solange die App den Transfer noch zeigt.
#[test]
fn an_ambiguous_trail_of_an_older_version_is_left_alone() {
    for twice in [false, true] {
        let mut place = Place::sftp();
        std::fs::write(place.remote.join("big.bin"), pattern(SIZE)).unwrap();
        aged(&place.remote.join("big.bin"), lately());
        let bytes = place.halted(&place.download());
        let partial = place.local.join("big.bin.nexus-part");
        place.as_before(twice);
        let mut jobs = vec![place.job(Some(&place.profile))];
        if !twice {
            jobs.push(place.job(Some("another")));
        }
        for _ in 0..2 {
            place.retain(&jobs);
            assert!(partial.exists(), "twice {twice}");
            place.fixture.restart_core();
            let trails = place.fixture.directory.join("data").join("trails.json");
            let saved: Value = serde_json::from_str(&std::fs::read_to_string(trails).unwrap()).unwrap();
            for trail in saved["trails"].as_array().unwrap() {
                assert!(trail["profile"].is_null(), "twice {twice}: {saved}");
            }
        }

        // Zeigt die App keinen davon mehr, geht sie wie jede andere.
        place.retain(&[]);
        assert!(!partial.exists(), "twice {twice}");
        place.reconnect();
        assert_eq!(place.again(&place.download(), bytes), 0);
    }
}

/// Ohne die Frage der App gehört sie zu keinem.
#[test]
fn a_trail_that_names_no_server_counts_as_none() {
    let mut place = Place::sftp();
    std::fs::write(place.remote.join("big.bin"), pattern(SIZE)).unwrap();
    aged(&place.remote.join("big.bin"), lately());
    let bytes = place.halted(&place.download());
    place.as_before(false);
    assert_eq!(place.again(&place.download(), bytes), 0);
}

/// Zeigt das Profil inzwischen auf einen anderen Rechner, ist es ein anderer Server.
#[test]
fn a_trail_of_another_host_is_not_continued() {
    let place = Place::sftp();
    std::fs::write(place.remote.join("big.bin"), pattern(SIZE)).unwrap();
    aged(&place.remote.join("big.bin"), lately());
    let bytes = place.halted(&place.download());

    let moved = place
        .fixture
        .profile(json!({ "id": place.profile, "host": "localhost" }));
    assert_eq!(moved, place.profile);
    place
        .fixture
        .secrets
        .delete(&nexus_core::secrets::target_key(&place.profile));
    place
        .fixture
        .secrets
        .set(&password_key(&place.profile), "demo", "geheim")
        .unwrap();
    place.session.set(11);
    place
        .fixture
        .ok(json!({ "op": "session.open", "session": 11, "profile_id": place.profile, "cols": 80, "rows": 24 }));
    place.fixture.recorder.find("connected or asked", |event| {
        (event["event"] == "session.state" && event["session"] == 11 && event["state"] == "connected")
            || (event["event"] == "prompt.host_key" && event["session"] == 11)
    });
    if let Some(prompt) = place
        .fixture
        .recorder
        .all("prompt.host_key")
        .into_iter()
        .find(|prompt| prompt["session"] == 11)
    {
        place.fixture.answer(&prompt, json!({ "accept": true }));
    }
    place.fixture.recorder.find("connected", |event| {
        event["event"] == "session.state" && event["session"] == 11 && event["state"] == "connected"
    });
    assert_eq!(place.again(&place.download(), bytes), 0);
}

/// Ein FTP-Server mit `MLSD`, der beim `nth`-ten Befehl `verb` verschwindet, sobald `armed` gilt.
fn vanishing(verb: &'static str, nth: usize) -> (Place, Arc<Mutex<bool>>) {
    let (armed, mdtm) = (Arc::new(Mutex::new(false)), MdtmPlay::default());
    let (watch, play, seen) = (Arc::clone(&armed), mdtm.clone(), Mutex::new(0));
    let hook: CommandHook = Arc::new(move |command: &str| {
        if command == verb && *watch.lock().unwrap() {
            let mut seen = seen.lock().unwrap();
            *seen += 1;
            if *seen >= nth {
                play.set(0, MdtmAnswer::Down);
            }
        }
    });
    let place = Place::ftp(FtpOptions {
        mdtm,
        on_command: Some(hook),
        ..FtpOptions::default()
    });
    (place, armed)
}

/// Reißt die Verbindung, ehe in der Teil-Datei etwas geschah, gilt weiter, was die Spur davon wusste – nach einem Absturz
/// nur, was sicher auf der Platte stand.
#[test]
fn a_partial_file_nothing_was_written_to_keeps_its_mark() {
    // Beim zweiten Blick auf die Datei und beim ersten Lesen.
    for (verb, nth) in [("MLSD", 2), ("RETR", 1)] {
        let (mut place, armed) = vanishing(verb, nth);
        std::fs::write(place.remote.join("big.bin"), pattern(SIZE)).unwrap();
        aged(&place.remote.join("big.bin"), lately());
        let bytes = place.halted(&place.download());
        let partial = place.local.join("big.bin.nexus-part");

        // Wie nach einem Absturz: Sicher sind zwei MiB, dahinter steht Müll.
        let trails = place.fixture.directory.join("data").join("trails.json");
        let mut saved: Value = serde_json::from_str(&std::fs::read_to_string(&trails).unwrap()).unwrap();
        let path = place.there("big.bin");
        saved["trails"][0]["files"][&path]["reached"] = json!({ "writing": { "partial": partial, "safe": 2 * MIB } });
        let mut content = std::fs::read(&partial).unwrap();
        content[2 * MIB..].fill(0xee);
        place.fixture.restart_core();
        std::fs::write(&trails, saved.to_string()).unwrap();
        std::fs::write(&partial, &content).unwrap();
        place.fixture.restart_core();
        place.reconnect();

        *armed.lock().unwrap() = true;
        place.fails(&place.download(), bytes);
        *armed.lock().unwrap() = false;
        place.mdtm.set(0, MdtmAnswer::Answers);
        place.reconnect();
        assert_eq!(place.again(&place.download(), bytes), 2 * MIB as u64);
        assert!(std::fs::read(place.local.join("big.bin")).unwrap() == pattern(SIZE));
    }
}

/// Kam kein Byte, gibt es nichts, worin es weiterginge: keine leere Teil-Datei und keine Spur, die eine nennt.
#[test]
fn a_download_without_a_byte_leaves_nothing_behind() {
    let (place, armed) = vanishing("RETR", 1);
    std::fs::write(place.remote.join("big.bin"), pattern(SIZE)).unwrap();
    aged(&place.remote.join("big.bin"), lately());
    *armed.lock().unwrap() = true;
    place.fails(&place.download(), 1);
    assert!(!place.local.join("big.bin.nexus-part").exists());
    let trails = place.fixture.directory.join("data").join("trails.json");
    let saved = std::fs::read_to_string(&trails).unwrap_or_default();
    assert!(!saved.contains("big.bin"), "{saved}");
}

/// Von Server zu Server ebenso: Reißt die Quelle weg, ehe am Ziel etwas geschah, weiß die Spur noch, wie weit er kam.
#[test]
fn a_relay_that_never_began_keeps_its_mark() {
    let (place, armed) = vanishing("RETR", 1);
    let other = place.fixture.directory.join("other");
    let _server = place.second(&other);
    std::fs::write(place.remote.join("big.bin"), pattern(SIZE)).unwrap();
    aged(&place.remote.join("big.bin"), lately());
    let request = json!({ "direction": "relay", "local": "/", "remote": place.there("big.bin"), "target_session": 2 });
    let bytes = place.halted(&request);

    *armed.lock().unwrap() = true;
    place.fails(&request, bytes);
    *armed.lock().unwrap() = false;
    place.mdtm.set(0, MdtmAnswer::Answers);
    place.reconnect();
    assert!(place.again(&request, bytes) >= 2 * MIB as u64);
    assert!(std::fs::read(other.join("big.bin")).unwrap() == pattern(SIZE));
}

/// Lehnt der Server etwas ab, ehe das erste Byte kommt, ist an der Teil-Datei nichts falsch: Sie bleibt, und später geht es
/// in ihr weiter.
#[test]
fn a_refusal_before_the_first_byte_costs_nothing() {
    for refused in ["open", "read"] {
        let place = Place::sftp();
        std::fs::write(place.remote.join("big.bin"), pattern(SIZE)).unwrap();
        aged(&place.remote.join("big.bin"), lately());
        let bytes = place.halted(&place.download());
        let partial = place.local.join("big.bin.nexus-part");
        let left = std::fs::metadata(&partial).unwrap().len();
        *place.refuses.lock().unwrap() = vec![(refused, false)];
        place.fails(&place.download(), bytes);
        assert_eq!(
            std::fs::metadata(&partial).map(|left| left.len()).ok(),
            Some(left),
            "{refused}"
        );
        place.refuses.lock().unwrap().clear();
        assert_eq!(place.again(&place.download(), bytes), left, "{refused}");
        assert!(std::fs::read(place.local.join("big.bin")).unwrap() == pattern(SIZE));
    }

    // Über FTP: eine Übertragung, die nicht beginnt, und eine Liste, die zweimal nicht kommt.
    for refused in ["RETR", "MLSD"] {
        let refuses: Arc<Mutex<Option<&'static str>>> = Arc::default();
        let (armed, seen, switch) = (Arc::new(Mutex::new(false)), Mutex::new(0), Arc::clone(&refuses));
        let watch = Arc::clone(&armed);
        let hook: CommandHook = Arc::new(move |verb: &str| {
            // Der Plan darf noch auflisten; abgelehnt wird, wer danach noch einmal hinsieht.
            let mut seen = seen.lock().unwrap();
            *seen += u32::from(verb == "MLSD" && *watch.lock().unwrap());
            if *watch.lock().unwrap() && (refused == "RETR" || *seen > 1) {
                *switch.lock().unwrap() = Some(refused);
            }
        });
        let place = Place::ftp(FtpOptions {
            refuses,
            on_command: Some(hook),
            ..FtpOptions::default()
        });
        std::fs::write(place.remote.join("big.bin"), pattern(SIZE)).unwrap();
        aged(&place.remote.join("big.bin"), lately());
        let bytes = place.halted(&place.download());
        let partial = place.local.join("big.bin.nexus-part");
        let left = std::fs::metadata(&partial).unwrap().len();
        std::thread::sleep(Duration::from_millis(3_800));
        *armed.lock().unwrap() = true;
        place.fails(&place.download(), bytes);
        assert_eq!(
            std::fs::metadata(&partial).map(|left| left.len()).ok(),
            Some(left),
            "{refused}"
        );
        *armed.lock().unwrap() = false;
        *place.ftp_refuses.lock().unwrap() = None;
        assert_eq!(place.again(&place.download(), bytes), left, "{refused}");
    }
}

/// Wer an einer offenen Datei nichts sagt, sagt es unter ihrem Namen.
#[test]
fn a_server_without_fstat_is_asked_by_name() {
    let place = Place::sftp();
    std::fs::write(place.remote.join("big.bin"), pattern(SIZE)).unwrap();
    aged(&place.remote.join("big.bin"), lately());
    let bytes = place.halted(&place.download());
    *place.refuses.lock().unwrap() = vec![("fstat", false)];
    assert!(place.again(&place.download(), bytes) >= 3 * MIB as u64);
}

/// Dasselbe von Server zu Server und hinauf: Was am Ziel liegt, kürzt kein Fehler.
#[test]
fn a_refusal_or_break_while_comparing_costs_nothing_at_the_target() {
    for (kind, broken) in [("relay", false), ("relay", true), ("upload", true), ("folder", true)] {
        let place = Place::sftp();
        let other = place.fixture.directory.join("other");
        let _server = place.second(&other);
        let (request, partial) = match kind {
            // Verglichen wird mit dem, was die Quelle sagt: Dort geschieht es.
            "relay" => {
                std::fs::write(place.remote.join("big.bin"), pattern(SIZE)).unwrap();
                aged(&place.remote.join("big.bin"), lately());
                (
                    json!({ "direction": "relay", "local": "/", "remote": "/big.bin", "target_session": 2 }),
                    other.join("big.bin.nexus-part"),
                )
            }
            _ => {
                let folder = place.local.join("up");
                std::fs::create_dir_all(&folder).unwrap();
                std::fs::write(folder.join("big.bin"), pattern(SIZE)).unwrap();
                aged(&folder.join("big.bin"), lately());
                std::fs::create_dir_all(place.remote.join("up")).unwrap();
                let (local, remote) = match kind {
                    "upload" => (folder.join("big.bin"), "/up"),
                    _ => (folder, "/"),
                };
                (
                    json!({ "direction": "upload", "local": local, "remote": remote }),
                    place.remote.join("up").join("big.bin.nexus-part"),
                )
            }
        };
        let bytes = place.halted(&request);
        // Was schon unterwegs war, schreibt der Server noch zu Ende.
        std::thread::sleep(Duration::from_millis(500));
        let left = std::fs::metadata(&partial).unwrap().len();
        *place.refuses.lock().unwrap() = vec![("read", broken)];
        place.fails(&request, bytes);
        assert_eq!(
            std::fs::metadata(&partial).map(|left| left.len()).ok(),
            Some(left),
            "{kind}, broken {broken}"
        );
        place.refuses.lock().unwrap().clear();
        assert!(
            place.again(&request, bytes) >= 2 * MIB as u64,
            "{kind}, broken {broken}"
        );
    }
}

/// Ist das Laufwerk gerade weg, ist die Teil-Datei nicht leer.
#[test]
fn a_folder_that_is_gone_for_a_while_costs_nothing() {
    let place = Place::sftp();
    std::fs::write(place.remote.join("big.bin"), pattern(SIZE)).unwrap();
    aged(&place.remote.join("big.bin"), lately());
    let bytes = place.halted(&place.download());
    let left = std::fs::metadata(place.local.join("big.bin.nexus-part")).unwrap().len();

    let away = place.fixture.directory.join("away");
    std::fs::rename(&place.local, &away).unwrap();
    place.fails(&place.download(), bytes);
    std::fs::rename(&away, &place.local).unwrap();
    assert_eq!(place.again(&place.download(), bytes), left);
    assert!(std::fs::read(place.local.join("big.bin")).unwrap() == pattern(SIZE));
}

fn two_folders(place: &Place) {
    for (folder, flip) in [("one", 0u8), ("two", 0xff)] {
        std::fs::create_dir_all(place.remote.join(folder)).unwrap();
        let content: Vec<u8> = pattern(SIZE).iter().map(|byte| byte ^ flip).collect();
        std::fs::write(place.remote.join(folder).join("big.bin"), content).unwrap();
    }
}

/// Verschwand die Teil-Datei von außen und ein anderer Download legt sie neu an, gehört sie ihm.
#[test]
fn a_partial_file_that_vanished_belongs_to_the_next() {
    let place = Place::sftp();
    two_folders(&place);
    let from = |folder: &str| {
        let remote = place.there(&format!("{folder}/big.bin"));
        json!({ "direction": "download", "local": place.local, "remote": remote })
    };
    let bytes = place.halted(&from("one"));
    std::fs::remove_file(place.local.join("big.bin.nexus-part")).unwrap();
    place.halted(&from("two"));
    let trails = place.fixture.directory.join("data").join("trails.json");
    let saved = std::fs::read_to_string(trails).unwrap();
    assert!(!saved.contains("/one/big.bin\":"), "{saved}");
    assert_eq!(place.again(&from("one"), bytes), 0);
    assert!(
        std::fs::read(place.local.join("big.bin")).unwrap()
            == std::fs::read(place.remote.join("one").join("big.bin")).unwrap()
    );
}

/// Derselbe Ordner unter einem anderen Namen: Daran, wie der Pfad geschrieben ist, fällt es nicht auf – am Inhalt schon.
#[cfg(unix)]
#[test]
fn a_partial_file_written_under_another_name_of_its_folder_is_not_continued() {
    let place = Place::sftp();
    two_folders(&place);
    let alias = place.fixture.directory.join("alias");
    std::os::unix::fs::symlink(&place.local, &alias).unwrap();
    let from = |folder: &str, local: &Path| {
        let remote = place.there(&format!("{folder}/big.bin"));
        json!({ "direction": "download", "local": local, "remote": remote })
    };
    let bytes = place.halted(&from("one", &place.local));
    place.halted(&from("two", &alias));
    assert_eq!(place.again(&from("one", &place.local), bytes), 0);
    assert!(
        std::fs::read(place.local.join("big.bin")).unwrap()
            == std::fs::read(place.remote.join("one").join("big.bin")).unwrap(),
        "a file of two versions"
    );
}

/// Ein Server, der an der Frage verstummt oder trennt, gibt seine Dateien trotzdem her: Hängt an der Antwort nichts, scheitert
/// daran nichts – und gefragt wird nur einmal.
#[test]
fn a_server_that_falls_silent_at_the_question_still_gives_its_files() {
    for answer in [MdtmAnswer::Closes, MdtmAnswer::Hangs] {
        let place = Place::ftp(plain_list(false));
        place.mdtm.set(0, answer);
        for name in ["a.bin", "b.bin"] {
            std::fs::write(place.remote.join(name), pattern(2 * MIB)).unwrap();
        }
        for name in ["a.bin", "b.bin"] {
            let request = json!({ "direction": "download", "local": place.local, "remote": place.there(name) });
            let transfer = place.start(&request, None);
            let end = place.finished(transfer);
            assert_eq!(end["state"], "completed", "{answer:?}, {name}: {end}");
            assert!(std::fs::read(place.local.join(name)).unwrap() == pattern(2 * MIB));
        }
        assert!(place.count("MDTM") <= 2, "{answer:?}: {}", place.count("MDTM"));
    }
}

/// Hängt an der Antwort etwas, scheitert der Versuch – und die Teil-Datei bleibt, auch beim nächsten.
#[test]
fn a_server_that_falls_silent_later_costs_nothing() {
    let place = Place::ftp(plain_list(false));
    std::fs::write(place.remote.join("big.bin"), pattern(SIZE)).unwrap();
    aged(&place.remote.join("big.bin"), lately());
    let bytes = place.halted(&place.download());
    let partial = place.local.join("big.bin.nexus-part");
    let left = std::fs::metadata(&partial).unwrap().len();
    place.mdtm.set(0, MdtmAnswer::Closes);
    place.reconnect();
    for _ in 0..2 {
        place.fails(&place.download(), bytes);
        assert_eq!(std::fs::metadata(&partial).map(|left| left.len()).ok(), Some(left));
    }
    place.mdtm.set(0, MdtmAnswer::Answers);
    place.reconnect();
    assert_eq!(place.again(&place.download(), bytes), left);
}

/// Lehnt der Server mittendrin ab, was ihm geschickt wird (die Platte ist voll), bleibt, was er schon hat.
#[test]
fn a_server_that_refuses_to_write_keeps_what_it_has() {
    for relay in [false, true] {
        let place = Place::sftp();
        let other = place.fixture.directory.join("other");
        let _server = place.second(&other);
        let (source, request, partial) = if relay {
            (
                other.join("big.bin"),
                json!({ "direction": "relay", "local": "/", "remote": "/big.bin", "session": 2, "target_session": 1 }),
                place.remote.join("big.bin.nexus-part"),
            )
        } else {
            (
                place.local.join("big.bin"),
                json!({ "direction": "upload", "local": place.local.join("big.bin"), "remote": "/" }),
                place.remote.join("big.bin.nexus-part"),
            )
        };
        std::fs::write(&source, pattern(SIZE)).unwrap();
        aged(&source, lately());
        let bytes = place.halted(&request);
        std::thread::sleep(Duration::from_millis(500));
        let left = std::fs::metadata(&partial).unwrap().len();
        *place.refuses.lock().unwrap() = vec![("write", false)];
        place.fails(&request, bytes);
        // Was schon vorausgeschickt war, lehnt der Server noch ab.
        std::thread::sleep(Duration::from_millis(500));
        assert_eq!(
            std::fs::metadata(&partial).map(|left| left.len()).ok(),
            Some(left),
            "relay {relay}"
        );
        place.refuses.lock().unwrap().clear();
        assert!(place.again(&request, bytes) >= 2 * MIB as u64, "relay {relay}");
        assert!(std::fs::read(place.remote.join("big.bin")).unwrap() == pattern(SIZE));
    }
}

/// Ein Server, der an einer Stelle mitten in der Datei nie weiterschreibt: Beim zweiten Mal in Folge merkt sich der Kern das,
/// und der nächste Versuch schickt die Datei von vorn.
#[test]
fn a_server_that_never_goes_on_gets_the_file_from_the_start() {
    for (kind, longer) in [
        ("ftp upload", false),
        ("ftp upload", true),
        ("ftp folder", false),
        ("ftp relay", false),
        ("ftp relay", true),
        ("sftp upload", false),
        ("sftp upload", true),
        ("sftp relay", false),
        ("sftp relay", true),
    ] {
        let place = if kind.starts_with("ftp") {
            Place::ftp(FtpOptions {
                refuses_restarted_stores: true,
                ..FtpOptions::default()
            })
        } else {
            Place::sftp()
        };
        let other = place.fixture.directory.join("other");
        let _server = place.second(&other);
        let local = place.local.join("up");
        std::fs::create_dir_all(&local).unwrap();
        std::fs::create_dir_all(place.remote.join("up")).unwrap();
        let source = if kind.ends_with("relay") {
            other.join("big.bin")
        } else {
            local.join("big.bin")
        };
        std::fs::write(&source, pattern(SIZE)).unwrap();
        aged(&source, lately());
        let to = place.there("up");
        let request = match kind {
            "ftp relay" | "sftp relay" => {
                json!({ "direction": "relay", "local": to, "remote": "/big.bin", "session": 2, "target_session": 1 })
            }
            "ftp folder" => json!({ "direction": "upload", "local": local, "remote": place.home }),
            _ => json!({ "direction": "upload", "local": source, "remote": to }),
        };
        let bytes = place.halted(&request);
        std::thread::sleep(Duration::from_millis(500));
        let partial = place.remote.join("up").join("big.bin.nexus-part");
        if longer {
            // Nach einem Absturz liegt mehr dort, als die Spur weiß.
            let arrived = std::fs::metadata(&partial).unwrap().len() as usize;
            std::fs::write(&partial, &pattern(SIZE)[..arrived.max(bytes as usize) + 100_000]).unwrap();
        }
        std::thread::sleep(Duration::from_millis(3_800));
        let left = std::fs::metadata(&partial).unwrap().len();
        if kind.starts_with("sftp") {
            *place.refuses.lock().unwrap() = vec![("update", false)];
        }
        for attempt in 1..=2 {
            place.fails(&request, bytes);
            // Bis dahin verliert niemand etwas.
            let now = std::fs::metadata(&partial).map(|left| left.len()).ok();
            assert_eq!(now, Some(left), "{kind}, longer {longer}, attempt {attempt}");
        }
        assert_eq!(place.again(&request, bytes), 0, "{kind}, longer {longer}");
        assert!(
            std::fs::read(place.remote.join("up").join("big.bin")).unwrap() == pattern(SIZE),
            "{kind}, longer {longer}"
        );
    }
}

/// Ging es dazwischen einmal weiter, zählt es wieder von vorn.
#[test]
fn a_refusal_counts_only_in_a_row() {
    let place = Place::sftp();
    let file = place.local.join("big.bin");
    std::fs::write(&file, pattern(SIZE)).unwrap();
    aged(&file, lately());
    let request = json!({ "direction": "upload", "local": file, "remote": "/" });
    let bytes = place.halted(&request);
    for _ in 0..2 {
        *place.refuses.lock().unwrap() = vec![("update", false)];
        place.fails(&request, bytes);
        place.refuses.lock().unwrap().clear();
        // Ein Stück weiter, dann wieder angehalten.
        place.limit(RATE);
        let transfer = place.start(&request, Some(bytes));
        place.fixture.recorder.find("going on", |event| {
            event["event"] == "transfer.state"
                && event["transfer"] == transfer
                && event["bytes"].as_u64().unwrap_or(0)
                    > event["resumed"].as_u64().map_or(u64::MAX, |from| from + 600_000)
        });
        place.fixture.ok(json!({ "op": "transfer.suspend" }));
        assert_eq!(place.finished(transfer)["state"], "failed");
        place.limit(0);
    }
    assert!(place.again(&request, bytes) >= 3 * MIB as u64);
}

/// Ist die Platte voll, sieht es genauso aus – nur lässt sich das fragen. Wie oft es daran scheitert, ist dann gleich.
#[test]
fn a_full_disk_never_costs_what_is_there() {
    for relay in [false, true] {
        let place = Place::sftp();
        let other = place.fixture.directory.join("other");
        let _server = place.second(&other);
        let (source, request) = if relay {
            let request =
                json!({ "direction": "relay", "local": "/", "remote": "/big.bin", "session": 2, "target_session": 1 });
            (other.join("big.bin"), request)
        } else {
            let source = place.local.join("big.bin");
            (
                source.clone(),
                json!({ "direction": "upload", "local": source, "remote": "/" }),
            )
        };
        std::fs::write(&source, pattern(SIZE)).unwrap();
        aged(&source, lately());
        let bytes = place.halted(&request);
        std::thread::sleep(Duration::from_millis(500));
        *place.refuses.lock().unwrap() = vec![("update", false), ("space", false)];
        for _ in 0..4 {
            place.fails(&request, bytes);
        }
        place.refuses.lock().unwrap().clear();
        assert!(place.again(&request, bytes) >= 2 * MIB as u64, "relay {relay}");
    }
}

/// Lässt sich die vollständige Teil-Datei nur nicht umbenennen, beginnt niemand von vorn.
#[test]
fn a_partial_file_that_only_needs_its_name_stays() {
    for relay in [false, true] {
        let place = Place::sftp();
        let other = place.fixture.directory.join("other");
        let _server = place.second(&other);
        let (source, request) = if relay {
            let request =
                json!({ "direction": "relay", "local": "/", "remote": "/big.bin", "session": 2, "target_session": 1 });
            (other.join("big.bin"), request)
        } else {
            let source = place.local.join("big.bin");
            (
                source.clone(),
                json!({ "direction": "upload", "local": source, "remote": "/" }),
            )
        };
        std::fs::write(&source, pattern(SIZE)).unwrap();
        aged(&source, lately());
        let bytes = place.halted(&request);
        std::thread::sleep(Duration::from_millis(500));
        *place.refuses.lock().unwrap() = vec![("rename", false)];
        // Der erste schickt den Rest, zwei finden alles vor: Danach gälte sonst, dass der Server nie weitermacht.
        for _ in 0..3 {
            place.fails(&request, bytes);
        }
        place.refuses.lock().unwrap().clear();
        assert_eq!(place.again(&request, bytes), SIZE as u64, "relay {relay}");
    }
}

/// Kommt bei jedem Versuch etwas an, ehe der Server ablehnt, geht es weiter – auch beim dritten Mal.
#[test]
fn a_server_that_takes_a_little_each_time_is_continued() {
    let place = Place::sftp();
    let file = place.local.join("big.bin");
    std::fs::write(&file, pattern(SIZE)).unwrap();
    aged(&file, lately());
    let request = json!({ "direction": "upload", "local": file, "remote": "/" });
    let bytes = place.halted(&request);
    place.limit(RATE);
    for _ in 0..3 {
        let transfer = place.start(&request, Some(bytes));
        place.fixture.recorder.find("going on", |event| {
            event["event"] == "transfer.state"
                && event["transfer"] == transfer
                && event["bytes"].as_u64().unwrap_or(0)
                    > event["resumed"].as_u64().map_or(u64::MAX, |from| from + 600_000)
        });
        *place.refuses.lock().unwrap() = vec![("write", false)];
        let end = place.finished(transfer);
        assert_eq!(end["state"], "failed", "{end}");
        std::thread::sleep(Duration::from_millis(500));
        place.refuses.lock().unwrap().clear();
    }
    place.limit(0);
    assert!(place.again(&request, bytes) >= 3 * MIB as u64);
}

/// Dasselbe, wo eine vorhandene Datei überschrieben wird – die Platte voll oder nicht.
#[test]
fn an_existing_file_that_is_never_continued_starts_over() {
    for full in [true, false] {
        let place = Place::sftp();
        let file = place.local.join("big.bin");
        std::fs::write(&file, pattern(SIZE)).unwrap();
        std::fs::write(place.remote.join("big.bin"), b"old").unwrap();
        aged(&file, lately());
        let request = json!({ "direction": "upload", "local": file, "remote": "/" });
        let bytes = place.halted(&request);
        std::thread::sleep(Duration::from_millis(500));
        *place.refuses.lock().unwrap() = vec![("update", false), (if full { "space" } else { "-" }, false)];
        for _ in 0..2 {
            place.fails(&request, bytes);
        }
        place.refuses.lock().unwrap().clear();
        assert_eq!(place.again(&request, bytes) > 0, full);
        assert!(std::fs::read(place.remote.join("big.bin")).unwrap() == pattern(SIZE));
    }
}

/// Eine Verbindung, die reißt, sagt nichts über die Stelle.
#[test]
fn a_connection_that_breaks_never_counts_as_a_refusal() {
    let place = Place::sftp();
    let file = place.local.join("big.bin");
    std::fs::write(&file, pattern(SIZE)).unwrap();
    aged(&file, lately());
    let request = json!({ "direction": "upload", "local": file, "remote": "/" });
    let bytes = place.halted(&request);
    std::thread::sleep(Duration::from_millis(500));
    *place.refuses.lock().unwrap() = vec![("update", true)];
    for _ in 0..4 {
        place.fails(&request, bytes);
    }
    place.refuses.lock().unwrap().clear();
    assert!(place.again(&request, bytes) >= 2 * MIB as u64);
}

/// Was nichts ändert, unterbricht die Reihe nicht: Die Verbindung riss, ehe ein Byte geschrieben war.
#[test]
fn a_refusal_is_remembered_across_an_attempt_that_changed_nothing() {
    let place = Place::sftp();
    let file = place.local.join("big.bin");
    std::fs::write(&file, pattern(SIZE)).unwrap();
    aged(&file, lately());
    let request = json!({ "direction": "upload", "local": file, "remote": "/" });
    let bytes = place.halted(&request);
    std::thread::sleep(Duration::from_millis(500));
    for (refused, lost) in [("update", false), ("read", true), ("update", false)] {
        *place.refuses.lock().unwrap() = vec![(refused, lost)];
        place.fails(&request, bytes);
    }
    place.refuses.lock().unwrap().clear();
    assert_eq!(place.again(&request, bytes), 0);
}

/// Eine Teil-Datei ohne ein Byte bleibt am Server nicht liegen.
#[test]
fn an_empty_partial_file_does_not_stay_at_the_server() {
    for relay in [false, true] {
        let place = Place::sftp();
        let other = place.fixture.directory.join("other");
        let _server = place.second(&other);
        let request = if relay {
            std::fs::write(other.join("a.bin"), pattern(MIB)).unwrap();
            json!({ "direction": "relay", "local": "/", "remote": "/a.bin", "session": 2, "target_session": 1 })
        } else {
            std::fs::write(place.local.join("a.bin"), pattern(MIB)).unwrap();
            json!({ "direction": "upload", "local": place.local.join("a.bin"), "remote": "/" })
        };
        *place.refuses.lock().unwrap() = vec![("write", false)];
        place.fails(&request, 1);
        assert!(!place.remote.join("a.bin.nexus-part").exists(), "relay {relay}");
        place.refuses.lock().unwrap().clear();
        assert_eq!(place.again(&request, 1), 0);
        assert!(std::fs::read(place.remote.join("a.bin")).unwrap() == pattern(MIB));
    }
}

/// Steht in einem Ordner neben `X` eine Datei namens `X.nexus-part`, ist das der Name, unter dem `X` unterwegs ist: Sie bleibt
/// aus, und der Benutzer erfährt es.
#[test]
fn a_file_with_the_name_of_a_partial_file_is_left_out_and_named() {
    for kind in ["download", "upload", "relay"] {
        let place = Place::sftp();
        let other = place.fixture.directory.join("other");
        let _server = place.second(&other);
        let (from, to) = match kind {
            "download" => (place.remote.join("set"), place.local.join("set")),
            "upload" => (place.local.join("set"), place.remote.join("set")),
            _ => (place.remote.join("set"), other.join("set")),
        };
        std::fs::create_dir_all(from.join("deep")).unwrap();
        let files = [
            ("big.bin", 3 * MIB),
            ("big.bin.nexus-part", 2 * MIB),
            // Ohne die Datei daneben ist es ein Name wie jeder andere – auch, wenn sie selbst ausbleibt.
            ("alone.nexus-part", 1_000),
            ("big.bin.nexus-part.nexus-part", 2_000),
            ("deep/big.bin.nexus-part", 3_000),
        ];
        for (index, (name, size)) in files.iter().enumerate() {
            let content: Vec<u8> = pattern(*size).iter().map(|byte| byte ^ index as u8).collect();
            std::fs::write(from.join(name), content).unwrap();
        }
        let request = match kind {
            "download" => json!({ "direction": kind, "local": place.local, "remote": "/set" }),
            "upload" => json!({ "direction": kind, "local": place.local.join("set"), "remote": "/" }),
            _ => json!({ "direction": kind, "local": "/", "remote": "/set", "target_session": 2 }),
        };
        let transfer = place.start(&request, None);
        let end = place.finished(transfer);
        assert_eq!(end["state"], "completed", "{kind}: {end}");
        let expected: usize = files
            .iter()
            .filter(|(name, _)| *name != "big.bin.nexus-part")
            .map(|(_, size)| size)
            .sum();
        assert_eq!(
            (&end["total"], &end["files"]),
            (&json!(expected), &json!(4)),
            "{kind}: {end}"
        );
        for (name, _) in files {
            if name == "big.bin.nexus-part" {
                assert!(!to.join(name).exists(), "{kind}");
            } else {
                assert!(
                    std::fs::read(to.join(name)).unwrap() == std::fs::read(from.join(name)).unwrap(),
                    "{kind}: {name}"
                );
            }
        }
        let said = place.fixture.recorder.find("the notice", |event| {
            event["event"] == "core.warning" && event["code"] == "left_out"
        });
        // Beim Upload liegt sie auf diesem Rechner, also mit dessen Trennzeichen.
        let named = match kind {
            "upload" => from.join("big.bin.nexus-part").to_string_lossy().into_owned(),
            _ => "/set/big.bin.nexus-part".to_owned(),
        };
        assert_eq!(said["message"], named, "{kind}");
    }
}

/// Steht im letzten Block vor der Stelle etwas anderes als am Server, geht es nicht weiter.
#[test]
fn a_partial_file_whose_last_block_differs_starts_over() {
    let place = Place::sftp();
    std::fs::write(place.remote.join("big.bin"), pattern(SIZE)).unwrap();
    aged(&place.remote.join("big.bin"), lately());
    let bytes = place.halted(&place.download());
    let partial = place.local.join("big.bin.nexus-part");
    let mut content = std::fs::read(&partial).unwrap();
    let middle = content.len() - 100_000;
    content[middle] ^= 0xff;
    std::fs::write(&partial, content).unwrap();
    assert_eq!(place.again(&place.download(), bytes), 0);
    assert!(std::fs::read(place.local.join("big.bin")).unwrap() == pattern(SIZE));
}

/// Auch über FTP und über Befehle wartet ein Upload, der dasselbe Ziel hat wie einer, der gerade läuft.
#[test]
fn an_upload_to_the_target_of_another_waits_without_sftp_too() {
    for place in [Some(Place::ftp(FtpOptions::default())), Place::shell()] {
        let Some(place) = place else {
            continue;
        };
        let up = |name: &str| {
            let local = place.local.join(name);
            json!({ "direction": "upload", "local": local, "remote": place.home, "name": "x.bin" })
        };
        std::fs::write(place.local.join("one"), vec![b'A'; SIZE]).unwrap();
        std::fs::write(place.local.join("two"), vec![b'B'; 3 * MIB]).unwrap();
        place.limit(RATE);
        let one = place.start(&up("one"), None);
        place.reached(one, MIB);
        // Er kommt nicht ans Ende, bis die Grenze fällt.
        place.limit(1);
        let two = place.start(&up("two"), None);
        let patience = std::time::Instant::now();
        loop {
            let events = place.fixture.recorder.all("transfer.state");
            let mine: Vec<_> = events.iter().filter(|event| event["transfer"] == two).collect();
            let was = |state: &str| mine.iter().any(|event| event["state"] == state);
            if was("running") && mine.last().is_some_and(|event| event["state"] == "queued") {
                break;
            }
            assert!(!was("completed"), "both at once");
            assert!(patience.elapsed() < common::patience(), "{mine:?}");
            std::thread::sleep(Duration::from_millis(5));
        }

        place.limit(0);
        assert_eq!(place.finished(one)["state"], "completed");
        let end = place.finished(two);
        assert!(
            end["message"].as_str().unwrap_or_default().starts_with("exists: "),
            "{end}"
        );
        assert!(std::fs::read(place.remote.join("x.bin")).unwrap() == vec![b'A'; SIZE]);
    }
}
