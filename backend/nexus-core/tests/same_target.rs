//! Zwei Transfers mit demselben Ziel: Zu keiner Zeit schreiben beide in dieselbe Teil-Datei oder unter denselben Namen. Der
//! zweite wartet, bis der erste zu Ende ist – und was der in der Zwischenzeit hinterlassen hat, überschreibt er nur, wenn
//! es aus derselben Quelle stammt.

mod common;

use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use common::{Fixture, with_password};
use nexus_core::secrets::{SecretStore, password_key};
use nexus_testserver::{FtpOptions, Gate, OpenHook, Options, Running, start_ftp};
use serde_json::{Value, json};

const MIB: usize = 1024 * 1024;

/// Der erste Transfer ist so groß und steht bei [`HELD`] still.
const SIZE: usize = 8 * MIB;
const HELD: u64 = 4 * MIB as u64;

/// Der zweite ist kürzer: So fällt auf, wenn er zwischendurch fertig wird.
const SHORT: usize = 3 * MIB;

struct Place {
    fixture: Fixture,
    remote: PathBuf,
    /// Der Ordner des zweiten Servers (Sitzung 3).
    other: PathBuf,
    local: PathBuf,
    gate: Gate,
    /// Was beim Öffnen einer Datei zum Lesen geschieht.
    #[cfg_attr(not(target_os = "linux"), allow(dead_code))]
    opening: Arc<Mutex<Option<OpenHook>>>,
    /// Was die Server ablehnen.
    refuses: Arc<Mutex<Vec<(&'static str, bool)>>>,
    /// Wonach die Server mit `stat` und `lstat` gefragt wurden.
    looked_at: Arc<Mutex<Vec<String>>>,
    profile: String,
    next: AtomicU64,
    second: Running,
}

impl Place {
    /// Zwei Verbindungen zum selben Server (Sitzungen 1 und 2) und zwei zu einem anderen (3 und 5). Wer vor der Sperre steht,
    /// hält den ganzen Kanal an; der zweite Transfer läuft deshalb über eine andere Verbindung.
    fn new() -> Self {
        Self::with(|_| {})
    }

