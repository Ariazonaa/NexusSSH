//! „Zeitstempel erhalten“ mit „gleich groß überspringen“: Was übertragen ist, wird beim nächsten Lauf nicht noch
//! einmal übertragen – auch wo das Ziel die Zeit nicht annimmt oder nur grob nennt. Verglichen wird genau, wo die Zeit
//! in dieser Verbindung nachweislich ankommt und sekundengenau zurückkommt, sonst „nicht älter“.

mod common;

use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use std::time::{Duration, SystemTime};

use common::{Fixture, with_password};
use nexus_core::secrets::{SecretStore, password_key};
use nexus_testserver::{CommandHook, FtpOptions, MdtmAnswer, MdtmPlay, Options, Running, TimeSetting, start_ftp};
use serde_json::{Value, json};
use tokio::runtime::Runtime;

/// So viele Dateien hat der Ordner, der zweimal übertragen wird, jede so groß. Über Befehle kostet jede Datei mehrere
/// davon: dort weniger.
const FILES: u64 = 20;
const FILES_OVER_COMMANDS: u64 = 7;
const SIZE: u64 = 1_000;

struct Place {
    fixture: Fixture,
    /// Der Ordner des Servers, auf diesem Rechner.
    remote: PathBuf,
    /// Derselbe Ordner, wie der Server ihn nennt.
    home: String,
    local: PathBuf,
    profile: String,
    session: std::cell::Cell<u64>,
    next: std::cell::Cell<u64>,
    _runtime: Runtime,
}

impl Place {
    fn over(fixture: Fixture, remote: PathBuf, extra: Value) -> Self {
        std::fs::create_dir_all(&remote).unwrap();
        let local = fixture.directory.join("local").join("site");
        std::fs::create_dir_all(&local).unwrap();
        let profile = fixture.profile(extra);
        fixture.secrets.set(&password_key(&profile), "demo", "geheim").unwrap();
        let mut place = Self {
            fixture,
            remote,
            home: String::new(),
            local,
            profile,
            session: std::cell::Cell::new(0),
            next: std::cell::Cell::new(1),
            _runtime: Runtime::new().unwrap(),
        };
        place.home = place.connect();
        place
    }

    fn ftp(mfmt: TimeSetting, plain_list: bool) -> Self {
        Self::ftp_like(FtpOptions {
            mfmt,
            plain_list,
            ..FtpOptions::default()
        })
    }

    fn ftp_like(options: FtpOptions) -> Self {
        let fixture = Fixture::new(Options::default());
        let remote = fixture.directory.join("remote");
        std::fs::create_dir_all(&remote).unwrap();
        let runtime = Runtime::new().unwrap();
        let address = runtime
            .block_on(start_ftp(FtpOptions {
                login: ("demo".to_owned(), "geheim".to_owned()),
                root: remote.clone(),
                dated_list: true,
                ..options
            }))
            .unwrap();
        let extra = json!({ "port": address.port(), "protocol": "ftp", "ftp_tls": "none" });
        Self {
            _runtime: runtime,
            ..Self::over(fixture, remote, extra)
        }
    }

    fn sftp(times: TimeSetting) -> Self {
        let fixture = Fixture::with(|directory| Options {
            sftp_root: Some(directory.join("remote")),
            times,
            ..with_password()
        });
        let remote = fixture.directory.join("remote");
        Self::over(fixture, remote, json!({}))
    }

    /// Ohne SFTP, über Befehle – auf einem Server in dieser Zeitzone. `None`, wenn dieser Rechner kein `sh` hat.
    fn shell(zone: &str) -> Option<Self> {
        if !nexus_testserver::has_shell() {
            eprintln!("no sh on this machine – skipped");
            return None;
        }

        let fixture = Fixture::with(|directory| {
            std::fs::create_dir_all(directory.join("remote")).unwrap();
            Options {
                sftp_root: None,
                real_shell: Some(directory.join("remote")),
                zone: Some(zone.to_owned()),
                command_log: Some(directory.join("commands.log")),
                ..with_password()
            }
        });
        let remote = fixture.directory.join("remote");
        Some(Self::over(fixture, remote, json!({})))
    }

    /// Eine neue Verbindung – was die alte gemessen hat, weiß sie nicht. Liefert das Verzeichnis des Kontos.
    fn connect(&self) -> String {
        if self.session.get() > 0 {
            self.fixture
                .ok(json!({ "op": "session.close", "session": self.session.get() }));
        }

        let session = self.session.get() + 1;
        self.session.set(session);
        self.fixture.ok(
            json!({ "op": "session.open", "session": session, "profile_id": self.profile, "cols": 80, "rows": 24 }),
        );
        if session == 1 && self.fixture.directory.join("remote").exists() && !self.is_ftp() {
            self.fixture.trust_host_key();
        }

        let connected = self.fixture.recorder.find("connected", |event| {
            event["event"] == "session.state"
                && event["session"] == session
                && matches!(event["state"].as_str(), Some("connected" | "closed"))
        });
        connected["home"].as_str().expect("files").to_owned()
    }

    fn is_ftp(&self) -> bool {
        let profiles = self.fixture.ok(json!({ "op": "profiles.list" }));
        profiles["profiles"]
            .as_array()
            .unwrap()
            .iter()
            .any(|profile| profile["id"] == json!(self.profile) && profile["protocol"] == "ftp")
    }

    /// Überträgt und liefert, wie viele Dateien dabei wirklich über die Leitung gingen.
    fn transfer(&self, direction: &str, local: &Path, remote: &str, extra: Value) -> u64 {
        let number = self.next.get();
        self.next.set(number + 1);
        let mut request = json!({
            "op": "transfer.start", "session": self.session.get(), "transfer": number, "direction": direction,
            "local": local, "remote": remote,
        });
        request
            .as_object_mut()
            .unwrap()
            .extend(extra.as_object().unwrap().clone());
        self.fixture.ok(request);
        let end = self.fixture.recorder.find_within(
            common::patience().max(Duration::from_secs(120)),
            "the end of the transfer",
            |event| {
                event["event"] == "transfer.state"
                    && event["transfer"] == number
                    && matches!(event["state"].as_str(), Some("completed" | "failed" | "cancelled"))
            },
        );
        assert_eq!(end["state"], "completed", "{end}");
        (end["total"].as_u64().unwrap() - end["resumed"].as_u64().unwrap_or(0)) / SIZE
    }

    /// Ein Lauf, wie die App ihn mit dem Schalter und „gleich groß überspringen“ startet.
    fn up(&self) -> u64 {
        let options = json!({ "keep": "same", "preserve": true });
        self.transfer("upload", &self.local, &self.home, options)
    }

    fn down(&self, into: &Path) -> u64 {
        let options = json!({ "keep": "same", "preserve": true });
        self.transfer("download", into, &self.there(""), options)
    }