    /// Wie [`Place::new`], mit Servern, an denen `tune` etwas geändert hat.
    fn with(tune: impl Fn(&mut Options)) -> Self {
        let gate = Gate::default();
        let opening: Arc<Mutex<Option<OpenHook>>> = Arc::default();
        let refuses: Arc<Mutex<Vec<(&'static str, bool)>>> = Arc::default();
        let looked_at: Arc<Mutex<Vec<String>>> = Arc::default();
        let options = |root: PathBuf| {
            std::fs::create_dir_all(&root).unwrap();
            let mut options = Options {
                sftp_root: Some(root),
                gate: gate.clone(),
                refuses: Arc::clone(&refuses),
                looked_at: Arc::clone(&looked_at),
                on_open: Some(Arc::new({
                    let hooks = Arc::clone(&opening);
                    move |path: &Path| {
                        let hook = hooks.lock().unwrap().clone();
                        if let Some(hook) = hook {
                            hook(path);
                        }
                    }
                })),
                ..with_password()
            };
            tune(&mut options);
            options
        };
        let fixture = Fixture::with(|directory| options(directory.join("remote")));
        let (remote, other) = (fixture.directory.join("remote"), fixture.directory.join("other"));
        let local = fixture.directory.join("local");
        std::fs::create_dir_all(&local).unwrap();
        let second = fixture.another_server(2, options(other.clone()));
        let profile = fixture.profile(json!({}));
        let place = Self {
            next: AtomicU64::new(1),
            remote,
            other,
            local,
            gate,
            opening,
            refuses,
            looked_at,
            profile,
            fixture,
            second,
        };
        place.connect(1, &place.profile, true);
        place.connect(2, &place.profile, false);
        let port = place.second.address.port();
        let target = place.fixture.profile(json!({ "name": "other", "port": port }));
        place.connect(3, &target, true);
        place.connect(5, &target, false);
        place
    }

    fn connect(&self, session: u64, profile: &str, unknown: bool) {
        self.connect_as("demo", session, profile, unknown);
    }

    fn connect_as(&self, user: &str, session: u64, profile: &str, unknown: bool) {
        self.fixture
            .secrets
            .set(&password_key(profile), user, "geheim")
            .unwrap();
        self.fixture
            .ok(json!({ "op": "session.open", "session": session, "profile_id": profile, "cols": 80, "rows": 24 }));
        if unknown {
            self.fixture.trust_host_key();
        }
        self.fixture.recorder.find("connected", |event| {
            event["event"] == "session.state" && event["session"] == session && event["state"] == "connected"
        });
    }

    fn start(&self, request: &Value) -> u64 {
        let number = self.next.fetch_add(1, Ordering::Relaxed);
        let mut request = request.clone();
        request["op"] = json!("transfer.start");
        request["transfer"] = json!(number);
        if request["session"].is_null() {
            request["session"] = json!(1);
        }
        self.fixture.ok(request);
        number
    }

    fn states(&self, transfer: u64) -> Vec<String> {
        let events = self.fixture.recorder.all("transfer.state");
        let mine = events.iter().filter(|event| event["transfer"] == transfer);
        mine.map(|event| event["state"].as_str().unwrap().to_owned()).collect()
    }

    /// Ob die Zeile sagt, dass der Transfer wartet – nachdem er schon an der Reihe gewesen war.
    fn waits(&self, transfer: u64) -> bool {
        let states = self.states(transfer);
        states.last().is_some_and(|state| state == "queued") && states.iter().any(|state| state == "running")
    }

    fn ended(&self, transfer: u64) -> bool {
        let states = self.states(transfer);
        let last = states.last().map_or("", String::as_str);
        matches!(last, "completed" | "failed" | "cancelled")
    }

    fn until(&self, what: &str, holds: impl Fn() -> bool) {
        let patience = Instant::now();
        while !holds() {
            assert!(patience.elapsed() < common::patience(), "never: {what}");
            std::thread::sleep(Duration::from_millis(5));
        }
    }

    /// Beginnt einen Transfer und wartet, bis er vor der Sperre steht.
    fn held(&self, request: &Value, gate: &str) -> u64 {
        self.gate.close(gate, HELD);
        let transfer = self.start(request);
        self.until("the transfer is in the middle", || self.gate.holds(gate));
        transfer
    }

    /// Beginnt einen zweiten und wartet, bis er wartet – oder, ohne die Regel, so weit ist, wie er kommt.
    fn joins(&self, request: &Value, gate: Option<&str>) -> u64 {
        if let Some(gate) = gate {
            self.gate.close(gate, MIB as u64);
        }
        let transfer = self.start(request);
        self.until("the second transfer comes to rest", || {
            self.waits(transfer) || self.ended(transfer) || gate.is_some_and(|gate| self.gate.holds(gate))
        });
        transfer
    }

    fn end(&self, transfer: u64) -> Value {
        self.until("the end", || self.ended(transfer));
        let events = self.fixture.recorder.all("transfer.state");
        events.into_iter().rfind(|event| event["transfer"] == transfer).unwrap()
    }

    fn completes(&self, transfer: u64) {
        let end = self.end(transfer);
        assert_eq!(end["state"], "completed", "{end}");
    }

    /// Ein zweites Konto am ersten Server (Sitzung 4), eingesperrt in seinen eigenen Ordner. Liefert den Ordner.
    fn with_anna() -> (Self, PathBuf) {
        let place = Self::with(|options| {
            let anna = options.sftp_root.as_ref().unwrap().with_file_name("anna");
            std::fs::create_dir_all(&anna).unwrap();
            options.accounts = vec![("anna".to_owned(), "geheim".to_owned(), anna)];
        });
        let profile = place.fixture.profile(json!({ "name": "anna", "user": "anna" }));
        place.connect_as("anna", 4, &profile, false);
        let anna = place.remote.with_file_name("anna");
        (place, anna)
    }

    /// Der Transfer hat alles gebracht, was er durfte, und nennt, was er ausließ.
    fn left_out(&self, transfer: u64, names: &str) {
        let end = self.end(transfer);
        let expected = format!("exists: {names} was written by another transfer in the meantime");
        assert!(end["state"] == "failed" && end["message"] == expected, "{end}");
    }

    /// Er ist gescheitert, weil ein anderer inzwischen etwas unter den Namen gelegt hat.
    fn finds_it_taken(&self, transfer: u64) {
        let end = self.end(transfer);
        let message = end["message"].as_str().unwrap_or_default();
        assert!(end["state"] == "failed" && message.starts_with("exists: "), "{end}");
    }

    fn op(&self, op: &str, transfer: u64) {
        self.fixture.ok(json!({ "op": op, "transfer": transfer }));
    }

    /// `x.bin` aus einem Ordner des ersten Servers hierher.
    fn down(&self, folder: &str, session: u64) -> Value {
        json!({ "direction": "download", "session": session, "local": self.local, "remote": format!("/{folder}/x.bin") })
    }

    /// `x.bin` aus einem Ordner hier an einen Server.
    fn up(&self, folder: &str, session: u64, remote: &str) -> Value {
        let local = self.local.join(folder).join("x.bin");
        json!({ "direction": "upload", "session": session, "local": local, "remote": remote })
    }

    /// Der erste Transfer steht mitten in `one/x.bin`, der zweite (`two/x.bin`, derselbe Name hier) wartet auf ihn.
    fn one_waits(&self) -> (u64, u64) {
        put(&self.remote.join("one").join("x.bin"), b'A', SIZE);
        put(&self.remote.join("two").join("x.bin"), b'B', SHORT);
        let one = self.held(&self.down("one", 1), "one/x.bin");
        let two = self.joins(&self.down("two", 2), None);
        assert!(self.waits(two), "{:?}", self.states(two));
        (one, two)
    }
}

/// Legt eine Datei aus lauter gleichen Bytes an.
fn put(path: &Path, what: u8, size: usize) {
    std::fs::create_dir_all(path.parent().unwrap()).unwrap();
    std::fs::write(path, vec![what; size]).unwrap();
}

fn folder(path: &Path) {
    std::fs::create_dir_all(path).unwrap();
}

/// Ein Link auf einen Ordner; unter Windows eine Verbindung (`mklink /J`), dafür braucht es keine besonderen Rechte.
fn link(target: &Path, name: &Path) {
    folder(name.parent().unwrap());
    #[cfg(unix)]
    std::os::unix::fs::symlink(target, name).unwrap();
    #[cfg(windows)]
    {
        let made = std::process::Command::new("cmd")
            .args(["/C", "mklink", "/J"])
            .args([name, target])
            .stdout(std::process::Stdio::null())
            .status();
        assert!(made.unwrap().success(), "no junction");
    }
}

/// Woraus eine Datei besteht: `A×8388608`.
fn made_of(path: &Path) -> String {
    let Ok(content) = std::fs::read(path) else {
        return "nothing".to_owned();
    };
    let mut runs: Vec<(u8, usize)> = Vec::new();
    for byte in content {
        match runs.last_mut() {
            Some((last, count)) if *last == byte => *count += 1,
            _ => runs.push((byte, 1)),
        }
    }

    let shown = |(byte, count): &(u8, usize)| match byte {
        0 => format!("0×{count}"),
        byte => format!("{}×{count}", *byte as char),
    };
    runs.iter().map(shown).collect::<Vec<_>>().join(" ")
}

fn whole(what: char, size: usize) -> String {
    format!("{what}×{size}")
}

/// Der erste Transfer steht mitten in seiner Datei, der zweite kommt dazu. Danach steht unter dem Namen genau, was der
/// erste brachte, und der zweite sagt, dass er nichts überschrieben hat.
fn one_after_the_other(place: &Place, first: &Value, second: &Value, gates: (&str, Option<&str>), target: &Path) {
    let one = place.held(first, gates.0);
    let two = place.joins(second, gates.1);
    place.gate.open(gates.0);
    let end = place.end(one);
    let after_the_first = made_of(target);
    if let Some(gate) = gates.1 {
        place.gate.open(gate);
    }
    let other = place.end(two);
    assert_eq!(
        (after_the_first.as_str(), made_of(target).as_str()),
        (whole('A', SIZE).as_str(), whole('A', SIZE).as_str()),
        "\nfirst: {end}\nsecond: {other}"
    );
    assert_eq!(end["state"], "completed", "{end}");
    place.finds_it_taken(two);
    let name = format!("{}.nexus-part", target.file_name().unwrap().to_string_lossy());
    assert!(!target.with_file_name(name).exists(), "a partial file was left");
}

/// Zwei Downloads von `x.bin` aus zwei Ordnern; der zweite geht nach `local`.
fn two_downloads(place: &Place, local: &str) {
    put(&place.remote.join("one").join("x.bin"), b'A', SIZE);
    put(&place.remote.join("two").join("x.bin"), b'B', SIZE);
    let mut second = place.down("two", 2);
    second["local"] = json!(local);
    let gates = ("one/x.bin", Some("two/x.bin"));
    one_after_the_other(place, &place.down("one", 1), &second, gates, &place.local.join("x.bin"));
}

/// Zwei Uploads von `x.bin` aus zwei Ordnern in denselben dort; der zweite über `session` nach `remote`.
fn two_uploads(place: &Place, session: u64, remote: &str) {
    folder(&place.remote.join("in"));
    put(&place.local.join("one").join("x.bin"), b'A', SIZE);
    put(&place.local.join("two").join("x.bin"), b'B', SHORT);
    let target = place.remote.join("in").join("x.bin");
    let (first, second) = (place.up("one", 1, "/in"), place.up("two", session, remote));
    one_after_the_other(place, &first, &second, ("in/x.bin.nexus-part", None), &target);
}

#[test]
fn two_downloads_of_one_name_from_one_server() {
    let place = Place::new();
    two_downloads(&place, place.local.to_str().unwrap());
}

#[test]
fn two_downloads_of_one_name_from_two_servers() {
    let place = Place::new();
    put(&place.remote.join("x.bin"), b'A', SIZE);
    put(&place.other.join("x.bin"), b'B', SIZE);
    let from =
        |session: u64| json!({ "direction": "download", "session": session, "local": place.local, "remote": "/x.bin" });
    let gates = ("remote/x.bin", Some("other/x.bin"));
    one_after_the_other(&place, &from(1), &from(3), gates, &place.local.join("x.bin"));
}

#[test]
fn two_uploads_to_one_target() {
    two_uploads(&Place::new(), 2, "/in");
}

/// Ein zweites Profil für denselben Server ist derselbe Server.
#[test]
fn two_uploads_to_one_target_over_two_profiles() {
    let place = Place::new();
    let profile = place.fixture.profile(json!({ "name": "again" }));
    place.connect(4, &profile, false);
    two_uploads(&place, 4, "/in");
}

#[test]
fn two_uploads_to_one_target_spelled_differently() {
    for remote in ["/in/", "//in", "/in/.", "/up/../in"] {
        let place = Place::new();
        folder(&place.remote.join("up"));
        two_uploads(&place, 2, remote);
    }
}

#[test]
fn two_uploads_to_one_target_through_a_link() {
    let place = Place::new();
    folder(&place.remote.join("in"));
    link(&place.remote.join("in"), &place.remote.join("link"));
    two_uploads(&place, 2, "/link");
}

/// Auch, wenn es die Datei dort schon gibt: Sie wird an Ort und Stelle überschrieben.
#[test]
fn two_uploads_over_an_existing_file() {
    let place = Place::new();
    let target = place.remote.join("in").join("x.bin");
    put(&target, b'O', 10);
    put(&place.local.join("one").join("x.bin"), b'A', SIZE);
    put(&place.local.join("two").join("x.bin"), b'B', SHORT);
    let (first, second) = (place.up("one", 1, "/in"), place.up("two", 2, "/in"));
    one_after_the_other(&place, &first, &second, ("in/x.bin", None), &target);
}

#[test]
fn two_relays_to_one_target() {
    let place = Place::new();
    put(&place.remote.join("one").join("x.bin"), b'A', SIZE);
    put(&place.remote.join("two").join("x.bin"), b'B', SHORT);
    let relay = |folder: &str, session: u64| {
        let remote = format!("/{folder}/x.bin");
        json!({ "direction": "relay", "session": session, "target_session": 1 + 2 * session, "local": "/", "remote": remote })
    };
    let target = place.other.join("x.bin");
    let gates = ("other/x.bin.nexus-part", None);
    one_after_the_other(&place, &relay("one", 1), &relay("two", 2), gates, &target);
}

/// Von Server zu Server und hinauf ist dasselbe Ziel.
#[test]
fn an_upload_and_a_relay_to_one_target() {
    let place = Place::new();
    put(&place.local.join("one").join("x.bin"), b'A', SIZE);
    put(&place.remote.join("x.bin"), b'B', SHORT);
    let relay = json!({ "direction": "relay", "session": 1, "target_session": 5, "local": "/", "remote": "/x.bin" });
    let gates = ("other/x.bin.nexus-part", None);
    let target = place.other.join("x.bin");

    one_after_the_other(&place, &place.up("one", 3, "/"), &relay, gates, &target);
}

#[test]
fn a_folder_and_a_file_in_it_down() {
    let place = Place::new();
    put(&place.remote.join("set").join("deep").join("x.bin"), b'A', SIZE);
    put(&place.remote.join("two").join("x.bin"), b'B', SIZE);
    let deep = place.local.join("set").join("deep");
    folder(&deep);
    let set = json!({ "direction": "download", "local": place.local, "remote": "/set" });
    let mut file = place.down("two", 2);
    file["local"] = json!(deep);
    let gates = ("deep/x.bin", Some("two/x.bin"));
    one_after_the_other(&place, &set, &file, gates, &deep.join("x.bin"));
}

#[test]
fn a_folder_and_a_file_in_it_up() {
    let place = Place::new();
    put(&place.local.join("set").join("deep").join("x.bin"), b'A', SIZE);
    put(&place.local.join("two").join("x.bin"), b'B', SHORT);
    let deep = place.remote.join("set").join("deep");
    folder(&deep);
    let set = json!({ "direction": "upload", "local": place.local.join("set"), "remote": "/" });
    let file = place.up("two", 2, "/set/deep");
    let gates = ("deep/x.bin.nexus-part", None);
    one_after_the_other(&place, &set, &file, gates, &deep.join("x.bin"));
}

/// Auch, wenn erst der Ordner-Transfer den Ordner am Server anlegt.
#[test]
fn two_folders_with_one_target_up() {
    let place = Place::new();
    put(
        &place.local.join("one").join("set").join("deep").join("x.bin"),
        b'A',
        SIZE,
    );
    put(
        &place.local.join("two").join("set").join("deep").join("x.bin"),
        b'B',
        SHORT,
    );
    let up = |folder: &str, session: u64| {
        let local = place.local.join(folder).join("set");
        json!({ "direction": "upload", "session": session, "local": local, "remote": "/" })
    };
    let target = place.remote.join("set").join("deep").join("x.bin");
    let gates = ("deep/x.bin.nexus-part", None);
    one_after_the_other(&place, &up("one", 1), &up("two", 2), gates, &target);
}

#[test]
fn a_folder_and_a_file_in_it_between_servers() {
    let place = Place::new();
    put(&place.remote.join("set").join("deep").join("x.bin"), b'A', SIZE);
    put(&place.remote.join("two").join("x.bin"), b'B', SHORT);
    let deep = place.other.join("set").join("deep");
    folder(&deep);
    let set = json!({ "direction": "relay", "target_session": 3, "local": "/", "remote": "/set" });
    let file = json!({ "direction": "relay", "session": 2, "target_session": 5, "local": "/set/deep", "remote": "/two/x.bin" });
    let gates = ("deep/x.bin.nexus-part", None);
    one_after_the_other(&place, &set, &file, gates, &deep.join("x.bin"));
}

/// Derselbe Ordner hier, anders geschrieben.
#[test]
fn two_downloads_into_one_folder_spelled_differently() {
    let spelled = |local: &Path| {
        let shown = local.display().to_string();
        let mut ways = vec![
            format!("{shown}{}", std::path::MAIN_SEPARATOR),
            local.join(".").display().to_string(),
            local.join("sub").join("..").display().to_string(),
        ];
        if cfg!(windows) {
            ways.push(shown.to_uppercase());
            ways.push(shown.replace('\\', "/"));
        }
        ways
    };
    for index in 0..spelled(Path::new("x")).len() {
        let place = Place::new();
        folder(&place.local.join("sub"));
        two_downloads(&place, &spelled(&place.local)[index]);
    }
}

#[test]
fn two_downloads_into_one_folder_through_a_link() {
    let place = Place::new();
    let other_name = place.fixture.directory.join("link");
    link(&place.local, &other_name);
    two_downloads(&place, other_name.to_str().unwrap());
}

/// Ein Link mitten im Ordner: Der eine Transfer kommt durch ihn, der andere geradewegs.
#[test]
fn a_link_inside_a_folder_leads_to_the_same_target_down() {
    let place = Place::new();
    let more = place.fixture.directory.join("depot").join("more");
    folder(&more);
    link(
        &place.fixture.directory.join("depot"),
        &place.local.join("set").join("deep"),
    );
    put(
        &place.remote.join("set").join("deep").join("more").join("x.bin"),
        b'A',
        SIZE,
    );
    put(&place.remote.join("two").join("x.bin"), b'B', SIZE);
    let set = json!({ "direction": "download", "local": place.local, "remote": "/set" });
    let mut file = place.down("two", 2);
    file["local"] = json!(more);
    let gates = ("more/x.bin", Some("two/x.bin"));
    one_after_the_other(&place, &set, &file, gates, &more.join("x.bin"));
}

#[test]
fn a_link_inside_a_folder_leads_to_the_same_target_at_the_server() {
    for relay in [false, true] {
        let place = Place::new();
        let (from, to) = if relay {
            (&place.remote, &place.other)
        } else {
            (&place.local, &place.remote)
        };
        let more = to.join("depot").join("more");
        folder(&more);
        link(&to.join("depot"), &to.join("site").join("deep"));
        let deep = from.join("new").join("site").join("deep");
        put(&deep.join("more").join("x.bin"), b'A', SIZE);
        put(&place.local.join("two").join("x.bin"), b'B', SHORT);
        let site = if relay {
            json!({ "direction": "relay", "target_session": 3, "local": "/", "remote": "/new/site" })
        } else {
            json!({ "direction": "upload", "local": place.local.join("new").join("site"), "remote": "/" })
        };
        let file = place.up("two", if relay { 5 } else { 2 }, "/depot/more");
        let gates = ("more/x.bin.nexus-part", None);
        one_after_the_other(&place, &site, &file, gates, &more.join("x.bin"));
    }
}

/// Ein Ziel, das selbst ein Link auf eine Datei ist: Der Upload schreibt durch ihn hindurch.
#[cfg(unix)]
#[test]
fn an_upload_through_a_link_to_a_file() {
    for (first_name, second_name) in [("x.bin", "link.bin"), ("link.bin", "x.bin")] {
        let place = Place::new();
        let target = place.remote.join("x.bin");
        put(&target, b'O', 10);
        link(&target, &place.remote.join("link.bin"));
        put(&place.local.join("one").join("x.bin"), b'A', SIZE);
        put(&place.local.join("two").join("x.bin"), b'B', SHORT);
        let (mut first, mut second) = (place.up("one", 1, "/"), place.up("two", 2, "/"));
        first["name"] = json!(first_name);
        second["name"] = json!(second_name);
        let gate = format!("remote/{first_name}");
        one_after_the_other(&place, &first, &second, (&gate, None), &target);
    }
}

/// Die Teil-Datei des einen ist das Ziel des anderen: `x.bin` und eine Datei, die wirklich `x.bin.nexus-part` heißt.
#[test]
fn a_file_named_like_the_partial_file_of_another() {
    let place = Place::new();
    let down = |session: u64, name: &str| json!({ "direction": "download", "session": session, "local": place.local, "remote": format!("/{name}") });
    put(&place.remote.join("x.bin"), b'A', SIZE);
    put(&place.other.join("x.bin.nexus-part"), b'B', SHORT);
    let one = place.held(&down(1, "x.bin"), "remote/x.bin");
    let two = place.joins(&down(3, "x.bin.nexus-part"), None);
    place.gate.open("remote/x.bin");
    let ends = (place.end(one), place.end(two));
    let there = |name: &str| made_of(&place.local.join(name));
    assert_eq!(there("x.bin"), whole('A', SIZE), "{ends:?}");
    assert_eq!(there("x.bin.nexus-part"), whole('B', SHORT), "{ends:?}");

    // Andersherum: Was als `y.bin.nexus-part` ankam, ist nicht die Teil-Datei dessen, der danach kommt.
    put(&place.other.join("y.bin.nexus-part"), b'B', SIZE);
    put(&place.remote.join("y.bin"), b'A', SHORT);
    let one = place.held(&down(3, "y.bin.nexus-part"), "y.bin.nexus-part");
    let two = place.joins(&down(1, "y.bin"), None);
    place.gate.open("y.bin.nexus-part");
    let ends = (place.end(one), place.end(two));
    assert_eq!(there("y.bin.nexus-part"), whole('B', SIZE), "{ends:?}");
    place.finds_it_taken(two);
}

/// Hält der erste an, bevor er fertig ist, ist seine Teil-Datei auch für den tabu, der sie als Ziel hätte.
#[test]
fn a_paused_partial_file_is_not_the_target_of_another() {
    let place = Place::new();
    let down = |session: u64, name: &str| json!({ "direction": "download", "session": session, "local": place.local, "remote": format!("/{name}") });
    put(&place.remote.join("x.bin"), b'A', SIZE);
    put(&place.other.join("x.bin.nexus-part"), b'B', SHORT);
    let one = place.held(&down(1, "x.bin"), "remote/x.bin");
    let two = place.joins(&down(3, "x.bin.nexus-part"), None);
    place.op("transfer.pause", one);
    place.gate.open("remote/x.bin");
    assert_eq!(place.end(one)["state"], "failed");
    place.finds_it_taken(two);
    assert!(made_of(&place.local.join("x.bin.nexus-part")).starts_with("A×"));
}

/// Zwei Dateien eines Ordners, die am Ziel an derselben Stelle liegen – zwei Ordner dort sind einer.
#[test]
fn two_files_of_one_folder_with_one_target() {
    for direction in ["download", "upload", "relay"] {
        let place = Place::new();
        let (from, to) = match direction {
            "download" => (&place.remote, &place.local),
            "upload" => (&place.local, &place.remote),
            _ => (&place.remote, &place.other),
        };
        for (name, what) in [("a", b'A'), ("b", b'B')] {
            put(
                &from.join("new").join("set").join(name).join("x.bin"),
                what,
                if what == b'A' { SIZE } else { SHORT },
            );
        }
        folder(&to.join("set").join("a"));
        link(&to.join("set").join("a"), &to.join("set").join("b"));
        let request = match direction {
            "download" => json!({ "direction": direction, "local": place.local, "remote": "/new/set" }),
            "upload" => json!({ "direction": direction, "local": place.local.join("new").join("set"), "remote": "/" }),
            _ => json!({ "direction": direction, "target_session": 3, "local": "/", "remote": "/new/set" }),
        };
        let transfer = place.start(&request);
        let end = place.end(transfer);
        let there = made_of(&to.join("set").join("a").join("x.bin"));
        assert!(
            there == whole('A', SIZE) || there == whole('B', SHORT),
            "{direction}: {there}\n{end}"
        );
        place.finds_it_taken(transfer);
    }
}

/// Was sich nur in Groß- und Kleinschreibung unterscheidet, wartet aufeinander – und kommt beides an, wo es zweierlei ist.
#[cfg(target_os = "linux")]
#[test]
fn names_that_differ_in_case_only_both_arrive() {
    for upload in [false, true] {
        let place = Place::new();
        let (from, to) = if upload {
            (&place.local, &place.remote)
        } else {
            (&place.remote, &place.local)
        };
        put(&from.join("one").join("x.bin"), b'A', SIZE);
        put(&from.join("two").join("x.bin"), b'B', SHORT);
        let request = |folder: &str, session: u64, name: &str| {
            let mut request = if upload {
                place.up(folder, session, "/")
            } else {
                place.down(folder, session)
            };
            request["name"] = json!(name);
            request
        };
        let gate = if upload { "remote/x.bin.nexus-part" } else { "one/x.bin" };
        let one = place.held(&request("one", 1, "x.bin"), gate);
        let two = place.joins(&request("two", 2, "X.BIN"), None);
        assert!(place.waits(two), "{:?}", place.states(two));
        place.gate.open(gate);
        place.completes(one);
        place.completes(two);
        assert_eq!(made_of(&to.join("x.bin")), whole('A', SIZE));
        assert_eq!(made_of(&to.join("X.BIN")), whole('B', SHORT));
    }
}

/// Auch in einem Ordner kommt nacheinander, was sich nur in Groß- und Kleinschreibung unterscheidet: Einem Server, dem die
/// gleich ist, wäre es eine Datei.
#[cfg(target_os = "linux")]
#[test]
fn names_of_one_folder_that_differ_in_case_only_go_one_after_the_other() {
    let place = Place::new();
    put(&place.remote.join("set").join("X.BIN"), b'A', SIZE);
    put(&place.remote.join("set").join("x.bin"), b'B', SIZE);
    let seen = Arc::new(Mutex::new(None));
    let (first, seeing) = (place.other.join("set").join("X.BIN"), Arc::clone(&seen));
    *place.opening.lock().unwrap() = Some(Arc::new(move |path: &Path| {
        if path.ends_with("set/x.bin") {
            *seeing.lock().unwrap() = Some(made_of(&first));
        }
    }));
    let set = json!({ "direction": "relay", "target_session": 3, "local": "/", "remote": "/set" });
    place.completes(place.start(&set));
    assert_eq!(*seen.lock().unwrap(), Some(whole('A', SIZE)));
    assert_eq!(made_of(&place.other.join("set").join("x.bin")), whole('B', SIZE));
}

/// Wer wartet, hat keinen Platz: Was hinter ihm steht, kommt an die Reihe.
#[test]
fn who_waits_holds_up_nobody_else() {
    let place = Place::new();
    let (one, two) = place.one_waits();
    put(&place.other.join("small.bin"), b'S', 10);
    for number in 0..3 {
        let name = format!("small-{number}");
        let third = place.start(&json!({ "direction": "download", "session": 3, "local": place.local, "remote": "/small.bin", "name": name }));
        place.completes(third);
    }
    assert!(!place.ended(one) && place.waits(two));
    place.gate.open("one/x.bin");
    place.completes(one);
    place.finds_it_taken(two);
}

/// Wird der Wartende abgebrochen oder angehalten, geht der erste ungerührt weiter.
#[test]
fn who_waits_can_be_cancelled() {
    for (op, state) in [("transfer.cancel", "cancelled"), ("transfer.pause", "failed")] {
        let place = Place::new();
        let (one, two) = place.one_waits();
        place.op(op, two);
        assert_eq!(place.end(two)["state"], state);
        place.gate.open("one/x.bin");
        place.completes(one);
        assert_eq!(made_of(&place.local.join("x.bin")), whole('A', SIZE));
    }
}

/// Bricht der Benutzer den ersten ab oder schließt seinen Tab, ist der Weg frei.
#[test]
fn a_cancelled_transfer_makes_way() {
    for close in [false, true] {
        let place = Place::new();
        let (one, two) = place.one_waits();
        if close {
            place.fixture.ok(json!({ "op": "session.close", "session": 1 }));
        } else {
            place.op("transfer.cancel", one);
        }
        place.gate.open("one/x.bin");
        assert_eq!(place.end(one)["state"], "cancelled");
        place.completes(two);
        assert_eq!(made_of(&place.local.join("x.bin")), whole('B', SHORT));
    }
}

/// Wird der erste angehalten (oder reißt seine Verbindung), bleibt, womit er weitermachen kann: Der zweite beginnt nicht
/// darüber, sondern sagt, dass dort etwas liegt. Beide lassen sich danach wiederholen.
#[test]
fn what_a_paused_transfer_left_is_not_overwritten() {
    let place = Place::new();
    let (one, two) = place.one_waits();
    place.op("transfer.pause", one);
    place.gate.open("one/x.bin");
    let end = place.end(one);
    assert_eq!(end["state"], "failed", "{end}");
    place.finds_it_taken(two);
    assert!(made_of(&place.local.join("x.bin.nexus-part")).starts_with("A×"));
    let mut again = place.down("one", 1);
    again["resume"] = end["bytes"].clone();
    let end = place.end(place.start(&again));
    assert!(
        end["state"] == "completed" && end["resumed"].as_u64() >= Some(MIB as u64),
        "{end}"
    );
    assert_eq!(made_of(&place.local.join("x.bin")), whole('A', SIZE));

    // Wer danach beginnt, beginnt: Was es an der Stelle gibt, hat die App vorher gefragt.
    place.completes(place.start(&place.down("two", 2)));
    assert_eq!(made_of(&place.local.join("x.bin")), whole('B', SHORT));
}

/// Dasselbe hinauf und von Server zu Server: Was am Server liegt, bleibt, und dort geht es weiter.
#[test]
fn what_a_paused_upload_left_at_the_server_is_not_overwritten() {
    for relay in [false, true] {
        let place = Place::new();
        let from = if relay { &place.remote } else { &place.local };
        put(&from.join("one").join("x.bin"), b'A', SIZE);
        put(&from.join("two").join("x.bin"), b'B', SHORT);
        let request = |folder: &str, session: u64| {
            let remote = format!("/{folder}/x.bin");
            if relay {
                json!({ "direction": "relay", "session": session, "target_session": 3, "local": "/", "remote": remote })
            } else {
                place.up(folder, 3, "/")
            }
        };
        let gate = "other/x.bin.nexus-part";
        let one = place.held(&request("one", 1), gate);
        // Über denselben Dateikanal: Er steht ganz, bis die Sperre fällt – da ist der erste schon angehalten.
        place.op("transfer.pause", one);
        let two = place.start(&request("two", 2));
        place.gate.open(gate);
        let end = place.end(one);
        assert_eq!(end["state"], "failed", "{end}");
        place.finds_it_taken(two);
        let left = std::fs::metadata(place.other.join("x.bin.nexus-part")).unwrap().len();
        assert!(left >= MIB as u64, "relay {relay}: {left}");
        let mut again = request("one", 1);
        again["resume"] = end["bytes"].clone();
        let end = place.end(place.start(&again));
        assert!(
            end["state"] == "completed" && end["resumed"].as_u64() >= Some(MIB as u64),
            "relay {relay}: {end}"
        );
        assert_eq!(made_of(&place.other.join("x.bin")), whole('A', SIZE));
    }
}

/// Scheitert der erste, ohne etwas zu hinterlassen, kommt der zweite an die Reihe.
#[test]
fn a_failed_transfer_that_left_nothing_makes_way() {
    let place = Place::new();
    put(&place.remote.join("one").join("x.bin"), b'A', SIZE);
    put(&place.remote.join("two").join("x.bin"), b'B', SHORT);
    let mut first = place.down("one", 1);
    first["limit"] = json!(5 * MIB);
    let one = place.held(&first, "one/x.bin");
    let two = place.joins(&place.down("two", 2), None);
    assert!(place.waits(two), "{:?}", place.states(two));
    place.gate.open("one/x.bin");
    let end = place.end(one);
    assert!(
        end["message"].as_str().unwrap_or_default().starts_with("too_large"),
        "{end}"
    );
    place.completes(two);
    assert_eq!(made_of(&place.local.join("x.bin")), whole('B', SHORT));
}

/// Dieselbe Quelle zweimal (zweimal gespeichert): Der zweite wartet und bringt dann, was sie jetzt enthält – auch, wenn der
/// erste angehalten wurde.
#[test]
fn the_same_source_may_replace_what_it_brought() {
    for paused in [false, true] {
        let place = Place::new();
        put(&place.local.join("one").join("x.bin"), b'A', SIZE);
        let gate = "remote/x.bin.nexus-part";
        let one = place.held(&place.up("one", 1, "/"), gate);
        let two = place.joins(&place.up("one", 2, "/"), None);
        assert!(place.waits(two), "{:?}", place.states(two));
        if paused {
            place.op("transfer.pause", one);
        }
        place.gate.open(gate);
        assert_eq!(
            place.end(one)["state"],
            if paused { "failed" } else { "completed" },
            "paused {paused}"
        );
        place.completes(two);
        assert_eq!(made_of(&place.remote.join("x.bin")), whole('A', SIZE));
        // Was er zählte, ehe er wartete, zählt nicht doppelt.
        let end = place.end(two);
        assert_eq!(
            (&end["total"], &end["files"], &end["files_done"]),
            (&json!(SIZE), &json!(1), &json!(1)),
            "{end}"
        );
    }
}

/// Auch wer nur auf einen Platz wartet, hat nicht zugestimmt, zu überschreiben, was inzwischen ankam.
#[test]
fn who_waits_for_a_slot_overwrites_nothing_either() {
    let place = Place::new();
    put(&place.remote.join("one").join("x.bin"), b'A', SIZE);
    put(&place.remote.join("two").join("x.bin"), b'B', SHORT);
    put(&place.other.join("y.bin"), b'Y', SIZE);
    let one = place.held(&place.down("one", 1), "one/x.bin");
    let y = json!({ "direction": "download", "session": 3, "local": place.local, "remote": "/y.bin" });
    let busy = place.held(&y, "other/y.bin");
    let two = place.start(&place.down("two", 2));
    place.gate.open("one/x.bin");
    place.completes(one);
    place.finds_it_taken(two);
    assert_eq!(made_of(&place.local.join("x.bin")), whole('A', SIZE));
    place.gate.open("other/y.bin");
    place.completes(busy);
}

/// Eine Regel für Vorhandenes gilt auch dem, was der erste eben gebracht hat: Bleibt es liegen, ist der zweite fertig.
/// Überschriebe sie es, ist es dasselbe wie ohne Regel.
#[test]
fn a_rule_for_existing_files_applies_to_what_just_arrived() {
    for direction in ["download", "upload", "relay"] {
        for older in [true, false] {
            let place = Place::new();
            let (from, to) = match direction {
                "download" => (&place.remote, &place.local),
                "upload" => (&place.local, &place.remote),
                _ => (&place.remote, &place.other),
            };
            put(&from.join("one").join("x.bin"), b'A', SIZE);
            put(&from.join("two").join("x.bin"), b'B', SIZE);
            let at = if older { 1_700_000_000 } else { 4_000_000_000 };
            let file = std::fs::File::options()
                .write(true)
                .open(from.join("two").join("x.bin"));
            let time = std::time::SystemTime::UNIX_EPOCH + Duration::from_secs(at);
            file.unwrap().set_modified(time).unwrap();
            let request = |folder: &str, session: u64| {
                let remote = format!("/{folder}/x.bin");
                match direction {
                    "download" => place.down(folder, session),
                    "upload" => place.up(folder, session, "/"),
                    _ => {
                        json!({ "direction": "relay", "session": session, "target_session": 3, "local": "/", "remote": remote })
                    }
                }
            };
            let gate = match direction {
                "download" => "one/x.bin",
                "upload" => "remote/x.bin.nexus-part",
                _ => "one/x.bin",
            };
            let one = place.held(&request("one", 1), gate);
            let mut second = request("two", 2);
            second["keep"] = json!("newer");
            let two = place.joins(&second, None);
            place.gate.open(gate);
            place.completes(one);
            if older {
                place.completes(two);
            } else {
                place.finds_it_taken(two);
            }
            assert_eq!(
                made_of(&to.join("x.bin")),
                whole('A', SIZE),
                "{direction}, older {older}"
            );
        }
    }
}

/// Was der erste halb überschrieben liegen ließ, ist nichts, was eine Regel für Vorhandenes stehen lassen dürfte: So groß und
/// so neu es ist, es ist keine ganze Datei.
#[test]
fn a_rule_for_existing_files_does_not_accept_half_a_file() {
    for relay in [false, true] {
        for (op, same) in [
            ("transfer.pause", false),
            ("transfer.cancel", false),
            ("transfer.pause", true),
        ] {
            let place = Place::new();
            let from = if relay { &place.remote } else { &place.local };
            put(&place.other.join("x.bin"), b'O', SIZE);
            for (folder, what) in [("one", b'A'), ("two", b'B')] {
                let file = from.join(folder).join("x.bin");
                put(&file, what, SIZE);
                let file = std::fs::File::options().write(true).open(file).unwrap();
                let old = Duration::from_secs(1_700_000_000);
                file.set_modified(std::time::SystemTime::UNIX_EPOCH + old).unwrap();
            }
            let request = |folder: &str, session: u64, target: u64| {
                let remote = format!("/{folder}/x.bin");
                if relay {
                    json!({ "direction": "relay", "session": session, "target_session": target, "local": "/", "remote": remote })
                } else {
                    place.up(folder, target, "/")
                }
            };
            let one = place.held(&request("one", 1, 3), "other/x.bin");
            let mut second = request(if same { "one" } else { "two" }, 2, 5);
            second["keep"] = json!("newer");
            let two = place.joins(&second, None);
            place.op(op, one);
            place.gate.open("other/x.bin");
            place.end(one);
            match (op, same) {
                ("transfer.pause", false) => place.finds_it_taken(two),
                _ => {
                    place.completes(two);
                    let expected = whole(if same { 'A' } else { 'B' }, SIZE);
                    assert_eq!(made_of(&place.other.join("x.bin")), expected, "relay {relay}, {op}");
                }
            }
        }
    }
}

/// Die Spur eines angehaltenen Transfers nennt die Teil-Datei unter einem anderen Namen ihres Ordners. Inzwischen gehört sie
/// einem anderen, der läuft: Weder ein neuer Anfang des ersten noch seine entfernte Zeile räumt sie dem weg.
#[test]
fn a_trail_under_another_name_does_not_take_the_partial_file_away() {
    for again in [false, true] {
        let place = Place::new();
        let other_name = place.fixture.directory.join("link");
        link(&place.local, &other_name);
        put(&place.remote.join("one").join("x.bin"), b'A', SIZE);
        put(&place.remote.join("two").join("x.bin"), b'B', SIZE);
        let mut paused = place.down("two", 2);
        paused["local"] = json!(other_name);
        let paused_one = place.held(&paused, "two/x.bin");
        place.op("transfer.pause", paused_one);
        place.gate.open("two/x.bin");
        assert_eq!(place.end(paused_one)["state"], "failed");

        let one = place.held(&place.down("one", 1), "one/x.bin");
        if again {
            let two = place.joins(&paused, None);
            place.op("transfer.cancel", two);
            place.end(two);
        } else {
            place.fixture.ok(json!({ "op": "transfer.retain", "jobs": [] }));
        }
        place.gate.open("one/x.bin");
        place.completes(one);
        assert_eq!(made_of(&place.local.join("x.bin")), whole('A', SIZE));
    }
}

/// Scheiterte der erste, ehe er die vorhandene Datei anfasste, gilt die Regel für Vorhandenes dem zweiten weiter.
#[test]
fn a_rule_for_existing_files_holds_where_nothing_was_written() {
    let place = Place::new();
    put(&place.other.join("x.bin"), b'O', SHORT);
    put(&place.remote.join("one").join("x.bin"), b'A', SIZE);
    put(&place.remote.join("two").join("x.bin"), b'B', SHORT);
    let file = std::fs::File::options()
        .write(true)
        .open(place.remote.join("two").join("x.bin"));
    let old = std::time::SystemTime::UNIX_EPOCH + Duration::from_secs(1_700_000_000);
    file.unwrap().set_modified(old).unwrap();
    let relay = |folder: &str, session: u64, target: u64| {
        let remote = format!("/{folder}/x.bin");
        json!({ "direction": "relay", "session": session, "target_session": target, "local": "/", "remote": remote })
    };

    // Der erste steht davor, die Quelle zu öffnen; das Ziel kommt danach.
    place.gate.close("one/x.bin", 0);
    let one = place.start(&relay("one", 1, 3));
    place.until("the source is about to be opened", || place.gate.holds("one/x.bin"));
    let mut second = relay("two", 2, 5);
    second["keep"] = json!("newer");
    let two = place.joins(&second, None);
    assert!(place.waits(two), "{:?}", place.states(two));
    place.refuses.lock().unwrap().push(("create", false));
    place.gate.open("one/x.bin");
    assert_eq!(place.end(one)["state"], "failed");
    place.completes(two);
    assert_eq!(made_of(&place.other.join("x.bin")), whole('O', SHORT));
}

/// Endet der Kern, während einer wartet, hält das nichts auf, und was der erste schrieb, bleibt.
#[test]
fn the_end_of_the_core_does_not_wait_for_who_waits() {
    let mut place = Place::new();
    let (_one, _two) = place.one_waits();
    place.fixture.restart_core();
    place.gate.open("one/x.bin");
    assert!(made_of(&place.local.join("x.bin.nexus-part")).starts_with("A×"));
    // Wer lief, ist noch zu seinem Ende gekommen: Womit er weitermachen kann, steht in der Datei.
    let trails = std::fs::read_to_string(place.fixture.directory.join("data").join("trails.json")).unwrap();
    assert!(trails.contains("/one/x.bin"), "{trails}");
}

/// Von Server zu Server auf sich selbst: Die Datei bleibt, wie sie ist.
#[test]
fn a_relay_onto_itself_touches_nothing() {
    let place = Place::new();
    let file = place.remote.join("in").join("x.bin");
    put(&file, b'A', SIZE);
    link(&place.remote.join("in"), &place.remote.join("link"));
    let again = place.fixture.profile(json!({ "name": "again" }));
    place.connect(4, &again, false);
    let relay = |target: u64, local: &str, remote: &str| json!({ "direction": "relay", "session": 1, "target_session": target, "local": local, "remote": remote });
    for (target, local, remote) in [
        (2, "/in", "/in/x.bin"),
        (1, "/in", "/in/x.bin"),
        (4, "/in", "/in/x.bin"),
        (2, "//in/.", "/in/x.bin"),
        (2, "/link", "/in/x.bin"),
        (2, "/in", "/link/x.bin"),
        (2, "/in", "/link/../in//x.bin"),
        // Als Ordner, und in sich selbst hinein.
        (2, "/", "/in"),
        (2, "/", "/in/"),
        (2, "/link/..", "/in"),
        (2, "/in", "/in"),
        (2, "/in/sub/deep", "/in"),
        (2, "/link/sub/deep", "/in"),
    ] {
        folder(&place.remote.join("in").join("sub").join("deep"));
        let end = place.end(place.start(&relay(target, local, remote)));
        assert_eq!(made_of(&file), whole('A', SIZE), "{remote} -> {local}: {end}");
        let message = end["message"].as_str().unwrap_or_default();
        assert!(message.starts_with("exists: "), "{remote} -> {local}: {end}");
        assert!(!place.remote.join("in").join("in").exists(), "{remote} -> {local}");
        assert!(!place.remote.join("in").join("sub").join("deep").join("in").exists());
    }

    // Als Teil-Datei ihrer selbst.
    let partial = place.remote.join("in").join("y.bin.nexus-part");
    put(&partial, b'B', SHORT);
    let mut request = relay(2, "/in", "/in/y.bin.nexus-part");
    request["name"] = json!("y.bin");
    let end = place.end(place.start(&request));
    assert_eq!(made_of(&partial), whole('B', SHORT), "{end}");

    // Woandershin geht es, auch an demselben Server; ein Ordner, der nur ähnlich heißt, ist ein anderer.
    for (local, at) in [("/out", "out"), ("/in/sub", "in/sub"), ("/inside", "inside")] {
        folder(&place.remote.join(at));
        place.completes(place.start(&relay(2, local, "/in/x.bin")));
        assert_eq!(made_of(&place.remote.join(at).join("x.bin")), whole('A', SIZE), "{at}");
    }
    place.completes(place.start(&relay(2, "/inside", "/in/sub")));
}

/// Nicht der Ordner selbst, aber einer darin ist am Ziel ein Link zurück: Die Dateien hinter ihm sind die Quelle.
#[test]
fn a_relay_onto_itself_through_a_link_inside_touches_nothing() {
    let place = Place::new();
    let file = place.remote.join("a").join("sub").join("x.bin");
    put(&file, b'A', SIZE);
    put(&place.remote.join("a").join("z.bin"), b'Z', 10);
    link(
        &place.remote.join("a").join("sub"),
        &place.remote.join("b").join("a").join("sub"),
    );
    let end =
        place.end(place.start(&json!({ "direction": "relay", "target_session": 2, "local": "/b", "remote": "/a" })));
    assert_eq!(made_of(&file), whole('A', SIZE), "{end}");
    assert!(
        end["message"].as_str().unwrap_or_default().starts_with("exists: "),
        "{end}"
    );
}

/// Ein Ziel, das ein Link auf die Quelle ist – allein und in einem Ordner.
#[cfg(unix)]
#[test]
fn a_relay_through_a_link_to_the_file_itself_touches_nothing() {
    let place = Place::new();
    let file = place.remote.join("a").join("x.bin");
    put(&file, b'A', SIZE);
    link(&file, &place.remote.join("b").join("x.bin"));
    link(&file, &place.remote.join("b").join("a").join("x.bin"));
    for (local, remote) in [("/b", "/a/x.bin"), ("/b", "/a")] {
        let request = json!({ "direction": "relay", "target_session": 2, "local": local, "remote": remote });
        let end = place.end(place.start(&request));
        assert_eq!(made_of(&file), whole('A', SIZE), "{remote}: {end}");
        assert!(
            end["message"].as_str().unwrap_or_default().starts_with("exists: "),
            "{remote}: {end}"
        );
    }

    // Der Link führt auf eine andere Datei desselben Ordners: Auch die ist eine Quelle.
    let folder = place.remote.join("c");
    let (x, y) = (folder.join("x.bin"), folder.join("y.bin"));
    put(&x, b'A', SIZE);
    put(&y, b'Y', SHORT);
    link(&y, &place.remote.join("d").join("c").join("x.bin"));
    let request = json!({ "direction": "relay", "target_session": 2, "local": "/d", "remote": "/c" });
    let end = place.end(place.start(&request));
    let expected = [whole('A', SIZE), whole('Y', SHORT)];
    assert_eq!([made_of(&x), made_of(&y)], expected, "{end}");
    let message = end["message"].as_str().unwrap_or_default();
    assert!(message.starts_with("exists: "), "{end}");
}

/// Ein Ordner und eine einzelne Datei mit wörtlich demselben Pfad, und der Name ist ein Link.
#[cfg(unix)]
#[test]
fn a_folder_and_a_file_with_the_same_name_that_is_a_link() {
    for folder_first in [true, false] {
        let place = Place::new();
        put(&place.remote.join("depot").join("y.bin"), b'O', 10);
        link(
            &place.remote.join("depot").join("y.bin"),
            &place.remote.join("set").join("x.bin"),
        );
        let (one, two) = if folder_first { ("set", "two") } else { ("two", "set") };
        put(&place.local.join(one).join("x.bin"), b'A', SIZE);
        put(&place.local.join(two).join("x.bin"), b'B', SHORT);
        let set = |session: u64| json!({ "direction": "upload", "session": session, "local": place.local.join("set"), "remote": "/" });
        let file = |session: u64| place.up("two", session, "/set");
        let (first, second) = if folder_first {
            (set(1), file(2))
        } else {
            (file(1), set(2))
        };
        let target = place.remote.join("depot").join("y.bin");
        one_after_the_other(&place, &first, &second, ("set/x.bin", None), &target);
    }
}

/// Ein Server, der auf jeden Pfad mit demselben antwortet, macht nicht aus allen Uploads einen.
#[test]
fn a_server_that_resolves_everything_to_one_path_takes_several_files_at_once() {
    let place = Place::with(|options| options.one_realpath = Some("/"));
    put(&place.local.join("one").join("x.bin"), b'A', SIZE);
    put(&place.local.join("two").join("x.bin"), b'B', SHORT);
    let mut second = place.up("two", 2, "/");
    second["name"] = json!("y.bin");
    let one = place.held(&place.up("one", 1, "/"), "remote/x.bin.nexus-part");
    let two = place.joins(&second, None);
    place.completes(two);
    place.gate.open("remote/x.bin.nexus-part");
    place.completes(one);
    assert_eq!(made_of(&place.remote.join("x.bin")), whole('A', SIZE));
    assert_eq!(made_of(&place.remote.join("y.bin")), whole('B', SHORT));
}

/// Dieselbe Datei zweier Konten eines Servers ist nicht dieselbe Quelle: Was das eine brachte, ersetzt das andere nicht – auch
/// nicht die Teil-Datei, in der es weitergehen kann.
#[test]
fn two_accounts_of_one_server_are_two_sources() {
    let (place, anna) = Place::with_anna();
    put(&place.remote.join("x.bin"), b'A', SIZE);
    put(&anna.join("x.bin"), b'B', SIZE);
    let down =
        |session: u64| json!({ "direction": "download", "session": session, "local": place.local, "remote": "/x.bin" });
    let gates = ("remote/x.bin", Some("anna/x.bin"));
    one_after_the_other(&place, &down(1), &down(4), gates, &place.local.join("x.bin"));

    let (place, anna) = Place::with_anna();
    put(&place.remote.join("x.bin"), b'A', SIZE);
    put(&anna.join("x.bin"), b'B', SHORT);
    let down =
        |session: u64| json!({ "direction": "download", "session": session, "local": place.local, "remote": "/x.bin" });
    let one = place.held(&down(1), "remote/x.bin");
    let two = place.joins(&down(4), None);
    place.op("transfer.pause", one);
    place.gate.open("remote/x.bin");
    assert_eq!(place.end(one)["state"], "failed");
    place.finds_it_taken(two);
    assert!(made_of(&place.local.join("x.bin.nexus-part")).starts_with("A×"));
}

/// Derselbe Pfad in zwei Konten eines Servers sind zwei Ziele: Beides kommt an.
#[test]
fn two_accounts_of_one_server_are_two_targets() {
    let (place, anna) = Place::with_anna();
    put(&place.local.join("one").join("x.bin"), b'A', SIZE);
    put(&place.local.join("two").join("x.bin"), b'B', SHORT);
    let one = place.held(&place.up("one", 1, "/"), "remote/x.bin.nexus-part");
    let two = place.joins(&place.up("two", 4, "/"), None);
    place.gate.open("remote/x.bin.nexus-part");
    place.completes(one);
    place.completes(two);
    assert_eq!(made_of(&place.remote.join("x.bin")), whole('A', SIZE));
    assert_eq!(made_of(&anna.join("x.bin")), whole('B', SHORT));
}

#[test]
fn two_accounts_of_one_ftp_server_are_two_targets() {
    let place = Place::new();
    let roots = ["ftp-demo", "ftp-anna"].map(|name| place.fixture.directory.join(name));
    roots.iter().for_each(|root| folder(root));
    let runtime = tokio::runtime::Runtime::new().unwrap();
    let address = runtime
        .block_on(start_ftp(FtpOptions {
            login: ("demo".to_owned(), "geheim".to_owned()),
            root: roots[0].clone(),
            accounts: vec![("anna".to_owned(), "geheim".to_owned(), roots[1].clone())],
            ..FtpOptions::default()
        }))
        .unwrap();
    for (session, user) in [(6, "demo"), (7, "anna")] {
        let profile = place.fixture.profile(
            json!({ "name": user, "user": user, "port": address.port(), "protocol": "ftp", "ftp_tls": "none" }),
        );
        place.connect_as(user, session, &profile, false);
    }

    put(&place.local.join("one").join("x.bin"), b'A', SIZE);
    put(&place.local.join("two").join("x.bin"), b'B', SHORT);
    let limit = |rate: usize| {
        let request = json!({ "op": "transfer.limit", "bytes_per_second": rate });
        place.fixture.ok(request);
    };
    // Nach dem ersten Block steht der erste still, bis die Grenze fällt.
    limit(1);
    let one = place.start(&place.up("one", 6, "/"));
    place.until("the first has begun", || {
        let events = place.fixture.recorder.all("transfer.state");
        let mine = |event: &Value| event["transfer"] == one && event["bytes"].as_u64() > Some(0);
        events.iter().any(mine)
    });
    let two = place.joins(&place.up("two", 7, "/"), None);
    limit(0);
    place.completes(one);
    place.completes(two);
    assert_eq!(made_of(&roots[0].join("x.bin")), whole('A', SIZE));
    assert_eq!(made_of(&roots[1].join("x.bin")), whole('B', SHORT));
}

/// Ist von dem, was der erste hinterließ, nichts mehr da, kommt der zweite an die Reihe. Lässt sich nicht nachsehen, ist das
/// ein Fehler und keine Antwort.
#[test]
fn what_is_gone_again_holds_nobody_up() {
    for (upload, breaks) in [(false, false), (true, false), (true, true)] {
        let place = Place::new();
        let (from, to) = if upload {
            (&place.local, &place.remote)
        } else {
            (&place.remote, &place.local)
        };
        put(&from.join("one").join("x.bin"), b'A', SIZE);
        put(&from.join("two").join("x.bin"), b'B', SHORT);
        put(&place.remote.join("y.bin"), b'Y', SIZE);
        let request = |folder: &str, session: u64| {
            if upload {
                place.up(folder, session, "/")
            } else {
                place.down(folder, session)
            }
        };
        let gate = if upload { "remote/x.bin.nexus-part" } else { "one/x.bin" };
        let one = place.held(&request("one", 1), gate);
        // Der zweite wartet auf einen Platz, und dann steht sein Kanal still, bis die Datei wieder weg ist.
        let y = json!({ "direction": "download", "session": 2, "local": place.local, "remote": "/y.bin" });
        let busy = place.held(&y, "remote/y.bin");
        let two = place.start(&request("two", 2));
        place.gate.open(gate);
        place.completes(one);
        if breaks {
            // Nur das Nachsehen, ob es die Datei noch gibt.
            place.refuses.lock().unwrap().push(("stat /x.bin", true));
        } else {
            std::fs::remove_file(to.join("x.bin")).unwrap();
        }
        place.gate.open("remote/y.bin");
        let end = place.end(two);
        place.end(busy);
        if breaks {
            assert!(
                end["message"].as_str().unwrap_or_default().starts_with("connection"),
                "{end}"
            );
            assert_eq!(made_of(&to.join("x.bin")), whole('A', SIZE));
        } else {
            place.completes(two);
            assert_eq!(made_of(&to.join("x.bin")), whole('B', SHORT));
        }
    }
}

/// Zwei Ordner gleichen Namens aus zwei Quellen: Der zweite lässt nur aus, was der erste brachte, und nennt es.
#[test]
fn of_two_folders_only_what_the_other_brought_is_left_out() {
    for direction in ["download", "upload", "relay"] {
        let place = Place::new();
        let (from, to) = match direction {
            "download" => (&place.remote, &place.local),
            "upload" => (&place.local, &place.remote),
            _ => (&place.remote, &place.other),
        };
        for (folder, what, names) in [("one", b'A', ["a", "b", "c"]), ("two", b'B', ["b", "c", "d"])] {
            for name in names {
                put(&from.join(folder).join("set").join(name), what, SIZE);
            }
        }
        let request = |folder: &str, session: u64| match direction {
            "download" => {
                json!({ "direction": direction, "session": session, "local": place.local, "remote": format!("/{folder}/set") })
            }
            "upload" => {
                json!({ "direction": direction, "session": session, "local": place.local.join(folder).join("set"), "remote": "/" })
            }
            _ => {
                json!({ "direction": direction, "session": session, "target_session": 1 + 2 * session, "local": "/", "remote": format!("/{folder}/set") })
            }
        };
        let gate = match direction {
            "download" => "one/set/b",
            _ => "set/b.nexus-part",
        };
        let one = place.held(&request("one", 1), gate);
        let two = place.joins(&request("two", 2), None);
        assert!(place.waits(two), "{direction}: {:?}", place.states(two));
        place.gate.open(gate);
        place.completes(one);
        let first = match direction {
            "download" => place.local.join("set").join("b").to_string_lossy().into_owned(),
            _ => "/set/b".to_owned(),
        };
        place.left_out(two, &format!("{first} (+1)"));
        let end = place.end(two);
        // Was ausblieb, zählt nicht mit – weder die Bytes noch die Dateien.
        let counted = [&end["files_done"], &end["files"], &end["total"]];
        assert_eq!(counted, [&json!(1), &json!(1), &json!(SIZE)], "{direction}: {end}");
        let there = || ["a", "b", "c", "d"].map(|name| made_of(&to.join("set").join(name)));
        let first_won = ['A', 'A', 'A', 'B'].map(|what| whole(what, SIZE));
        assert_eq!(there(), first_won, "{direction}");

        // „Wiederholen“ bringt nichts mehr, was der andere brachte: Es lässt dasselbe aus und sagt es wieder.
        let mut again = request("two", 2);
        again["resume"] = json!(0);
        let retried = place.start(&again);
        place.left_out(retried, &format!("{first} (+1)"));
        assert_eq!(place.end(retried)["resumed"], SIZE, "{direction}");
        assert_eq!(there(), first_won, "{direction}");

        // Hat der Benutzer eine davon inzwischen weggeräumt, bringt der nächste Versuch sie.
        std::fs::remove_file(to.join("set").join("b")).unwrap();
        let retried = place.start(&again);
        let last = match direction {
            "download" => place.local.join("set").join("c").to_string_lossy().into_owned(),
            _ => "/set/c".to_owned(),
        };
        place.left_out(retried, &last);
        let partly = ['A', 'B', 'A', 'B'].map(|what| whole(what, SIZE));
        assert_eq!(there(), partly, "{direction}");
        // Was er so brachte, ist seins: Der nächste Versuch nennt es nicht mehr.
        let retried = place.start(&again);
        place.left_out(retried, &last);

        // Wer überschreiben will, beginnt neu (die App fragt dann, wie mit Vorhandenem umzugehen ist).
        place.completes(place.start(&request("two", 2)));
        let second_won = ['A', 'B', 'B', 'B'].map(|what| whole(what, SIZE));
        assert_eq!(there(), second_won, "{direction}");
    }
}

/// Ein zweites Konto am ersten Server (Sitzung 4) mit demselben Ordner – für den Kern ein anderes Ziel, in Wahrheit dasselbe.
fn with_twin() -> Place {
    let place = Place::with(|options| {
        let root = options.sftp_root.clone().unwrap();
        options.accounts = vec![("anna".to_owned(), "geheim".to_owned(), root)];
    });
    let profile = place.fixture.profile(json!({ "name": "anna", "user": "anna" }));
    place.connect_as("anna", 4, &profile, false);
    place
}

/// Was am Ziel schon genau so liegt wie an der Quelle, wird nicht noch einmal geschrieben: Es könnte die Quelle selbst sein
/// (zwei Konten, ein harter Link). Eine Teil-Datei, die die Quelle ist, wird nicht angefasst.
#[test]
fn a_relay_onto_itself_under_another_account_or_name_touches_nothing() {
    let place = with_twin();
    put(&place.remote.join("x.bin"), b'A', SIZE);
    put(&place.remote.join("a").join("y.bin"), b'Y', SIZE);
    folder(&place.remote.join("b"));
    let (one, two) = (place.remote.join("a"), place.remote.join("b"));
    std::fs::hard_link(one.join("y.bin"), two.join("y.bin")).unwrap();
    let relay = |target: u64, local: &str, remote: &str| json!({ "direction": "relay", "session": 1, "target_session": target, "local": local, "remote": remote });
    for (target, local, remote, file) in [
        (4, "/", "/x.bin", place.remote.join("x.bin")),
        (2, "/b", "/a/y.bin", place.remote.join("a").join("y.bin")),
    ] {
        let what = if remote == "/x.bin" { 'A' } else { 'Y' };
        let end = place.end(place.start(&relay(target, local, remote)));
        assert_eq!(made_of(&file), whole(what, SIZE), "{remote}: {end}");
        assert_eq!(end["state"], "completed", "{remote}: {end}");
    }

    // Die Quelle heißt wie die Teil-Datei des Ziels.
    let partial = place.remote.join("z.bin.nexus-part");
    put(&partial, b'Z', SIZE);
    let mut request = relay(4, "/", "/z.bin.nexus-part");
    request["name"] = json!("z.bin");
    let end = place.end(place.start(&request));
    assert_eq!(made_of(&partial), whole('Z', SIZE), "{end}");
    let message = end["message"].as_str().unwrap_or_default();
    assert!(message.starts_with("exists: "), "{end}");
    assert!(!place.remote.join("z.bin").exists());

    // Gleich groß und doch verschieden – erst im letzten Byte: Das wird überschrieben wie sonst.
    let mut almost = vec![b'A'; SIZE];
    almost[SIZE - 1] = b'B';
    folder(&place.remote.join("w"));
    std::fs::write(place.remote.join("w").join("x.bin"), almost).unwrap();
    place.completes(place.start(&relay(4, "/w", "/x.bin")));
    assert_eq!(made_of(&place.remote.join("w").join("x.bin")), whole('A', SIZE));
}

/// Der Ordner am Server ist der Ordner hier (ein NAS als Laufwerk): Hinaufladen leert die Datei nicht.
#[test]
fn an_upload_into_the_folder_it_comes_from_touches_nothing() {
    for shell in [false, true] {
        if shell && !nexus_testserver::has_shell() {
            continue;
        }
        let place = Place::with(|options| {
            let root = options.sftp_root.clone().unwrap();
            if root.ends_with("remote") {
                let local = root.with_file_name("local");
                std::fs::create_dir_all(&local).unwrap();
                options.sftp_root = (!shell).then(|| local.clone());
                options.real_shell = shell.then_some(local);
            }
        });
        // Über Befehle ist `/` die Wurzel des Rechners; der Ordner hier ist dort das Zuhause.
        let connected = place.fixture.recorder.find("connected", |event| {
            event["event"] == "session.state" && event["session"] == 1 && event["state"] == "connected"
        });
        let home = connected["home"].as_str().filter(|_| shell).unwrap_or("/").to_owned();
        let file = place.local.join("x.bin");
        put(&file, b'A', SIZE);
        let up = |name: &str| json!({ "direction": "upload", "local": place.local.join(name), "remote": home });
        let end = place.end(place.start(&up("x.bin")));
        assert_eq!(made_of(&file), whole('A', SIZE), "shell {shell}: {end}");
        assert_eq!(end["state"], "completed", "shell {shell}: {end}");

        let partial = place.local.join("y.bin.nexus-part");
        put(&partial, b'Y', SIZE);
        let mut request = up("y.bin.nexus-part");
        request["name"] = json!("y.bin");
        let end = place.end(place.start(&request));
        assert_eq!(made_of(&partial), whole('Y', SIZE), "shell {shell}: {end}");
        assert!(
            end["message"].as_str().unwrap_or_default().starts_with("exists: "),
            "shell {shell}: {end}"
        );
    }
}

#[test]
fn an_upload_into_the_folder_it_comes_from_over_ftp_touches_nothing() {
    let place = Place::new();
    let runtime = tokio::runtime::Runtime::new().unwrap();
    let address = runtime
        .block_on(start_ftp(FtpOptions {
            login: ("demo".to_owned(), "geheim".to_owned()),
            root: place.local.clone(),
            ..FtpOptions::default()
        }))
        .unwrap();
    let profile = place
        .fixture
        .profile(json!({ "name": "ftp", "port": address.port(), "protocol": "ftp", "ftp_tls": "none" }));
    place.connect_as("demo", 6, &profile, false);
    let file = place.local.join("x.bin");
    put(&file, b'A', SIZE);
    let up = json!({ "direction": "upload", "session": 6, "local": file, "remote": "/" });
    let end = place.end(place.start(&up));
    assert_eq!(made_of(&file), whole('A', SIZE), "{end}");
    assert_eq!(end["state"], "completed", "{end}");
}

/// Der Ordner am Server ist der Ordner hier.
fn with_own_folder() -> Place {
    Place::with(|options| {
        let root = options.sftp_root.clone().unwrap();
        if root.ends_with("remote") {
            let local = root.with_file_name("local");
            std::fs::create_dir_all(&local).unwrap();
            options.sftp_root = Some(local);
        }
    })
}

/// Heißt die Quelle wie die Teil-Datei ihres Ziels und ist es auch, fasst der Transfer sie nicht an – auch nicht, wenn er
/// abgebrochen wird, während er nachsieht.
#[test]
fn a_source_named_like_the_partial_file_survives_a_cancel() {
    for relay in [false, true] {
        let place = if relay { with_twin() } else { with_own_folder() };
        let folder = if relay { &place.remote } else { &place.local };
        let source = folder.join("y.bin.nexus-part");
        put(&source, b'Y', SIZE);
        let mut request = if relay {
            json!({ "direction": "relay", "target_session": 4, "local": "/", "remote": "/y.bin.nexus-part" })
        } else {
            json!({ "direction": "upload", "local": source, "remote": "/" })
        };
        request["name"] = json!("y.bin");
        place.gate.close("y.bin.nexus-part", MIB as u64);
        let transfer = place.start(&request);
        place.until("it looks or ends", || {
            place.gate.holds("y.bin.nexus-part") || place.ended(transfer)
        });
        // Ist er schon zu Ende, kennt der Kern ihn nicht mehr; das ist hier recht.
        let cancel = json!({ "op": "transfer.cancel", "transfer": transfer });
        place.fixture.request(cancel);
        place.gate.open("y.bin.nexus-part");
        let end = place.end(transfer);
        assert_eq!(made_of(&source), whole('Y', SIZE), "relay {relay}: {end}");
    }
}

/// Eine liegen gebliebene Teil-Datei, die schon ganz so aussieht wie die Quelle, aber nicht sie ist: Sie wird neu
/// geschrieben wie früher, allein und in einem Ordner.
#[test]
fn a_stale_complete_partial_file_is_written_over() {
    for (relay, folder) in [(false, false), (false, true), (true, false), (true, true)] {
        let place = Place::new();
        let (from, to) = if relay {
            (&place.remote, &place.other)
        } else {
            (&place.local, &place.remote)
        };
        put(&from.join("set").join("x.bin"), b'A', SIZE);
        put(&from.join("set").join("z.bin"), b'Z', 10);
        put(&to.join("set").join("x.bin.nexus-part"), b'A', SIZE);
        let (remote, local) = match (relay, folder) {
            (false, false) => (json!("/set"), json!(from.join("set").join("x.bin"))),
            (false, true) => (json!("/"), json!(from.join("set"))),
            (true, false) => (json!("/set/x.bin"), json!("/set")),
            (true, true) => (json!("/set"), json!("/")),
        };
        let request = match relay {
            true => json!({ "direction": "relay", "target_session": 3, "local": local, "remote": remote }),
            false => json!({ "direction": "upload", "local": local, "remote": remote }),
        };
        let end = place.end(place.start(&request));
        assert_eq!(end["state"], "completed", "relay {relay}, folder {folder}: {end}");
        assert_eq!(made_of(&to.join("set").join("x.bin")), whole('A', SIZE));
        assert!(!to.join("set").join("x.bin.nexus-part").exists());
    }
}

/// Eine neue Datei kostet keine Frage mehr: Nach ihrer Teil-Datei sieht niemand.
#[test]
fn a_new_file_costs_no_question_more() {
    let place = Place::new();
    put(&place.local.join("n.bin"), b'N', SIZE);
    put(&place.remote.join("m.bin"), b'M', SIZE);
    let up = json!({ "direction": "upload", "local": place.local.join("n.bin"), "remote": "/" });
    place.completes(place.start(&up));
    let relay = json!({ "direction": "relay", "target_session": 3, "local": "/", "remote": "/m.bin" });
    place.completes(place.start(&relay));
    let looked_at = place.looked_at.lock().unwrap().clone();
    for partial in ["/n.bin.nexus-part", "/m.bin.nexus-part"] {
        let asked = looked_at.iter().any(|path| path == partial);
        assert!(!asked, "{partial}: {looked_at:?}");
    }
}

/// Was unverändert stehen bleibt, bekommt ohne „Zeiten erhalten“ die Zeit von jetzt – wie eine überschriebene Datei. Sonst
/// läse „nur neuere“ es bei jedem Abgleich wieder ganz.
#[test]
fn an_unchanged_file_gets_the_time_of_now() {
    for relay in [false, true] {
        let place = Place::new();
        let target = place.other.join("w").join("x.bin");
        put(&target, b'A', SIZE);
        let old = std::time::SystemTime::UNIX_EPOCH + Duration::from_secs(1_700_000_000);
        let file = std::fs::File::options().write(true).open(&target).unwrap();
        file.set_modified(old).unwrap();
        drop(file);
        let from = if relay { &place.remote } else { &place.local };
        put(&from.join("x.bin"), b'A', SIZE);
        let request = if relay {
            json!({ "direction": "relay", "target_session": 3, "local": "/w", "remote": "/x.bin" })
        } else {
            json!({ "direction": "upload", "session": 3, "local": place.local.join("x.bin"), "remote": "/w" })
        };
        place.completes(place.start(&request));
        let modified = std::fs::metadata(&target).unwrap().modified().unwrap();
        let age = modified.elapsed().unwrap_or_default();
        assert!(age < Duration::from_secs(600), "relay {relay}: {age:?}");
        assert_eq!(made_of(&target), whole('A', SIZE));
    }
}

/// Ist erst das letzte Byte verschieden, springt der Vergleich dorthin, ehe er die Mitte liest.
#[test]
fn comparing_equal_sized_files_finds_a_late_difference_early() {
    let place = Place::new();
    let source = place.remote.join("x.bin");
    let target = place.other.join("x.bin");
    put(&source, b'A', SIZE);
    let mut almost = vec![b'A'; SIZE];
    almost[SIZE - 1] = b'B';
    std::fs::write(&target, almost).unwrap();

    let gate = "remote/x.bin";
    let request = json!({ "direction": "relay", "target_session": 3, "local": "/", "remote": "/x.bin" });
    let transfer = place.held(&request, gate);
    let offset = place.gate.held_at(gate).unwrap();
    place.gate.open(gate);
    assert!(
        offset >= (SIZE - MIB) as u64,
        "erster Lesezugriff hinter der Mitte bei {offset}"
    );
    place.completes(transfer);
    let original = std::fs::read(source).unwrap();
    assert_eq!(std::fs::read(&target).unwrap(), original);

    // Ein Unterschied zwischen den Proben muss beim vollständigen Vergleich auffallen.
    let mut almost = original.clone();
    almost[SIZE * 7 / 8] = b'B';
    std::fs::write(&target, almost).unwrap();
    place.completes(place.start(&request));
    assert_eq!(std::fs::read(target).unwrap(), original);
}

/// Lässt sich das Ziel nicht lesen (ein Server, der das Holen ablehnt), ist es nicht zu vergleichen: überschrieben wie früher.
#[test]
fn a_target_that_cannot_be_read_is_written_over() {
    let place = Place::new();
    let mut almost = vec![b'A'; SIZE];
    almost[SIZE - 1] = b'B';
    folder(&place.remote.join("w"));
    std::fs::write(place.remote.join("w").join("x.bin"), almost).unwrap();
    put(&place.local.join("x.bin"), b'A', SIZE);
    place.refuses.lock().unwrap().push(("read", false));
    let up = json!({ "direction": "upload", "local": place.local.join("x.bin"), "remote": "/w" });
    place.completes(place.start(&up));
    assert_eq!(made_of(&place.remote.join("w").join("x.bin")), whole('A', SIZE));
}

/// Lehnt der Quell-Server die Frage nach der Größe ab, ist nicht zu vergleichen: überschrieben wie früher.
#[test]
fn a_source_whose_size_cannot_be_asked_is_sent_as_before() {
    let place = Place::new();
    put(&place.remote.join("src").join("set").join("x.bin"), b'A', SIZE);
    let mut almost = vec![b'A'; SIZE];
    almost[SIZE - 1] = b'B';
    folder(&place.other.join("set"));
    std::fs::write(place.other.join("set").join("x.bin"), almost).unwrap();
    place.refuses.lock().unwrap().push(("stat /src/set/x.bin", false));
    let relay = json!({ "direction": "relay", "target_session": 3, "local": "/", "remote": "/src/set" });
    place.completes(place.start(&relay));
    assert_eq!(made_of(&place.other.join("set").join("x.bin")), whole('A', SIZE));
}

/// Wird die Quelle gekürzt, während ein Download oder Relay liest (etwa durch einen laufenden Upload), gilt die halbe
/// Datei nicht als fertig und landet nicht unter dem richtigen Namen.
#[test]
fn a_truncated_download_or_relay_fails_instead_of_completing() {
    for relay in [false, true] {
        let place = Place::new();
        let source = place.remote.join("x.bin");
        put(&source, b'A', SIZE);
        let request = if relay {
            json!({ "direction": "relay", "target_session": 3, "local": "/", "remote": "/x.bin" })
        } else {
            json!({ "direction": "download", "local": place.local, "remote": "/x.bin" })
        };
        let transfer = place.held(&request, "remote/x.bin");
        put(&source, b'B', MIB);
        place.gate.open("remote/x.bin");

        let end = place.end(transfer);
        let message = end["message"].as_str().unwrap_or_default();
        assert!(
            end["state"] == "failed" && message.starts_with("short_read: "),
            "relay {relay}: {end}"
        );
        let target = if relay {
            place.other.join("x.bin")
        } else {
            place.local.join("x.bin")
        };
        assert!(!target.exists(), "relay {relay}: truncated file landed at target");
    }
}

/// Scheitert `try_exists` auf die gleichnamige Teil-Datei mit einem anderen Fehler als „fehlt“/Abriss, gilt das als
/// „auf sich selbst“ – auch bei einem gleichzeitigen Abbruch wird die Quelle nicht gelöscht.
#[test]
fn a_source_named_like_the_partial_survives_stat_error_and_cancel() {
    for relay in [false, true] {
        let place = if relay { with_twin() } else { with_own_folder() };
        let folder = if relay { &place.remote } else { &place.local };
        let source = folder.join("y.bin.nexus-part");
        put(&source, b'Y', SIZE);
        if !relay {
            place.refuses.lock().unwrap().push(("stat /y.bin.nexus-part", false));
        } else {
            let refuses = Arc::clone(&place.refuses);
            *place.opening.lock().unwrap() = Some(Arc::new(move |_| {
                refuses.lock().unwrap().push(("stat /y.bin.nexus-part", false));
            }));
        }
        let mut request = if relay {
            json!({ "direction": "relay", "target_session": 4, "local": "/", "remote": "/y.bin.nexus-part" })
        } else {
            json!({ "direction": "upload", "local": source, "remote": "/" })
        };
        request["name"] = json!("y.bin");
        let end = place.end(place.start(&request));
        let message = end["message"].as_str().unwrap_or_default();
        assert!(
            end["state"] == "failed" && message.starts_with("exists: "),
            "relay {relay}: {end}"
        );
        assert_eq!(made_of(&source), whole('Y', SIZE), "relay {relay}");
    }

    let place = with_twin();
    let source = place.remote.join("y.bin.nexus-part");
    put(&source, b'Y', SIZE);
    place.gate.close("y.bin.nexus-part", 0);
    let request = json!({
        "direction": "relay", "target_session": 4, "local": "/",
        "remote": "/y.bin.nexus-part", "name": "y.bin",
    });
    let transfer = place.start(&request);
    place.until("source open is held", || place.gate.holds("y.bin.nexus-part"));
    place.refuses.lock().unwrap().push(("stat /y.bin.nexus-part", false));
    place.op("transfer.cancel", transfer);
    place.gate.open("y.bin.nexus-part");
    let end = place.end(transfer);
    assert_eq!(end["state"], "cancelled", "{end}");
    assert_eq!(made_of(&source), whole('Y', SIZE), "source survived cancel");
}

/// Auf Zielen ohne Groß-/Kleinschreibung (oder mit hartem Link) heißt `Y.bin.nexus-part` wie `y.bin.nexus-part`:
/// Auch dann wird die Quelle nicht gekürzt.
#[test]
fn a_source_named_like_the_partial_in_other_case_is_not_truncated() {
    for relay in [false, true] {
        let place = if relay { with_twin() } else { with_own_folder() };
        let folder = if relay { &place.remote } else { &place.local };
        let source = folder.join("Y.bin.nexus-part");
        put(&source, b'Y', SIZE);
        let lower = folder.join("y.bin.nexus-part");
        if !lower.exists() {
            std::fs::hard_link(&source, &lower).unwrap();
        }
        let mut request = if relay {
            json!({ "direction": "relay", "target_session": 4, "local": "/", "remote": "/Y.bin.nexus-part" })
        } else {
            json!({ "direction": "upload", "local": source, "remote": "/" })
        };
        request["name"] = json!("y.bin");
        let end = place.end(place.start(&request));
        assert_eq!(made_of(&source), whole('Y', SIZE), "relay {relay}: {end}");
        assert!(
            end["state"] == "failed" && end["message"].as_str().unwrap_or_default().starts_with("exists: "),
            "relay {relay}: {end}"
        );
    }
}

/// Wächst eine Datei zwischen Ankündigung und Inhaltsvergleich, geht der gemeldete Fortschritt nicht über 100 %.
#[test]
fn comparing_a_grown_file_never_reports_over_total() {
    let place = with_twin();
    let file = place.remote.join("x.bin");
    put(&file, b'A', MIB);
    let grew = Arc::new(std::sync::atomic::AtomicBool::new(false));
    let target_file = file.clone();
    *place.opening.lock().unwrap() = Some(Arc::new(move |_| {
        if !grew.swap(true, Ordering::Relaxed) {
            put(&target_file, b'A', 4 * MIB);
        }
    }));
    place.gate.close("remote/x.bin", (3 * MIB) as u64);
    let request = json!({ "direction": "relay", "target_session": 4, "local": "/", "remote": "/x.bin" });
    let transfer = place.start(&request);
    place.until("compare reached 3 MiB", || place.gate.holds("remote/x.bin"));
    std::thread::sleep(Duration::from_millis(200));
    place.gate.open("remote/x.bin");
    place.completes(transfer);

    let events: Vec<Value> = place
        .fixture
        .recorder
        .all("transfer.state")
        .into_iter()
        .filter(|event| event["transfer"] == transfer)
        .collect();
    assert!(
        events
            .iter()
            .any(|event| event["state"] == "running" && event["bytes"].as_u64() > Some(0)),
        "keine laufende Meldung während des Vergleichs: {events:?}"
    );
    for event in &events {
        let bytes = event["bytes"].as_u64().unwrap();
        let total = event["total"].as_u64().unwrap();
        assert!(bytes <= total, "Fortschritt über 100 %: {event}");
    }
}