    /// Ein zweiter Server mit SFTP, als Ziel – in dieser Sitzung.
    fn second(&self, session: u64, root: &Path, times: TimeSetting) -> Running {
        let server = self.fixture.another_server(
            2,
            Options {
                sftp_root: Some(root.to_path_buf()),
                times,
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
            .ok(json!({ "op": "session.open", "session": session, "profile_id": target, "cols": 80, "rows": 24 }));
        self.fixture.trust_host_key();
        self.fixture.recorder.find("connected", |event| {
            event["event"] == "session.state" && event["session"] == session && event["state"] == "connected"
        });
        server
    }

    /// Der Pfad einer Datei des Ordners, wie der Server ihn nennt.
    fn there(&self, name: &str) -> String {
        let folder = format!("{}/site", self.home.trim_end_matches('/'));
        if name.is_empty() {
            folder
        } else {
            format!("{folder}/{name}")
        }
    }

    /// Die Dateien, die der Abgleich sieht, mit dem, was er über ihre Zeit erfährt.
    fn tree(&self, exact_times: bool) -> Vec<Value> {
        let number = 9_000 + self.next.get();
        self.next.set(self.next.get() + 1);
        self.fixture.ok(json!({
            "op": "sftp.tree", "session": self.session.get(), "request": number, "path": self.there(""),
            "exact_times": exact_times,
        }));
        let result = self.fixture.recorder.find("sftp.result", |event| {
            event["event"] == "sftp.result" && event["request"] == number
        });
        let tree = result["tree"].as_array().unwrap_or_else(|| panic!("{result}"));
        tree.iter()
            .filter(|entry| entry["directory"] == false)
            .cloned()
            .collect()
    }
}

fn now() -> u64 {
    SystemTime::now()
        .duration_since(SystemTime::UNIX_EPOCH)
        .unwrap()
        .as_secs()
}

fn aged(path: &Path, seconds: u64) {
    std::fs::File::options()
        .write(true)
        .open(path)
        .unwrap()
        .set_modified(SystemTime::UNIX_EPOCH + Duration::from_secs(seconds))
        .unwrap();
}

/// Zwanzig gleich große Dateien von ein paar Minuten bis zu mehreren Jahren, alle mit „krummen“ Sekunden.
fn fill(folder: &Path, files: u64) {
    for index in 0..files {
        let path = folder.join(format!("{index:02}.txt"));
        std::fs::write(&path, "x".repeat(SIZE as usize)).unwrap();
        // 10 Minuten, 40 Minuten, 2 Stunden, … bis gut acht Jahre.
        let step = (index * FILES / files) as i32;
        let age = (600.0 * 1.85_f64.powi(step)).min(260_000_000.0) as u64 + 37 * index;
        aged(&path, now() - age);
    }
}

fn second_runs(place: &Place) -> (u64, u64, u64) {
    runs_of(place, FILES)
}

fn runs_of(place: &Place, files: u64) -> (u64, u64, u64) {
    fill(&place.local, files);
    let first = place.up();
    let second = place.up();
    place.connect();
    (first, second, place.up())
}

/// Ein Server, der die Zeit annimmt und sekundengenau nennt: Verglichen wird genau, auch in einer neuen Verbindung.
/// Was am Ziel später geändert wurde, ist nicht dasselbe.
#[test]
fn a_server_that_keeps_the_time_is_compared_exactly() {
    for place in [Place::sftp(TimeSetting::Sets), Place::ftp(TimeSetting::Sets, false)] {
        assert_eq!(second_runs(&place), (FILES, 0, 0));

        aged(&place.remote.join("site").join("03.txt"), now() - 60);
        place.connect();
        assert_eq!(place.up(), 1);
        assert_eq!(place.up(), 0);

        // Auch der Abgleich erfährt, dass er genau vergleichen darf.
        for entry in place.tree(true) {
            assert_eq!(
                (&entry["grain"], &entry["unkept"], &entry["unkept_here"]),
                (&Value::Null, &Value::Null, &Value::Null),
                "{entry}"
            );
        }
    }
}

/// FTP ohne `MFMT` (vsftpd, IIS): Der Server sagt es selbst, also gilt von Anfang an „nicht älter“. Was hier neuer
/// ist, geht trotzdem.
#[test]
fn ftp_without_mfmt_transfers_nothing_twice() {
    for (plain_list, silent_feat) in [(false, false), (true, false), (true, true)] {
        let place = Place::ftp_like(FtpOptions {
            mfmt: TimeSetting::Unknown,
            plain_list,
            silent_feat,
            ..FtpOptions::default()
        });
        assert_eq!(second_runs(&place), (FILES, 0, 0), "plain_list {plain_list}");
        assert!(
            place
                .tree(true)
                .iter()
                .all(|entry| entry["unkept"] == true && entry["grain"].is_u64() == plain_list),
            "plain_list {plain_list}: {:?}",
            place.tree(true)
        );

        aged(&place.local.join("05.txt"), now() + 120);
        assert_eq!(place.up(), 1, "plain_list {plain_list}");
        // Die lokale Datei liegt in der Zukunft und bleibt damit neuer als jede Kopie: wie ohne den Schalter.
        aged(&place.local.join("05.txt"), now() - 600);
        assert_eq!(place.up(), 0, "plain_list {plain_list}");
    }
}

/// `MFMT` gibt es, aber die Liste nennt alte Dateien nur auf den Tag und junge auf die Minute: Die erhaltene Zeit
/// sieht dann älter aus, als sie ist – um höchstens so viel, wie die Liste weglässt.
#[test]
fn a_listing_without_seconds_is_not_taken_for_an_older_file() {
    // `MLSD` steht in `FEAT` und wird abgelehnt, oder es steht gar nicht erst dort.
    for silent_feat in [false, true] {
        named_roughly(&Place::ftp_like(FtpOptions {
            plain_list: true,
            silent_feat,
            ..FtpOptions::default()
        }));
    }
}

fn named_roughly(place: &Place) {
    assert_eq!(second_runs(place), (FILES, 0, 0));
    assert!(
        place
            .tree(true)
            .iter()
            .all(|entry| entry["unkept"].is_null() && matches!(entry["grain"].as_u64(), Some(60 | 86_400))),
        "{:?}",
        place.tree(true)
    );
    // Ohne die Frage danach ist die Auskunft dieselbe wie immer.
    assert!(place.tree(false).iter().all(|entry| entry["grain"].is_null()));

    // Zwei Minuten später gespeichert: Das ist neuer, auch für eine Liste auf die Minute.
    let young = place.local.join("01.txt");
    let modified = std::fs::metadata(&young).unwrap().modified().unwrap();
    let modified = modified.duration_since(SystemTime::UNIX_EPOCH).unwrap().as_secs();
    aged(&young, modified + 120);
    assert_eq!(place.up(), 1);
}

/// Der Server verspricht es und tut es nicht: Das zeigt die erste Datei jeder Verbindung, und nur sie geht noch einmal.
#[test]
fn a_server_that_does_not_do_what_it_promises_is_found_out_by_one_file() {
    let places = [
        Place::sftp(TimeSetting::Unknown),
        Place::sftp(TimeSetting::Refuses),
        Place::sftp(TimeSetting::Ignores),
        Place::ftp(TimeSetting::Refuses, false),
        Place::ftp(TimeSetting::Ignores, false),
    ];
    for (index, place) in places.iter().enumerate() {
        assert_eq!(second_runs(place), (FILES, 0, 1), "server {index}");
        assert_eq!(place.up(), 0, "server {index}");
        // Und der Abgleich weiß es jetzt auch.
        assert!(
            place.tree(true).iter().all(|entry| entry["unkept"] == true),
            "server {index}: {:?}",
            place.tree(true)
        );
    }
}

/// Ohne SFTP: Die Zeit geht mit `touch` hinauf, und `ls -l` nennt sie nur grob – auch auf einem Server, dessen Uhr in
/// einer anderen Zeitzone steht.
#[test]
fn without_sftp_nothing_is_transferred_twice() {
    for zone in ["UTC0", "EST5", "JST-9"] {
        let Some(place) = Place::shell(zone) else {
            return;
        };
        let files = FILES_OVER_COMMANDS;
        assert_eq!(runs_of(&place, files), (files, 0, 0), "{zone}");
        assert!(
            place
                .tree(true)
                .iter()
                .all(|entry| entry["unkept"].is_null() && matches!(entry["grain"].as_u64(), Some(60 | 86_400))),
            "{zone}: {:?}",
            place.tree(true)
        );

        // Herunter: Die Zeit, die hier gesetzt wird, ist die der Liste.
        let into = place.fixture.directory.join("down");
        std::fs::create_dir_all(&into).unwrap();
        assert_eq!(place.down(&into), files, "{zone}");
        assert_eq!(place.down(&into), 0, "{zone}");
    }
}

/// Ohne den Schalter fragt der Kern `ls` wie immer – die Uhr des Servers, nicht UTC.
#[test]
fn without_the_switch_the_shell_lists_as_before() {
    let Some(place) = Place::shell("EST5") else {
        return;
    };
    fill(&place.local, FILES_OVER_COMMANDS);
    let options = json!({ "keep": "same" });
    place.transfer("upload", &place.local, &place.home, options.clone());
    place.transfer("upload", &place.local, &place.home, options);
    place.tree(false);
    place.transfer("upload", &place.local, &place.home, json!({ "keep": "newer" }));
    let into = place.fixture.directory.join("down");
    std::fs::create_dir_all(&into).unwrap();
    for keep in ["same", "newer"] {
        place.transfer("download", &into, &place.there(""), json!({ "keep": keep }));
    }
    let log = std::fs::read_to_string(place.fixture.directory.join("commands.log")).unwrap();
    assert!(log.contains("LC_ALL=C ls"), "{log}");
    assert!(!log.contains("TZ=UTC0 ls"), "{log}");
}

/// Herunter zählt, wie genau die Liste des Servers ist: Mit Sekunden (`MLSD`) genau, auch ohne `MFMT`; ohne sie
/// „nicht älter“ – sonst ginge eine Datei noch einmal, sobald die Liste sie nur noch auf den Tag nennt.
#[test]
fn a_download_is_compared_as_exactly_as_the_listing_is() {
    for plain_list in [false, true] {
        let place = Place::ftp(TimeSetting::Unknown, plain_list);
        let site = place.remote.join("site");
        std::fs::create_dir_all(&site).unwrap();
        fill(&site, FILES);
        let into = place.fixture.directory.join("down");
        std::fs::create_dir_all(&into).unwrap();
        assert_eq!(place.down(&into), FILES, "plain_list {plain_list}");
        assert_eq!(place.down(&into), 0, "plain_list {plain_list}");
        place.connect();
        assert_eq!(place.down(&into), 0, "plain_list {plain_list}");

        // Hier später geändert: nur, wer Sekunden kennt, sieht es.
        aged(&into.join("site").join("04.txt"), now() - 30);
        assert_eq!(place.down(&into), u64::from(!plain_list), "plain_list {plain_list}");
    }
}

/// Von Server zu Server zählt das Ziel: Nimmt es die Zeit nicht an, gilt „nicht älter“.
#[test]
fn between_two_servers_the_target_decides() {
    for (times, third) in [(TimeSetting::Sets, 1), (TimeSetting::Ignores, 0)] {
        let place = Place::sftp(TimeSetting::Sets);
        let site = place.remote.join("site");
        std::fs::create_dir_all(&site).unwrap();
        fill(&site, FILES);
        let root = place.fixture.directory.join("other");
        std::fs::create_dir_all(&root).unwrap();
        let _server = place.second(50, &root, times);
        let relay = || {
            let options = json!({ "keep": "same", "preserve": true, "target_session": 50 });
            place.transfer("relay", Path::new("/"), &place.there(""), options)
        };
        assert_eq!((relay(), relay()), (FILES, 0), "{times:?}");
        aged(&root.join("site").join("02.txt"), now() - 30);
        assert_eq!(relay(), third, "{times:?}");
    }
}

/// „Nur Neueres“ und der Fall ohne Schalter vergleichen wie immer, was auch immer gemessen ist.
#[test]
fn the_other_rules_do_not_change() {
    let place = Place::ftp(TimeSetting::Sets, false);
    fill(&place.local, FILES);
    place.up();
    aged(&place.remote.join("site").join("06.txt"), now() - 30);
    for options in [json!({ "keep": "newer", "preserve": true }), json!({ "keep": "same" })] {
        assert_eq!(
            place.transfer("upload", &place.local, &place.home, options.clone()),
            0,
            "{options}"
        );
    }
}

/// Was am Server zwei Stunden später geändert wurde, sieht jede Regel – „nur Neueres“ herunter, das danach folgende
/// „gleich groß“ und beides von Server zu Server –, gleich, in welcher Zeitzone der Server steht: Die Zeit, mit der
/// verglichen wird, ist dieselbe, die gesetzt wurde.
#[test]
fn a_change_two_hours_later_is_seen_in_every_time_zone() {
    for zone in ["EST5", "JST-9"] {
        for relay in [false, true] {
            let Some(place) = Place::shell(zone) else {
                return;
            };
            let site = place.remote.join("site");
            std::fs::create_dir_all(&site).unwrap();
            let there = site.join("a.txt");
            let start = now() / 60 * 60 - 20 * 3_600;
            let change = |hours: u64| {
                std::fs::write(&there, "x".repeat(SIZE as usize)).unwrap();
                aged(&there, start + hours * 3_600);
            };
            let into = place.fixture.directory.join("into");
            std::fs::create_dir_all(&into).unwrap();
            let server = relay.then(|| place.second(50, &into, TimeSetting::Sets));
            let run = |keep: Option<&str>| {
                let mut options = json!({ "preserve": true });
                if let Some(keep) = keep {
                    options["keep"] = json!(keep);
                }
                if server.is_some() {
                    options["target_session"] = json!(50);
                    place.transfer("relay", Path::new("/"), &place.there(""), options)
                } else {
                    place.transfer("download", &into, &place.there(""), options)
                }
            };

            change(0);
            assert_eq!(run(None), 1, "{zone}, relay {relay}");
            assert_eq!(run(Some("newer")), 0, "{zone}, relay {relay}");
            change(2);
            assert_eq!(run(Some("newer")), 1, "{zone}, relay {relay}: newer");
            change(4);
            assert_eq!(run(Some("same")), 1, "{zone}, relay {relay}: same after newer");
            change(6);
            assert_eq!(run(Some("newer")), 1, "{zone}, relay {relay}: newer after same");
            assert_eq!(run(Some("newer")), 0, "{zone}, relay {relay}");
        }
    }
}

/// In welcher Zeitzone die Liste gelesen wird, bestimmt der Transfer, der sie liest – nicht einer, der daneben läuft.
#[test]
fn a_transfer_that_keeps_times_does_not_change_the_lists_of_the_others() {
    let Some(place) = Place::shell("EST5") else {
        return;
    };
    fill(&place.local, FILES_OVER_COMMANDS);
    let other = place.remote.join("other");
    std::fs::create_dir_all(&other).unwrap();
    std::fs::write(other.join("a.txt"), "x").unwrap();
    // Langsam genug, dass die Liste sicher mitten hinein fällt.
    place
        .fixture
        .ok(json!({ "op": "transfer.limit", "bytes_per_second": 700 }));
    place.fixture.ok(json!({
        "op": "transfer.start", "session": place.session.get(), "transfer": 700, "direction": "upload",
        "local": place.local, "remote": place.home, "keep": "same", "preserve": true,
    }));
    place.fixture.recorder.find("the transfer runs", |event| {
        event["event"] == "transfer.state" && event["transfer"] == 700 && event["state"] == "running"
    });
    let path = format!("{}/other", place.home.trim_end_matches('/'));
    place.fixture.ok(json!({
        "op": "sftp.list", "session": place.session.get(), "request": 7_000, "path": path,
    }));
    place.fixture.recorder.find("the list", |event| {
        event["event"] == "sftp.result" && event["request"] == 7_000
    });
    let ended =
        place.fixture.recorder.everything().iter().any(|event| {
            event["event"] == "transfer.state" && event["transfer"] == 700 && event["state"] == "completed"
        });
    assert!(!ended, "der Transfer war schon fertig, der Test sagt nichts");
    place
        .fixture
        .ok(json!({ "op": "transfer.limit", "bytes_per_second": 0 }));
    place.fixture.recorder.find("the end", |event| {
        event["event"] == "transfer.state" && event["transfer"] == 700 && event["state"] == "completed"
    });

    let log = std::fs::read_to_string(place.fixture.directory.join("commands.log")).unwrap();
    let lists: Vec<&str> = log
        .lines()
        .filter(|line| line.contains("-lan") && line.contains("/other/"))
        .collect();
    assert!(
        !lists.is_empty() && lists.iter().all(|line| !line.contains("TZ=UTC0")),
        "{lists:?}"
    );
    assert!(log.contains("TZ=UTC0 ls"), "{log}");
}

/// Eine Antwort, die nichts über die Zeit sagt: Die Datei ist inzwischen weg. Der Server nimmt Zeiten trotzdem an.
#[test]
fn a_file_that_is_gone_says_nothing_about_times() {
    for place in [
        Place::sftp(TimeSetting::Vanishes),
        Place::ftp(TimeSetting::Vanishes, false),
    ] {
        let site = place.remote.join("site");
        std::fs::create_dir_all(&site).unwrap();
        std::fs::write(site.join("there.txt"), "x").unwrap();
        fill(&place.local, 2);
        assert_eq!(place.up(), 2);
        let tree = place.tree(true);
        assert!(tree.len() == 1 && tree[0]["unkept"].is_null(), "{tree:?}");
    }
}

/// Ein Server, dessen `MLSD` keine Zeit nennt: Die Bibliothek macht daraus 1970. Sie kommt also nicht genau zurück, und
/// das stellt der Blick zurück fest.
#[test]
fn a_listing_without_times_is_no_proof_that_they_arrive() {
    let place = Place::ftp_like(FtpOptions {
        undated_mlsd: true,
        ..FtpOptions::default()
    });
    fill(&place.local, 3);
    assert_eq!(place.up(), 3);
    for entry in place.tree(true) {
        assert_eq!(
            (&entry["modified"], &entry["unkept"]),
            (&json!(0), &json!(true)),
            "{entry}"
        );
    }
}

/// Der Spielraum einer groben Liste gilt nicht für eine Datei, deren Zeit der Kern nie gesetzt hat: Dort ist die
/// genannte Minute die der Übertragung, und was hier danach gespeichert wurde, ist neuer.
#[test]
fn a_file_whose_time_was_never_set_gets_no_tolerance() {
    for place in [
        Some(Place::ftp_like(FtpOptions {
            plain_list: true,
            silent_feat: true,
            ..FtpOptions::default()
        })),
        Place::shell("EST5"),
    ]
    .into_iter()
    .flatten()
    {
        let minute = now() / 60 * 60 - 600;
        let (here, there) = (place.local.join("a.txt"), place.remote.join("site").join("a.txt"));
        std::fs::create_dir_all(place.remote.join("site")).unwrap();
        std::fs::write(&here, "x".repeat(SIZE as usize)).unwrap();
        // Gemerkt wird, sobald in dieser Verbindung jemand nach erhaltenen Zeiten fragt (Abgleich) oder welche erhält
        // (Transfer) – vorher braucht es niemand.
        if place.is_ftp() {
            place.tree(true);
        } else {
            let options = json!({ "preserve": true, "name": "asks.txt" });
            place.transfer("upload", &here, &place.home, options);
        }
        place.transfer("upload", &place.local, &place.home, json!({}));
        aged(&there, minute + 5);
        aged(&here, minute + 50);
        assert!(place.tree(true).iter().all(|entry| entry["unkept"] == true));
        assert_eq!(place.up(), 1);
        // Jetzt ist sie gesetzt, und die Liste nennt dieselbe Minute.
        assert!(place.tree(true).iter().all(|entry| entry["unkept"].is_null()));
        assert_eq!(place.up(), 0);
        // Zwei Sekunden in der nächsten Minute sind mehr als Rundung.
        aged(&here, minute + 63);
        assert_eq!(place.up(), 1);
    }
}

/// „Nur Neueres“ hinauf (und von Server zu Server zu einem Ziel ohne SFTP) mit dem Schalter: Verglichen wird mit der Zeit,
/// die gesetzt wurde – in derselben Zeitzone und so genau, wie die Liste sie nennt. Was unverändert ist, geht nicht, was
/// zwei Stunden später geändert wurde, geht.
#[test]
fn only_newer_to_a_shell_compares_with_the_time_that_was_set() {
    for zone in ["EST5", "JST-9"] {
        for relay in [false, true] {
            let Some(place) = Place::shell(zone) else {
                return;
            };
            let from = place.fixture.directory.join("from");
            let source = if relay { from.join("site") } else { place.local.clone() };
            std::fs::create_dir_all(&source).unwrap();
            let _server = relay.then(|| place.second(50, &from, TimeSetting::Sets));
            let start = now() / 60 * 60 - 20 * 3_600 + 37;
            let change = |hours: u64| {
                std::fs::write(source.join("a.txt"), "x".repeat(SIZE as usize)).unwrap();
                aged(&source.join("a.txt"), start + hours * 3_600);
            };
            let run = |keep: Option<&str>| {
                let mut options = json!({ "preserve": true });
                if let Some(keep) = keep {
                    options["keep"] = json!(keep);
                }
                if !relay {
                    return place.transfer("upload", &place.local, &place.home, options);
                }
                let target = place.session.replace(50);
                options["target_session"] = json!(target);
                let count = place.transfer("relay", Path::new(&place.home), "/site", options);
                place.session.set(target);
                count
            };

            change(0);
            assert_eq!(run(None), 1, "{zone}, relay {relay}");
            assert_eq!(run(Some("newer")), 0, "{zone}, relay {relay}: unchanged");
            place.connect();
            assert_eq!(
                run(Some("newer")),
                0,
                "{zone}, relay {relay}: unchanged, new connection"
            );
            change(2);
            assert_eq!(run(Some("newer")), 1, "{zone}, relay {relay}: two hours later");
            assert_eq!(run(Some("newer")), 0, "{zone}, relay {relay}: and once only");
            change(4);
            assert_eq!(run(Some("same")), 1, "{zone}, relay {relay}: same after newer");
            assert_eq!(run(Some("newer")), 0, "{zone}, relay {relay}: newer after same");
        }
    }
}

/// Ohne den Schalter vergleicht „nur Neueres“ wie immer: mit dem, was `ls` in der Zeitzone des Servers nennt. Die Zahlen
/// sind die des Stands, in dem es den genauen Vergleich noch nicht gab.
#[test]
fn only_newer_without_the_switch_stays_as_it_was() {
    for (zone, later) in [("EST5", 1), ("JST-9", 0)] {
        let Some(place) = Place::shell(zone) else {
            return;
        };
        let file = place.local.join("a.txt");
        std::fs::write(&file, "x".repeat(SIZE as usize)).unwrap();
        aged(&file, now() - 20 * 3_600);
        let run = |options: Value| place.transfer("upload", &place.local, &place.home, options);
        assert_eq!(run(json!({})), 1, "{zone}");
        assert_eq!(run(json!({ "keep": "newer" })), 0, "{zone}: unchanged");
        aged(&file, now() + 2 * 3_600);
        assert_eq!(run(json!({ "keep": "newer" })), later, "{zone}: two hours later");
    }
}

/// Nennt der Server keine Zeit, steht sie als 1970 da. Eine heruntergeladene Datei behält dann die Zeit der Übertragung, und
/// verglichen wird wie ohne den Schalter: „gleich groß“ überträgt nur bei anderer Größe, „nur Neueres“ nie.
#[test]
fn a_time_the_server_does_not_name_is_never_set_or_compared() {
    let undated = || {
        Place::ftp_like(FtpOptions {
            undated_mlsd: true,
            ..FtpOptions::default()
        })
    };
    for (name, place) in [("ftp", undated()), ("sftp", Place::sftp(TimeSetting::Sets))] {
        let site = place.remote.join("site");
        std::fs::create_dir_all(&site).unwrap();
        let write = |size: u64| {
            std::fs::write(site.join("a.txt"), "x".repeat((size * SIZE) as usize)).unwrap();
            aged(&site.join("a.txt"), 0);
        };
        let seen: Vec<Vec<u64>> = [true, false]
            .into_iter()
            .map(|preserve| {
                write(1);
                let into = place.fixture.directory.join(format!("into-{preserve}"));
                std::fs::create_dir_all(&into).unwrap();
                let run = |keep: &str| {
                    let options = json!({ "keep": keep, "preserve": preserve });
                    place.transfer("download", &into, &place.there(""), options)
                };
                let first = run("same");
                let here = std::fs::metadata(into.join("site").join("a.txt")).unwrap();
                let here = here.modified().unwrap().duration_since(SystemTime::UNIX_EPOCH).unwrap();
                assert!(now() - here.as_secs() < 300, "{name}, preserve {preserve}: {here:?}");
                let again = [run("same"), run("newer")];
                write(1);
                let changed = [run("same"), run("newer")];
                write(2);
                // In dieser Reihenfolge: „nur Neueres“ sieht auf die Größe nicht, „gleich groß“ holt sie.
                let larger = [run("newer"), run("same")];
                [vec![first], again.to_vec(), changed.to_vec(), larger.to_vec()].concat()
            })
            .collect();
        assert_eq!(seen[0], [1, 0, 0, 0, 0, 0, 2], "{name}");
        assert_eq!(seen[0], seen[1], "{name}: mit und ohne Schalter");
        let tree = place.tree(true);
        assert!(
            tree.iter().all(|entry| entry["unkept_here"] == true),
            "{name}: {tree:?}"
        );
    }

    // Von Server zu Server ebenso: Das Ziel trägt die Zeit der Übertragung, und es bleibt beim ersten Mal.
    let place = undated();
    let site = place.remote.join("site");
    std::fs::create_dir_all(&site).unwrap();
    std::fs::write(site.join("a.txt"), "x".repeat(SIZE as usize)).unwrap();
    let root = place.fixture.directory.join("other");
    std::fs::create_dir_all(&root).unwrap();
    let _server = place.second(50, &root, TimeSetting::Sets);
    let run = |keep: &str| {
        let options = json!({ "keep": keep, "preserve": true, "target_session": 50 });
        place.transfer("relay", Path::new("/"), &place.there(""), options)
    };
    assert_eq!((run("same"), run("same"), run("newer")), (1, 0, 0));
    let there = std::fs::metadata(root.join("site").join("a.txt"))
        .unwrap()
        .modified()
        .unwrap();
    assert!(there.elapsed().unwrap_or_default().as_secs() < 300, "{there:?}");
}

/// Gemischte Besitzer: Die Zeit der eigenen Dateien kommt an, die der fremden lehnt der Server ab. Auch eine Ablehnung,
/// nachdem schon eine Zeit ankam, zählt – sonst gingen die fremden bei jedem Lauf noch einmal.
#[test]
fn a_refusal_counts_even_after_a_time_has_arrived() {
    for (name, place) in [
        ("sftp", Place::sftp(TimeSetting::RefusesForeign)),
        ("ftp", Place::ftp(TimeSetting::RefusesForeign, false)),
    ] {
        fill(&place.local, 3);
        assert_eq!(place.up(), 3, "{name}");
        assert!(place.tree(true).iter().all(|entry| entry["unkept"].is_null()), "{name}");
        for index in 0..3 {
            let foreign = place.local.join(format!("foreign-{index}.txt"));
            std::fs::write(&foreign, "x".repeat(SIZE as usize)).unwrap();
            aged(&foreign, now() - 86_400);
        }
        assert_eq!(place.up(), 3, "{name}");
        assert_eq!(place.up(), 0, "{name}: the second run");
        assert!(place.tree(true).iter().all(|entry| entry["unkept"] == true), "{name}");

        // Eine neue Verbindung kennt nur das Versprechen: Eine Datei zeigt, dass es nicht gilt.
        place.connect();
        assert_eq!(place.up(), 1, "{name}: a new connection");
        assert_eq!(place.up(), 0, "{name}: and once only");
        // Kam zuerst eine Zeit an, sind es die, die gerade zugleich laufen.
        place.connect();
        aged(&place.local.join("00.txt"), now() - 30);
        let (first, second) = (place.up(), place.up());
        assert!((1..=4).contains(&first) && second == 0, "{name}: {first}, {second}");
    }
}

/// Während ein Transfer über die Shell Zeiten erhält, warten die Befehle des Dateibrowsers so lange wie seine: Sie laufen
/// in einer anderen Sitzung, aber über dieselbe Leitung.
#[test]
fn the_file_browser_is_as_patient_as_the_transfer_beside_it() {
    let Some(place) = Place::shell("UTC0") else {
        return;
    };
    // Je Block (256 KiB) wartet die Bremse höchstens fünf Sekunden: Vier davon sind länger als der langsame Befehl.
    std::fs::write(place.local.join("large.bin"), vec![b'x'; 1024 * 1024]).unwrap();
    std::fs::create_dir_all(place.remote.join("crawling")).unwrap();
    place
        .fixture
        .ok(json!({ "op": "transfer.limit", "bytes_per_second": 1_000 }));
    place.fixture.ok(json!({
        "op": "transfer.start", "session": place.session.get(), "transfer": 800, "direction": "upload",
        "local": place.local, "remote": place.home, "preserve": true,
    }));
    place.fixture.recorder.find("the transfer runs", |event| {
        event["event"] == "transfer.state" && event["transfer"] == 800 && event["state"] == "running"
    });
    let path = format!("{}/crawling", place.home.trim_end_matches('/'));
    place.fixture.ok(json!({
        "op": "sftp.list", "session": place.session.get(), "request": 8_000, "path": path,
    }));
    let listed = place.fixture.recorder.find("the list", |event| {
        event["event"] == "sftp.result" && event["request"] == 8_000
    });
    let ended =
        place.fixture.recorder.everything().iter().any(|event| {
            event["event"] == "transfer.state" && event["transfer"] == 800 && event["state"] == "completed"
        });
    assert!(!ended, "der Transfer war schon fertig, der Test sagt nichts");
    assert_eq!(listed["ok"], true, "{listed}");
    place
        .fixture
        .ok(json!({ "op": "transfer.limit", "bytes_per_second": 0 }));
    place.fixture.recorder.find("the end", |event| {
        event["event"] == "transfer.state" && event["transfer"] == 800 && event["state"] == "completed"
    });
}

/// Wie genau eine Liste die Zeiten nennt, sagt sie dazu: Wer wissen will, ob sich eine Datei geändert hat (der Editor),
/// darf sich auf eine grobe nicht verlassen.
#[test]
fn a_listing_says_how_exact_its_times_are() {
    let grains = |place: &Place| {
        std::fs::write(place.remote.join("young.txt"), "x").unwrap();
        std::fs::write(place.remote.join("old.txt"), "x").unwrap();
        std::fs::create_dir_all(place.remote.join("folder")).unwrap();
        aged(&place.remote.join("old.txt"), now() - 400 * 86_400);
        let number = 9_000 + place.next.get();
        place.next.set(place.next.get() + 1);
        place.fixture.ok(json!({
            "op": "sftp.list", "session": place.session.get(), "request": number, "path": place.home,
        }));
        let result = place.fixture.recorder.find("sftp.result", |event| {
            event["event"] == "sftp.result" && event["request"] == number
        });
        let mut grains: Vec<_> = result["entries"]
            .as_array()
            .unwrap_or_else(|| panic!("{result}"))
            .iter()
            .filter(|entry| ["young.txt", "old.txt", "folder"].contains(&entry["name"].as_str().unwrap()))
            .map(|entry| (entry["name"].as_str().unwrap().to_owned(), entry["grain"].as_u64()))
            .collect();
        grains.sort();
        let grain = |index: usize| grains.get(index).map(|(_, grain)| *grain);
        (grain(0).unwrap(), grain(1).unwrap(), grain(2).unwrap())
    };
    let exact = (None, None, None);
    let rough = (None, Some(86_400), Some(60));
    assert_eq!(grains(&Place::sftp(TimeSetting::Sets)), exact);
    assert_eq!(grains(&Place::ftp(TimeSetting::Sets, false)), exact);
    assert_eq!(grains(&Place::ftp(TimeSetting::Unknown, true)), rough);
    if let Some(place) = Place::shell("UTC0") {
        assert_eq!(grains(&place), rough);
    }
}

/// Ein FTP-Server, der nur `LIST` kennt und die Zeiten in dieser Zone nennt – und was ihm befohlen wird.
fn zoned(zone: i64, options: FtpOptions) -> (Place, Arc<Mutex<Vec<String>>>) {
    let commands = Arc::new(Mutex::new(Vec::new()));
    let place = Place::ftp_like(FtpOptions {
        plain_list: true,
        silent_feat: true,
        list_zone: zone,
        commands: Some(Arc::clone(&commands)),
        ..options
    });
    (place, commands)
}

/// Wie oft dem Server das befohlen wurde, seit zuletzt jemand fragte.
fn counted(commands: &Mutex<Vec<String>>, verb: &str) -> usize {
    let mut commands = commands.lock().unwrap();
    let count = commands.iter().filter(|command| *command == verb).count();
    commands.clear();
    count
}

fn seconds_of(path: &Path) -> u64 {
    let modified = std::fs::metadata(path).unwrap().modified().unwrap();
    modified.duration_since(SystemTime::UNIX_EPOCH).unwrap().as_secs()
}

const EAST: i64 = 5 * 3_600 + 1_800;
const WEST: i64 = -5 * 3_600;
const ZONES: [i64; 3] = [0, EAST, WEST];
/// Mit beiden Regeln für Vorhandenes.
const CASES: [(i64, &str); 5] = [
    (0, "same"),
    (EAST, "same"),
    (WEST, "same"),
    (EAST, "newer"),
    (WEST, "newer"),
];

/// Vor zwei Tagen und ein paar Stunden, mit krummen Sekunden.
fn recently() -> u64 {
    (now() - 180_000) / 60 * 60 + 17
}

/// Herunter: Gesetzt wird die Zeit in UTC, gleich in welcher Zone der Server auflistet; der zweite Lauf überträgt nichts,
/// und was sich dort danach geändert hat, geht.
#[test]
fn a_download_over_a_plain_listing_sets_and_compares_the_time_in_utc() {
    for (zone, keep) in CASES {
        let (place, _) = zoned(zone, FtpOptions::default());
        let site = place.remote.join("site");
        std::fs::create_dir_all(&site).unwrap();
        let file = site.join("a.txt");
        std::fs::write(&file, "x".repeat(SIZE as usize)).unwrap();
        let then = recently();
        aged(&file, then);
        let options = json!({ "keep": keep, "preserve": true });
        let down = || {
            // Eine gemerkte Liste gilt drei Sekunden: Jeder Lauf hat seine eigene Verbindung.
            place.connect();
            place.transfer("download", &place.local, &place.there(""), options.clone())
        };
        assert_eq!(down(), 1);
        let arrived = place.local.join("site").join("a.txt");
        assert_eq!(seconds_of(&arrived), then / 60 * 60, "zone {zone}, {keep}");
        assert_eq!(down(), 0, "zone {zone}, {keep}: unchanged");
        for later in [3_600, 6 * 3_600] {
            aged(&file, then + later);
            assert_eq!(down(), 1, "zone {zone}, {keep}: {later} s later");
            assert_eq!(down(), 0, "zone {zone}, {keep}: {later} s later, unchanged");
        }
    }
}

/// Hinauf, wo `MFMT` die Zeit setzt und nur `LIST` sie nennt: Östlich von UTC ginge eine Änderung der nächsten Stunden
/// verloren, westlich ginge jede Datei bei jedem Lauf noch einmal.
#[test]
fn an_upload_over_a_plain_listing_compares_the_time_in_utc() {
    for (zone, keep) in CASES {
        let (place, _) = zoned(zone, FtpOptions::default());
        let file = place.local.join("a.txt");
        std::fs::write(&file, "x".repeat(SIZE as usize)).unwrap();
        let then = recently();
        aged(&file, then);
        let options = json!({ "keep": keep, "preserve": true });
        let up = || {
            place.connect();
            place.transfer("upload", &place.local, &place.home, options.clone())
        };
        assert_eq!(up(), 1);
        assert_eq!(up(), 0, "zone {zone}, {keep}: unchanged");
        for later in [3_600, 6 * 3_600] {
            aged(&file, then + later);
            assert_eq!(up(), 1, "zone {zone}, {keep}: {later} s later");
            assert_eq!(up(), 0, "zone {zone}, {keep}: {later} s later, unchanged");
        }
    }
}

/// Von Server zu Server gilt es für die Quelle wie für das Ziel.
#[test]
fn between_two_servers_a_plain_listing_is_read_in_utc() {
    for zone in ZONES {
        let (place, _) = zoned(zone, FtpOptions::default());
        let other = place.fixture.directory.join("other");
        std::fs::create_dir_all(&other).unwrap();
        let _server = place.second(2, &other, TimeSetting::Sets);
        for (here, there, source, target) in [(&place.remote, &other, 1, 2), (&other, &place.remote, 2, 1)] {
            let name = format!("from-{source}.txt");
            std::fs::write(here.join(&name), "x".repeat(SIZE as usize)).unwrap();
            let then = recently();
            aged(&here.join(&name), then);
            let pass = || {
                std::thread::sleep(Duration::from_millis(3_800));
                place.transfer(
                    "relay",
                    Path::new("/"),
                    &format!("/{name}"),
                    json!({ "session": source, "target_session": target, "keep": "same", "preserve": true }),
                )
            };
            assert_eq!(pass(), 1);
            let apart = seconds_of(&there.join(&name)).abs_diff(then);
            assert!(apart < 60, "zone {zone}, from {source}: {apart} s apart");
            assert_eq!(pass(), 0, "zone {zone}, from {source}: unchanged");
            aged(&here.join(&name), then + 3_600);
            assert_eq!(pass(), 1, "zone {zone}, from {source}: an hour later");
        }
    }
}

/// Dasselbe mit einem Ordner.
#[test]
fn between_two_servers_a_plain_listing_of_a_folder_is_read_in_utc() {
    let (place, _) = zoned(EAST, FtpOptions::default());
    let other = place.fixture.directory.join("other");
    std::fs::create_dir_all(&other).unwrap();
    let _server = place.second(2, &other, TimeSetting::Sets);
    std::fs::create_dir_all(place.remote.join("set")).unwrap();
    let then = recently();
    for index in 0..3 {
        let path = place.remote.join("set").join(format!("{index}.txt"));
        std::fs::write(&path, "x".repeat(SIZE as usize)).unwrap();
        aged(&path, then + index * 600);
    }
    let pass = || {
        place.transfer(
            "relay",
            Path::new("/"),
            "/set",
            json!({ "session": 1, "target_session": 2, "keep": "same", "preserve": true }),
        )
    };
    assert_eq!(pass(), 3);
    for index in 0..3 {
        let arrived = seconds_of(&other.join("set").join(format!("{index}.txt")));
        assert_eq!(arrived, (then + index * 600) / 60 * 60);
    }
    assert_eq!(pass(), 0);
}

/// Der Abgleich bekommt die Zeiten in UTC, wer nicht danach fragt, die der Liste.
#[test]
fn the_tree_of_a_folder_sync_is_in_utc() {
    let (place, commands) = zoned(7_200, FtpOptions::default());
    let site = place.remote.join("site");
    std::fs::create_dir_all(site.join("deep")).unwrap();
    let then = recently();
    for name in ["a.txt", "b.txt", "deep/c.txt"] {
        std::fs::write(site.join(name), "x").unwrap();
        aged(&site.join(name), then);
    }
    assert!(
        place
            .tree(false)
            .iter()
            .all(|entry| entry["modified"] == (then + 7_200) / 60 * 60 && entry["grain"].is_null())
    );
    assert_eq!(counted(&commands, "MDTM"), 0);
    assert!(
        place
            .tree(true)
            .iter()
            .all(|entry| entry["modified"] == then / 60 * 60 && entry["grain"] == 60),
        "{:?}",
        place.tree(true)
    );
    // Drei Dateien aus derselben Minute: Für die dritte gilt, worin zwei übereinstimmen.
    assert_eq!(counted(&commands, "MDTM"), 2);
}

/// Was es kostet: je Verbindung eine Handvoll Fragen, gleich wie viele Dateien der Ordner hat – und nichts ohne den
/// Schalter, mit `MLSD` oder wo es `MDTM` nicht gibt.
#[test]
fn reading_the_listing_in_utc_costs_a_handful_of_commands() {
    const MANY: u64 = 500;
    const SOME: u64 = 40;
    let fill = |place: &Place, files: u64| {
        let site = place.remote.join("site");
        std::fs::create_dir_all(&site).unwrap();
        for index in 0..files {
            let path = site.join(format!("{index:03}.txt"));
            std::fs::write(&path, "x".repeat(SIZE as usize)).unwrap();
            // Über fünf Monate verteilt.
            aged(&path, now() - 7_200 - index * 26_000);
        }
    };
    let (place, commands) = zoned(7_200, FtpOptions::default());
    fill(&place, MANY);
    counted(&commands, "MDTM");
    let into = place.fixture.directory.join("down");
    std::fs::create_dir_all(&into).unwrap();
    assert_eq!(place.down(&into), MANY);
    let first = counted(&commands, "MDTM");
    assert_eq!(place.down(&into), 0);
    let second = counted(&commands, "MDTM");
    place.connect();
    assert_eq!(place.down(&into), 0);
    let third = counted(&commands, "MDTM");
    place.connect();
    assert_eq!(place.tree(true).len() as u64, MANY);
    let tree = counted(&commands, "MDTM");
    println!("MDTM for 500 files: download {first}, again {second}, new connection {third}, folder sync {tree}");
    assert!(first <= 17 && second == 0 && third <= 17 && tree <= 17);

    // Hinauf in denselben Ordner: gleich viele Dateien, die es dort schon gibt.
    place.connect();
    std::fs::remove_dir_all(&place.local).unwrap();
    std::fs::create_dir_all(&place.local).unwrap();
    for index in 0..MANY {
        let name = format!("{index:03}.txt");
        std::fs::copy(place.remote.join("site").join(&name), place.local.join(&name)).unwrap();
        aged(
            &place.local.join(&name),
            seconds_of(&place.remote.join("site").join(&name)),
        );
    }
    counted(&commands, "MDTM");
    assert_eq!(place.up(), 0);
    let up = counted(&commands, "MDTM");
    println!("MDTM for 500 files: upload {up}");
    assert!(up <= 17, "{up}");

    // Ohne den Schalter keine.
    assert_eq!(
        place.transfer("upload", &place.local, &place.home, json!({ "keep": "same" })),
        0
    );
    assert_eq!(counted(&commands, "MDTM"), 0);

    for options in [
        FtpOptions {
            no_mdtm: true,
            ..FtpOptions::default()
        },
        FtpOptions {
            plain_list: false,
            silent_feat: false,
            ..FtpOptions::default()
        },
    ] {
        let commands = Arc::new(Mutex::new(Vec::new()));
        let place = Place::ftp_like(FtpOptions {
            plain_list: options.no_mdtm,
            silent_feat: options.no_mdtm,
            commands: Some(Arc::clone(&commands)),
            ..options
        });
        fill(&place, SOME);
        let into = place.fixture.directory.join("down");
        std::fs::create_dir_all(&into).unwrap();
        assert_eq!(place.down(&into), SOME);
        assert_eq!(place.down(&into), 0);
        assert_eq!(counted(&commands, "MDTM"), 0);
    }
}

/// `FEAT` verspricht `MDTM`, und der Server lehnt es immer ab: Nach ein paar Dateien fragt niemand mehr.
#[test]
fn a_server_that_never_answers_mdtm_is_not_asked_for_every_file() {
    let (place, commands) = zoned(
        7_200,
        FtpOptions {
            refuses_mdtm: true,
            ..FtpOptions::default()
        },
    );
    let site = place.remote.join("site");
    std::fs::create_dir_all(&site).unwrap();
    for index in 0..30 {
        let path = site.join(format!("{index:02}.txt"));
        std::fs::write(&path, "x".repeat(SIZE as usize)).unwrap();
        aged(&path, now() - 7_200 - index * 400_000);
    }
    assert_eq!(place.down(&place.local), 30);
    assert_eq!(counted(&commands, "MDTM"), 8);
    // Was keine Zeit bekam, trägt die der Übertragung und ist damit nicht älter.
    assert_eq!(place.down(&place.local), 0);
    assert_eq!(counted(&commands, "MDTM"), 0);
}

/// Was über ein halbes Jahr alt ist, nennt `LIST` nur mit dem Tag: Danach wird nicht gefragt, und dabei bleibt es.
#[test]
fn a_time_named_to_the_day_costs_no_question() {
    let (place, commands) = zoned(EAST, FtpOptions::default());
    let site = place.remote.join("site");
    std::fs::create_dir_all(&site).unwrap();
    let day = (now() - 400 * 86_400) / 86_400 * 86_400;
    for (name, time) in [("a.txt", day + 7_200), ("b.txt", day + 9_200)] {
        std::fs::write(site.join(name), "x".repeat(SIZE as usize)).unwrap();
        aged(&site.join(name), time);
    }
    assert_eq!(place.down(&place.local), 2);
    assert_eq!(seconds_of(&place.local.join("site").join("a.txt")), day);
    assert_eq!(place.down(&place.local), 0);
    assert_eq!(counted(&commands, "MDTM"), 0);
}

/// Wo es kein `MDTM` gibt, bleibt es bei der Zeit der Liste, gesetzt wie verglichen.
#[test]
fn without_mdtm_the_time_of_the_listing_stays() {
    let (place, _) = zoned(
        7_200,
        FtpOptions {
            no_mdtm: true,
            ..FtpOptions::default()
        },
    );
    let site = place.remote.join("site");
    std::fs::create_dir_all(&site).unwrap();
    std::fs::write(site.join("a.txt"), "x".repeat(SIZE as usize)).unwrap();
    let then = recently();
    aged(&site.join("a.txt"), then);
    assert_eq!(place.down(&place.local), 1);
    assert_eq!(
        seconds_of(&place.local.join("site").join("a.txt")),
        (then + 7_200) / 60 * 60
    );
    assert_eq!(place.down(&place.local), 0);
}

/// Kopieren am Server ohne Befehle: Die Kopie bekommt die Zeit der Quelle – oder keine, wenn der Server sie nicht nennt.
#[test]
fn a_copy_on_the_server_gets_the_true_time_or_none() {
    let copied = |place: &Place, from: &str, to: &str| {
        let number = 9_000 + place.next.get();
        place.next.set(place.next.get() + 1);
        let home = place.home.trim_end_matches('/');
        place.fixture.ok(json!({
            "op": "sftp.copy", "session": place.session.get(), "request": number,
            "pairs": [{ "from": format!("{home}/{from}"), "to": format!("{home}/{to}") }],
        }));
        let result = place.fixture.recorder.find("sftp.result", |event| {
            event["event"] == "sftp.result" && event["request"] == number
        });
        assert_eq!(result["ok"], true, "{result}");
    };
    let then = recently();
    let file = |place: &Place| {
        std::fs::write(place.remote.join("a.txt"), "x").unwrap();
        aged(&place.remote.join("a.txt"), then);
    };

    // `LIST` in einer anderen Zone: Die Datei selbst weiß es, auf die Sekunde.
    for zone in ZONES {
        let (place, _) = zoned(zone, FtpOptions::default());
        file(&place);
        copied(&place, "a.txt", "b.txt");
        assert_eq!(seconds_of(&place.remote.join("b.txt")), then, "zone {zone}");
    }

    // `MLSD` ohne Zeiten: mit `MDTM` die wahre, ohne keine – nie 1970.
    for no_mdtm in [false, true] {
        let place = Place::ftp_like(FtpOptions {
            undated_mlsd: true,
            no_mdtm,
            ..FtpOptions::default()
        });
        file(&place);
        copied(&place, "a.txt", "b.txt");
        let copy = seconds_of(&place.remote.join("b.txt"));
        if no_mdtm {
            assert!(now() - copy < 600, "{copy}");
        } else {
            assert_eq!(copy, then);
        }
    }

    // Ein Ordner: Nach ihm lässt sich nicht fragen, gesetzt wird nur die Zeit der Datei darin. Nimmt der Server keine
    // Zeiten an, kostet es keinen Befehl.
    for (mfmt, set) in [(TimeSetting::Sets, 1), (TimeSetting::Unknown, 0)] {
        let (place, commands) = zoned(
            7_200,
            FtpOptions {
                mfmt,
                ..FtpOptions::default()
            },
        );
        std::fs::create_dir_all(place.remote.join("folder")).unwrap();
        std::fs::write(place.remote.join("folder").join("a.txt"), "x").unwrap();
        counted(&commands, "MFMT");
        copied(&place, "folder", "copy");
        assert_eq!(counted(&commands, "MFMT"), set, "{mfmt:?}");
    }

    // Wie bisher: MLSD mit Zeiten, ohne einen Befehl mehr.
    let commands = Arc::new(Mutex::new(Vec::new()));
    let place = Place::ftp_like(FtpOptions {
        commands: Some(Arc::clone(&commands)),
        ..FtpOptions::default()
    });
    file(&place);
    copied(&place, "a.txt", "b.txt");
    assert_eq!(seconds_of(&place.remote.join("b.txt")), then);
    assert_eq!(counted(&commands, "MDTM"), 0);
}

/// Hat der Server einmal richtig geantwortet, gilt nie mehr die Zeit seiner Liste, auch wenn er danach nicht mehr mag: In
/// einem Ordner stünden sonst zwei Uhren nebeneinander.
#[test]
fn a_server_that_stops_answering_does_not_switch_clocks_in_the_middle_of_a_folder() {
    for then in [MdtmAnswer::Unknown, MdtmAnswer::Refuses] {
        let mdtm = MdtmPlay::default();
        let (place, _) = zoned(
            EAST,
            FtpOptions {
                mdtm: mdtm.clone(),
                ..FtpOptions::default()
            },
        );
        let site = place.remote.join("site");
        std::fs::create_dir_all(&site).unwrap();
        let time = |index: u64| now() - 100_000 - index * 400_000;
        let mut times = Vec::new();
        for index in 0..30 {
            let path = site.join(format!("{index:02}.txt"));
            std::fs::write(&path, "x".repeat(SIZE as usize)).unwrap();
            times.push(time(index));
            aged(&path, times[index as usize]);
        }
        mdtm.set(2, then);
        let started = now();
        assert_eq!(place.down(&place.local), 30);
        for (index, exact) in times.iter().enumerate() {
            let arrived = seconds_of(&place.local.join("site").join(format!("{index:02}.txt")));
            assert!(
                arrived == exact / 60 * 60 || arrived + 2 >= started,
                "{then:?}, file {index}: {arrived}, not {exact}"
            );
        }
    }
}

/// Das Umrechnen hört auf einen Abbruch.
#[test]
fn reading_the_listing_in_utc_can_be_cancelled() {
    let mdtm = MdtmPlay::default();
    let (place, commands) = zoned(
        EAST,
        FtpOptions {
            mdtm: mdtm.clone(),
            ..FtpOptions::default()
        },
    );
    let site = place.remote.join("site");
    std::fs::create_dir_all(&site).unwrap();
    for index in 0..60 {
        let path = site.join(format!("{index:02}.txt"));
        std::fs::write(&path, "x".repeat(SIZE as usize)).unwrap();
        aged(&path, now() - 7_200 - index * 216_000);
    }
    mdtm.set(0, MdtmAnswer::Slowly);
    place.fixture.ok(json!({
        "op": "transfer.start", "session": place.session.get(), "transfer": 900, "direction": "download",
        "local": place.local, "remote": place.there(""), "preserve": true,
    }));
    let patience = std::time::Instant::now();
    while commands.lock().unwrap().iter().filter(|verb| *verb == "MDTM").count() < 2 {
        assert!(patience.elapsed() < Duration::from_secs(30));
        std::thread::sleep(Duration::from_millis(10));
    }
    place.fixture.ok(json!({ "op": "transfer.cancel", "transfer": 900 }));
    place.fixture.recorder.find("the end of the transfer", |event| {
        event["event"] == "transfer.state" && event["transfer"] == 900 && event["state"] == "cancelled"
    });
    let asked = counted(&commands, "MDTM");
    assert!(asked <= 4, "{asked} questions");
}

/// Bleibt `MDTM` ohne Antwort, endet auch das: Antwortete der Server vorher, scheitert der Transfer; tat er es nie, gilt
/// seine Liste, wie überall, wo es `MDTM` nicht gibt – und gefragt wird dann nicht mehr.
#[test]
fn a_question_without_an_answer_ends() {
    for (answered, answer) in [
        (0, MdtmAnswer::Hangs),
        (0, MdtmAnswer::Closes),
        (1, MdtmAnswer::Hangs),
        (1, MdtmAnswer::Closes),
    ] {
        let (mdtm, then) = (MdtmPlay::default(), recently());
        let (place, commands) = zoned(
            EAST,
            FtpOptions {
                mdtm: mdtm.clone(),
                ..FtpOptions::default()
            },
        );
        let site = place.remote.join("site");
        std::fs::create_dir_all(&site).unwrap();
        for index in 0..5 {
            let path = site.join(format!("{index}.txt"));
            std::fs::write(&path, "x").unwrap();
            aged(&path, then - index * 600_000);
        }
        mdtm.set(answered, answer);
        place.fixture.ok(json!({
            "op": "transfer.start", "session": place.session.get(), "transfer": 901, "direction": "download",
            "local": place.local, "remote": place.there(""), "preserve": true,
        }));
        let end = place
            .fixture
            .recorder
            .find_within(Duration::from_secs(60), "the end of the transfer", |event| {
                event["event"] == "transfer.state"
                    && event["transfer"] == 901
                    && matches!(event["state"].as_str(), Some("completed" | "failed" | "cancelled"))
            });
        let expected = if answered == 0 { "completed" } else { "failed" };
        assert_eq!(end["state"], expected, "{answer:?} after {answered}: {end}");
        let asked = counted(&commands, "MDTM");
        assert!(asked <= answered + 2, "{answer:?} after {answered}: {asked}");
        if answered == 0 {
            let arrived = seconds_of(&place.local.join("site").join("0.txt"));
            assert_eq!(arrived, then.saturating_add_signed(EAST) / 60 * 60);
        }
    }
}

/// „Nur Neueres“ überschreibt nie, was neuer ist, auch wo `MDTM` für eine Datei nichts sagt: Dann gilt die Zeit der Liste,
/// wie ohne `MDTM`. „Gleich groß“ überträgt dort.
#[test]
fn only_newer_never_overwrites_newer_where_mdtm_is_silent() {
    for keep in ["newer", "same"] {
        for up in [true, false] {
            let mdtm = MdtmPlay::default();
            let (place, _) = zoned(
                EAST,
                FtpOptions {
                    mdtm: mdtm.clone(),
                    ..FtpOptions::default()
                },
            );
            let (source, target) = if up {
                (place.local.clone(), place.remote.join("site"))
            } else {
                (place.remote.join("site"), place.local.join("site"))
            };
            std::fs::create_dir_all(&source).unwrap();
            std::fs::create_dir_all(&target).unwrap();
            // Die Zeiten liegen weit genug auseinander, dass die Zone nichts ändert; zwei Dateien, damit die eine antwortet
            // und die andere nicht.
            for index in 0..4u64 {
                let name = format!("{index}.txt");
                std::fs::write(source.join(&name), "old").unwrap();
                std::fs::write(target.join(&name), "new").unwrap();
                aged(&source.join(&name), recently() - 4_000_000 * (index + 1));
                aged(&target.join(&name), recently() - index * 3_000_000);
            }
            mdtm.set(1, MdtmAnswer::Refuses);
            place.connect();
            let options = json!({ "keep": keep, "preserve": true });
            let bytes = if up {
                place.transfer("upload", &place.local, &place.home, options)
            } else {
                place.transfer("download", &place.local, &place.there(""), options)
            };
            let _ = bytes;
            let kept = (0..4)
                .filter(|index| std::fs::read(target.join(format!("{index}.txt"))).unwrap() == b"new")
                .count();
            if keep == "newer" {
                assert_eq!(kept, 4, "up {up}");
            } else {
                assert!(kept < 4, "up {up}");
            }
        }
    }
}

/// Steht eine Liste in einer Zone, die niemand nennt, und lässt sich nicht fragen, bekommt eine Kopie keine Zeit und der
/// Abgleich erfährt es.
#[test]
fn without_mdtm_nobody_sets_a_time_of_an_unknown_zone() {
    let (place, _) = zoned(
        EAST,
        FtpOptions {
            no_mdtm: true,
            ..FtpOptions::default()
        },
    );
    let site = place.remote.join("site");
    std::fs::create_dir_all(&site).unwrap();
    std::fs::write(site.join("a.txt"), "x").unwrap();
    aged(&site.join("a.txt"), recently());
    assert!(place.tree(true).iter().all(|entry| entry["zone_unknown"] == true));
    assert!(place.tree(false).iter().all(|entry| entry["zone_unknown"].is_null()));

    place.fixture.ok(json!({
        "op": "sftp.copy", "session": place.session.get(), "request": 9_900,
        "pairs": [{ "from": place.there("a.txt"), "to": place.there("b.txt") }],
    }));
    place.fixture.recorder.find("sftp.result", |event| {
        event["event"] == "sftp.result" && event["request"] == 9_900 && event["ok"] == true
    });
    assert!(now() - seconds_of(&site.join("b.txt")) < 600);

    let (asked, _) = zoned(EAST, FtpOptions::default());
    std::fs::create_dir_all(asked.remote.join("site")).unwrap();
    std::fs::write(asked.remote.join("site").join("a.txt"), "x").unwrap();
    assert!(asked.tree(true).iter().all(|entry| entry["zone_unknown"].is_null()));
}

/// Ändert sich die Quelle, während sie kopiert wird, ist die Kopie nicht jünger als ihr Inhalt.
#[test]
fn the_time_of_a_copy_is_from_before_the_copying() {
    let source: Arc<Mutex<Option<PathBuf>>> = Arc::default();
    let (changing, then) = (Arc::clone(&source), recently());
    let hook: CommandHook = Arc::new(move |verb: &str| {
        if verb == "RETR"
            && let Some(path) = changing.lock().unwrap().take()
        {
            aged(&path, then + 600);
        }
    });
    let (place, _) = zoned(
        EAST,
        FtpOptions {
            on_command: Some(hook),
            ..FtpOptions::default()
        },
    );
    let file = place.remote.join("a.txt");
    std::fs::write(&file, "x").unwrap();
    aged(&file, then);
    *source.lock().unwrap() = Some(file.clone());
    place.fixture.ok(json!({
        "op": "sftp.copy", "session": place.session.get(), "request": 9_901,
        "pairs": [{ "from": "/a.txt", "to": "/b.txt" }],
    }));
    place.fixture.recorder.find("sftp.result", |event| {
        event["event"] == "sftp.result" && event["request"] == 9_901 && event["ok"] == true
    });
    assert_eq!(seconds_of(&file), then + 600);
    assert_eq!(seconds_of(&place.remote.join("b.txt")), then);
}

/// Ein Tag aus `LIST` ist für einen Ordner keine bestätigte UTC-Zeit.
#[test]
fn a_folder_with_only_a_date_in_list_gets_no_mfmt() {
    let (place, commands) = zoned(EAST, FtpOptions::default());
    let folder = place.remote.join("folder");
    std::fs::create_dir_all(&folder).unwrap();
    std::fs::write(folder.join("a.txt"), "x").unwrap();
    let then = recently();
    aged(&folder.join("a.txt"), then);
    let mut directory = std::fs::OpenOptions::new();
    directory.read(true);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{FILE_FLAG_BACKUP_SEMANTICS, FILE_WRITE_ATTRIBUTES};
        directory
            .access_mode(FILE_WRITE_ATTRIBUTES)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS);
    }
    directory
        .open(&folder)
        .unwrap()
        .set_modified(SystemTime::UNIX_EPOCH + Duration::from_secs(then - 400 * 86_400))
        .unwrap();

    place.fixture.ok(json!({
        "op": "sftp.copy", "session": place.session.get(), "request": 9_902,
        "pairs": [{ "from": "/folder", "to": "/copy" }],
    }));
    let result = place.fixture.recorder.find("sftp.result", |event| {
        event["event"] == "sftp.result" && event["request"] == 9_902
    });
    assert_eq!(result["ok"], true, "{result}");
    assert_eq!(counted(&commands, "MFMT"), 1);
    assert_eq!(seconds_of(&place.remote.join("copy/a.txt")), then);
}
