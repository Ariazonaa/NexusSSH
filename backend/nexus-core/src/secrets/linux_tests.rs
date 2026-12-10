//! Der Schlüsselbund gegen einen nachgespielten Dienst: was geschieht, wenn er gesperrt ist, schweigt, scheitert, spät
//! doch noch tut, worum er gebeten wurde – und wenn die App dazwischen endet. Läuft überall, auch ohne D-Bus.
//!
//! Auch die Zeit ist nachgespielt: Sie vergeht nur, wenn ein Test oder der Dienst sie vergehen lässt. Keiner dieser Tests
//! wartet eine Frist ab, und keiner hängt daran, wie schnell die Maschine gerade ist.

use std::collections::{BTreeMap, BTreeSet};
use std::path::PathBuf;
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::mpsc::{Receiver, RecvTimeoutError, channel};
use std::sync::{Arc, Mutex};
use std::thread::ScopedJoinHandle;
use std::time::{Duration, Instant};

use serde_json::{Value as Json, json};

use tokio::sync::watch;

use super::super::entry::{Entry, build, parse};
use super::super::registry::Registry;
use super::super::ring::{Fault, Opener, Ring, TIMES, Times, Value};
use super::super::{
    SecretId, SecretStore, forget_all, have_saved, passphrase_key, password_key, save_password, saved_password,
    target_of,
};
use super::{Failure, Kind, Reply, SecretServiceStore, Task};
use crate::core::{Core, CoreConfig, EventSink};
use crate::profiles::Profile;

/// So lange wartet ein Test auf etwas, das gleich geschieht. Nur ein Test, der scheitert, braucht das auf.
const PATIENCE: Duration = Duration::from_secs(30);

/// Die Fristen der App. In wirklicher Zeit wartet ein Aufrufer, bis der Thread geantwortet hat.
const PLAYED: Times = Times {
    wait: PATIENCE,
    write: PATIENCE,
    change: Duration::ZERO,
    ..TIMES
};

/// Die nachgespielte Zeit.
#[derive(Clone)]
struct Time {
    begun: Instant,
    passed: Arc<watch::Sender<Duration>>,
}

impl Time {
    fn pass(&self, time: Duration) {
        self.passed.send_modify(|passed| *passed += time);
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Mood {
    Fine,
    /// Nimmt alles an und antwortet nie.
    Silent,
    /// Beantwortet alles mit einem Fehler.
    Broken,
    /// Es gibt ihn nicht.
    Absent,
}

/// Wie ein einzelner Aufruf misslingt.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Fails {
    /// Ein Fehler, und getan ist nichts.
    Undone,
    /// Ein Fehler, aber getan ist es.
    Done,
    /// Keine Antwort, und es geschieht nie.
    Never,
    /// Keine Antwort; getan wird es erst mit [`Service::deliver`].
    Late,
    /// Reißt den Thread mit, bevor es getan ist …
    DiesBefore,
    /// … oder danach.
    DiesAfter,
}

const ALL_FAILS: [Fails; 6] = [
    Fails::Undone,
    Fails::Done,
    Fails::Never,
    Fails::Late,
    Fails::DiesBefore,
    Fails::DiesAfter,
];

struct Played {
    items: BTreeMap<String, String>,
    locked: bool,
    /// Findet gesperrt nichts, statt es zu sagen.
    hides: bool,
    mood: Mood,
    /// So lange dauert jeder Aufruf.
    delay: Duration,
    /// Die Zeit springt so weit, während der eigene Thread nicht drankommt.
    stall: Duration,
    /// Was der Benutzer auf die Frage nach dem Entsperren antwortet.
    answer: Option<bool>,
    /// Alles, was geschah, als `verb schlüssel`.
    calls: Vec<String>,
    /// Aufrufe, die so beginnen, misslingen.
    fails: Vec<(String, Fails)>,
    /// Aufrufe, die so beginnen, warten, bis das wieder leer ist.
    holds: Vec<String>,
    /// An welcher Stelle ein Kern anhält – vor oder nach einem seiner Aufrufe, der Reihe nach –, und welche gerade stehen.
    stops: BTreeMap<u32, usize>,
    stopped: BTreeSet<u32>,
    undelivered: Vec<(String, String)>,
    /// Sperrt sich vor dem Aufruf, der so beginnt.
    locks_before: Option<String>,
    /// Nimmt nichts mehr an, bis neu verbunden wird.
    forgets_connections: bool,
    /// Schlüssel, deren Geheimnis sich nicht entschlüsseln lässt.
    garbled: Vec<String>,
    /// Der Dienst läuft, aber es gibt (noch) keinen Standard-Schlüsselbund – ein frischer Benutzer mit automatischer Anmeldung.
    no_default: bool,
}

/// Der nachgespielte Dienst, wie ihn ein Kern sieht; jede Kopie ist derselbe Dienst.
#[derive(Clone)]
struct Service {
    played: Arc<Mutex<Played>>,
    time: Time,
    /// Welcher Kern fragt.
    who: u32,
}

impl Service {
    fn change<T>(&self, change: impl FnOnce(&mut Played) -> T) -> T {
        change(&mut self.played.lock().unwrap_or_else(|poisoned| poisoned.into_inner()))
    }

    fn has(&self, key: &str) -> bool {
        self.change(|played| played.items.contains_key(key))
    }

    fn called(&self, what: &str) -> bool {
        self.change(|played| played.calls.iter().any(|call| call.starts_with(what)))
    }

    /// Der Dienst tut, was er lange schuldig blieb.
    fn deliver(&self) {
        self.change(|played| {
            played.items.extend(std::mem::take(&mut played.undelivered));
            played.fails.clear();
        });
    }

    /// Die Zeit vergeht, und wer darauf wartet, kommt jedes Mal dran.
    async fn spend(&self, time: Duration) {
        let mut left = time;
        while !left.is_zero() {
            let step = left.min(TIMES.tick);
            self.time.pass(step);
            tokio::task::yield_now().await;
            left -= step;
        }
    }

    async fn never(&self) -> ! {
        loop {
            self.spend(TIMES.tick).await;
        }
    }

    /// Eine Stelle, an der ein anderer Kern dazwischenkommen kann.
    async fn may_stop(&self) {
        self.change(|played| {
            if let Some(left) = played.stops.get_mut(&self.who) {
                match left.checked_sub(1) {
                    Some(fewer) => *left = fewer,
                    None => {
                        played.stops.remove(&self.who);
                        played.stopped.insert(self.who);
                    }
                }
            }
        });
        while self.change(|played| played.stopped.contains(&self.who)) {
            tokio::time::sleep(Duration::from_millis(1)).await;
        }
    }

    /// Was jedem Aufruf vorausgeht.
    async fn call(&self, what: &str) -> Result<(), Fault> {
        let (mood, delay, stall) = self.change(|played| {
            played.calls.push(what.to_owned());
            if played
                .locks_before
                .as_ref()
                .is_some_and(|before| what.starts_with(before))
            {
                (played.locked, played.locks_before) = (true, None);
            }

            (played.mood, played.delay, std::mem::take(&mut played.stall))
        });
        while self.change(|played| played.holds.iter().any(|held| what.starts_with(held))) {
            tokio::time::sleep(Duration::from_millis(1)).await;
        }

        self.may_stop().await;
        self.spend(delay).await;
        if !stall.is_zero() {
            self.time.pass(stall);
            tokio::task::yield_now().await;
        }

        match mood {
            Mood::Fine => {}
            Mood::Silent => self.never().await,
            Mood::Broken => return Err(Fault::Broken),
            Mood::Absent => return Err(Fault::Absent),
        }

        if what != "open" && self.change(|played| played.no_default) {
            return Err(Fault::Absent);
        }

        if what == "open" {
            self.change(|played| played.forgets_connections = false);
        } else if self.change(|played| played.forgets_connections) {
            return Err(Fault::Broken);
        }

        Ok(())
    }

    /// Ein Aufruf samt dem, was er tut – und wie er misslingt.
    async fn act<T>(&self, what: String, act: impl FnOnce(&mut Played) -> Result<T, Fault>) -> Result<T, Fault> {
        self.call(&what).await?;
        let fails = self.change(|played| {
            let found = played.fails.iter().find(|(prefix, _)| what.starts_with(prefix));
            found.map(|(_, fails)| *fails)
        });
        match fails {
            None => {
                let outcome = self.change(act);
                self.may_stop().await;
                outcome
            }
            Some(Fails::Undone) => Err(Fault::Broken),
            Some(Fails::Done) => self.change(act).and(Err(Fault::Broken)),
            Some(Fails::Never | Fails::Late) => self.never().await,
            Some(Fails::DiesBefore) => panic!("the played service takes the thread down"),
            Some(Fails::DiesAfter) => {
                let _ = self.change(act);
                panic!("the played service takes the thread down")
            }
        }
    }
}

impl Opener for Service {
    type Ring = Self;

    async fn open(&self) -> Result<Self, Fault> {
        self.act("open".to_owned(), |_| Ok(())).await?;
        Ok(self.clone())
    }

    fn now(&self) -> Instant {
        self.time.begun + *self.time.passed.borrow()
    }

    async fn sleep_until(&self, when: Instant) {
        let mut passed = self.time.passed.subscribe();
        let _ = passed.wait_for(|passed| self.time.begun + *passed >= when).await;
    }
}

/// Gesperrt liest und ändert niemand etwas.
fn unlocked(played: &Played) -> Result<(), Fault> {
    if played.locked { Err(Fault::Locked) } else { Ok(()) }
}

impl Ring for Service {
    async fn is_locked(&self) -> Result<bool, Fault> {
        self.act("locked".to_owned(), |played| Ok(played.locked)).await
    }

    async fn unlock(&self) -> Result<(), Fault> {
        self.change(|played| played.calls.push("unlock".to_owned()));
        loop {
            match self.change(|played| played.answer) {
                Some(true) => {
                    self.change(|played| played.locked = false);
                    return Ok(());
                }
                Some(false) => {
                    self.change(|played| played.calls.push("declined".to_owned()));
                    return Err(Fault::Broken);
                }
                None => tokio::time::sleep(Duration::from_millis(1)).await,
            }
        }
    }

    async fn read(&self, key: &str) -> Result<Vec<Value>, Fault> {
        self.act(format!("read {key}"), |played| {
            if played.locked && played.hides {
                return Ok(Vec::new());
            }

            unlocked(played)?;
            if played.garbled.iter().any(|garbled| garbled == key) {
                return Err(Fault::Broken);
            }

            let found = played.items.get(key);
            Ok(found
                .map(|value| Value::new(value.clone().into_bytes()))
                .into_iter()
                .collect())
        })
        .await
    }

    async fn write(&self, key: &str, _label: &str, value: &str) -> Result<(), Fault> {
        let what = format!("write {key}");
        let item = (key.to_owned(), value.to_owned());
        self.change(|played| {
            if played
                .fails
                .iter()
                .any(|(prefix, fails)| *fails == Fails::Late && what.starts_with(prefix))
            {
                played.undelivered.push(item.clone());
            }
        });
        self.act(what, |played| {
            unlocked(played)?;
            played.items.insert(item.0, item.1);
            Ok(())
        })
        .await
    }

    /// Wie beim echten: erst ansehen, dann löschen, was unter diesem Pfad liegt – auch, wenn es inzwischen ersetzt ist.
    async fn remove(&self, key: &str, id: SecretId) -> Result<bool, Fault> {
        let mine = |played: &mut Played| {
            if played.locked && played.hides {
                return Ok(false);
            }

            unlocked(played)?;
            let found = played.items.get(key);
            Ok(found.is_some_and(|value| parse(value.as_bytes()).is_some_and(|entry| entry.id == id)))
        };
        if !self.act(format!("find {key}"), mine).await? {
            return Ok(false);
        }

        let delete = |played: &mut Played| unlocked(played).map(|()| played.items.remove(key).is_some());
        self.act(format!("remove {key}"), delete).await
    }
}

/// Ein Dienst und ein Datenordner; darüber beginnt die App, so oft ein Test es will.
struct Stage {
    service: Service,
    directory: PathBuf,
    cores: AtomicU32,
}

impl Stage {
    fn new() -> Self {
        Self::over(Service {
            played: Arc::new(Mutex::new(Played {
                items: BTreeMap::new(),
                locked: false,
                hides: false,
                mood: Mood::Fine,
                delay: Duration::ZERO,
                stall: Duration::ZERO,
                answer: None,
                calls: Vec::new(),
                fails: Vec::new(),
                holds: Vec::new(),
                stops: BTreeMap::new(),
                stopped: BTreeSet::new(),
                undelivered: Vec::new(),
                locks_before: None,
                forgets_connections: false,
                garbled: Vec::new(),
                no_default: false,
            })),
            time: Time {
                begun: Instant::now(),
                passed: Arc::new(watch::channel(Duration::ZERO).0),
            },
            who: 0,
        })
    }

    /// Ein eigener Datenordner über einem Dienst, den es schon gibt.
    fn over(service: Service) -> Self {
        static COUNTER: AtomicU32 = AtomicU32::new(0);
        let name = format!(
            "nexus-keyring-{}-{}",
            std::process::id(),
            COUNTER.fetch_add(1, Ordering::Relaxed)
        );
        // Im Speicher, wenn es geht: Jeder Schritt wartet sonst auf die Platte, und es sind viele.
        let memory = Some(PathBuf::from("/dev/shm")).filter(|memory| memory.is_dir());
        let directory = memory.unwrap_or_else(std::env::temp_dir).join(name);
        std::fs::create_dir_all(&directory).unwrap();
        Self {
            service,
            directory,
            cores: AtomicU32::new(0),
        }
    }

    /// Wie [`Self::new`], und ein früherer Lauf hat zu `p1` ein Passwort gespeichert.
    fn with_password(secret: &str) -> (Self, Profile) {
        let (stage, web) = (Self::new(), profile("p1", "web.example"));
        stage.saved_before(&web, secret);
        (stage, web)
    }

    fn saved_before(&self, profile: &Profile, secret: &str) -> SecretId {
        let (key, id) = (password_key(&profile.id), super::super::entry::new_id().unwrap());
        let target = target_of(profile);
        let value = build(&Entry {
            id,
            target: &target,
            secret,
        });
        self.registry().begin(&key, id).unwrap();
        assert!(self.registry().commit(&key, id).unwrap());
        let value = value.unwrap().as_str().to_owned();
        self.service.change(|played| played.items.insert(key, value));
        id
    }

    fn file(&self) -> PathBuf {
        self.directory.join("keyring.json")
    }

    fn registry(&self) -> Registry {
        Registry::new(&self.file(), PATIENCE, PATIENCE)
    }

    fn start(&self) -> SecretServiceStore {
        let who = self.cores.fetch_add(1, Ordering::Relaxed);
        let service = Service {
            who,
            ..self.service.clone()
        };
        SecretServiceStore::start(service, PLAYED, &self.file())
    }

    /// Die App endet: Danach gibt es auch ihren Thread nicht mehr.
    fn end(&self, store: SecretServiceStore) {
        let thread = Arc::downgrade(&store.shared);
        drop(store);
        eventually("the thread ends", || thread.strong_count() == 0);
    }

    /// Was nach einem Neustart gilt, wenn alles, was nebenher zu tun ist, getan ist.
    fn after_a_restart(&self, profile: &Profile) -> Option<String> {
        let store = self.start();
        settle(&store);
        let saved = saved_password(&store, profile);
        self.end(store);
        saved
    }

    /// Macht, dass sich die Datei nicht schreiben lässt (auch für root nicht).
    fn forbid_writing(&self) {
        std::fs::create_dir(self.file().with_extension("tmp")).unwrap();
    }

    fn allow_writing(&self) {
        std::fs::remove_dir(self.file().with_extension("tmp")).unwrap();
    }

    fn fails(&self, what: &str, fails: Fails) {
        self.service
            .change(|played| played.fails = vec![(what.to_owned(), fails)]);
    }

    fn lock(&self, answer: Option<bool>) {
        self.service
            .change(|played| (played.locked, played.answer) = (true, answer));
    }

    fn nothing_is_due(&self) -> bool {
        self.registry().due().is_empty()
    }

    /// Was immer gelten muss, wenn niemand mehr etwas zu tun hat: Alles, was im Schlüsselbund liegt, gilt, und alles, was
    /// gilt, liegt dort.
    fn is_tidy(&self, when: &str) {
        let items = self.service.change(|played| played.items.clone());
        for key in [password_key("p1"), passphrase_key("p1")] {
            let found = items
                .get(&key)
                .map(|value| parse(value.as_bytes()).expect("an entry").id);
            assert_eq!(found, self.registry().valid(&key), "{when}: {key}");
        }
    }
}

impl Drop for Stage {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.directory);
    }
}

fn profile(id: &str, host: &str) -> Profile {
    Profile {
        id: id.to_owned(),
        host: host.to_owned(),
        user: "deploy".to_owned(),
        port: 22,
        ..Profile::default()
    }
}

fn save_task(profile: &Profile, secret: &str) -> Task {
    Task::Save {
        key: password_key(&profile.id),
        label: "label".to_owned(),
        target: target_of(profile),
        secret: zeroize::Zeroizing::new(secret.to_owned()),
    }
}

/// Wartet, bis der Thread nebenher nichts mehr zu tun hat.
fn settle(store: &SecretServiceStore) {
    let _ = answered(&store.send(Task::Settle).0);
}

/// Die Antwort des Threads; `None`: Es gibt ihn nicht mehr. Bleibt sie aus, scheitert der Test, statt zu hängen.
#[track_caller]
fn answered<T>(receiver: &Receiver<T>) -> Option<T> {
    match receiver.recv_timeout(PATIENCE) {
        Err(RecvTimeoutError::Timeout) => panic!("no answer"),
        answer => answer.ok(),
    }
}

/// Was ein Thread des Tests ergab – mit derselben Geduld.
#[track_caller]
fn joined<T>(thread: ScopedJoinHandle<'_, T>) -> T {
    eventually("the thread ends", || thread.is_finished());
    thread.join().unwrap()
}

#[track_caller]
fn eventually(what: &str, holds: impl Fn() -> bool) {
    let begun = Instant::now();
    while !holds() {
        assert!(begun.elapsed() < PATIENCE, "{what}");
        std::thread::sleep(Duration::from_millis(1));
    }
}

fn persistent(store: &SecretServiceStore) -> bool {
    *store.persistent().unwrap().borrow()
}

fn lent_id(store: &SecretServiceStore, profile: &Profile) -> Option<SecretId> {
    let target = target_of(profile);
    let saved = store.saved_password(profile, &|| Some(target.clone()));
    saved.unwrap().and_then(|saved| saved.id)
}

fn listed(store: &SecretServiceStore, profile: &Profile) -> bool {
    have_saved(store, std::slice::from_ref(profile)) == [true]
}

// Was gilt: die Kennung, die jetzt in der Datei steht, und das Ziel. Nichts sonst.

#[test]
fn a_password_comes_back_after_a_restart_and_only_for_its_target() {
    let (stage, web) = (Stage::new(), profile("p1", "web.example"));
    let store = stage.start();
    save_password(&store, &web, "label", "geheim").unwrap();
    store.set(&passphrase_key("p1"), "label", "sesam\n").unwrap();
    assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"));
    stage.is_tidy("saved");
    stage.end(store);

    let store = stage.start();
    assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"));
    assert_eq!(store.get(&passphrase_key("p1")).as_deref(), Some("sesam\n"));
    assert_eq!(store.saved_passphrase("p1").unwrap().secret, "sesam\n");
    assert_eq!(saved_password(&store, &profile("p2", "web.example")), None);
    // Weder Passwort noch Ziel stehen in der Datei.
    let file = std::fs::read_to_string(stage.file()).unwrap();
    assert!(file.contains("password:p1"), "{file}");
    for hidden in ["geheim", "sesam", "web.example", "deploy", "label"] {
        assert!(!file.contains(hidden), "{file}");
    }

    let moved = profile("p1", "moved.example");
    assert_eq!(saved_password(&store, &moved), None);
    // Vergessen: Es kommt auch nicht wieder, wenn das Profil zurückgestellt wird.
    assert_eq!(saved_password(&store, &web), None);
    assert!(listed(&store, &web), "the passphrase is still there");
    assert!(!stage.service.has("password:p1") && stage.service.has("passphrase:p1"));
    stage.is_tidy("forgotten");
}

#[test]
fn an_entry_with_another_id_is_not_lent_and_takes_nothing_away() {
    let changes: [fn(&str) -> String; 5] = [
        |entry| {
            let (header, rest) = entry.split_at(entry.lines().next().unwrap().len() + 1);
            let other = if rest.starts_with('0') { '1' } else { '0' };
            format!("{header}{other}{}", &rest[1..])
        },
        |entry| entry.replacen("nexusssh-secret 1", "nexusssh-secret 2", 1),
        |entry| entry.trim_end_matches("\ngeheim").to_owned(),
        |_| "geheim".to_owned(),
        |_| String::new(),
    ];
    for change in changes {
        let (stage, web) = Stage::with_password("geheim");
        let foreign = stage.service.change(|played| {
            let value = played.items.get_mut("password:p1").unwrap();
            *value = change(value);
            value.clone()
        });
        let store = stage.start();
        assert!(listed(&store, &web), "the list does not ask the keyring");
        assert_eq!(saved_password(&store, &web), None, "{foreign:?}");
        assert!(listed(&store, &web), "{foreign:?}");
        settle(&store);
        let left = stage.service.change(|played| played.items.remove("password:p1"));
        assert_eq!(left, Some(foreign), "what is not ours is not removed");
    }
}

#[test]
fn nothing_in_the_keyring_says_nothing_about_what_is_valid() {
    // Ein anderer Standard-Schlüsselbund, ein zurückgesetzter: Es wird nichts verliehen, und nichts ist verloren.
    let (stage, web) = Stage::with_password("geheim");
    let store = stage.start();
    let items = stage.service.change(|played| std::mem::take(&mut played.items));
    assert_eq!(saved_password(&store, &web), None);
    assert!(listed(&store, &web));
    stage.service.change(|played| played.items = items);
    assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"));

    stage.service.change(|played| played.items.clear());
    assert_eq!(forget_all(&store, "p1"), Ok(()));
    assert!(!listed(&store, &web) && stage.nothing_is_due());
    save_password(&store, &web, "label", "neu").unwrap();
    assert_eq!(saved_password(&store, &web).as_deref(), Some("neu"));
}

#[test]
fn locked_between_two_calls_is_not_nothing() {
    for hides in [false, true] {
        let (stage, web) = Stage::with_password("geheim");
        let store = stage.start();
        stage.service.change(|played| {
            played.hides = hides;
            played.locks_before = Some("read".to_owned());
        });
        assert_eq!(saved_password(&store, &web), None);
        stage.service.change(|played| played.locked = false);
        assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"), "{hides}");
    }
}

#[test]
fn what_cannot_be_decrypted_is_neither_nothing_nor_a_reason_to_delete() {
    let (stage, web) = Stage::with_password("geheim");
    let store = stage.start();
    stage
        .service
        .change(|played| played.garbled = vec!["password:p1".to_owned()]);
    assert_eq!(saved_password(&store, &web), None);
    assert!(listed(&store, &web));
    stage.service.change(|played| played.garbled.clear());
    assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"));
}

#[test]
fn a_missing_or_broken_file_means_that_nothing_is_valid() {
    for text in [None, Some(""), Some("{"), Some(r#"{"version":2,"secrets":[]}"#)] {
        let (stage, web) = Stage::with_password("geheim");
        match text {
            Some(text) => std::fs::write(stage.file(), text).unwrap(),
            None => std::fs::remove_file(stage.file()).unwrap(),
        }

        let store = stage.start();
        assert_eq!(saved_password(&store, &web), None);
        assert!(!listed(&store, &web));
        assert!(
            !stage.service.called("read"),
            "the keyring is not even asked: {:?}",
            stage.service.change(|played| played.calls.clone())
        );
        // Ob es etwas zu löschen gab, sagt eine kaputte Datei nicht, also ist es nicht zugesagt. Eine fehlende ist davon
        // nicht zu unterscheiden, dass nie etwas gespeichert war.
        assert_eq!(forget_all(&store, "p1").is_err(), text.is_some(), "{text:?}");
        assert_eq!(std::fs::read_to_string(stage.file()).ok().as_deref(), text);
        save_password(&store, &web, "label", "neu").unwrap();
        assert_eq!(saved_password(&store, &web).as_deref(), Some("neu"));
        assert_eq!(forget_all(&store, "p1"), Ok(()));
    }
}

#[test]
fn a_data_folder_from_a_backup_lends_nothing_that_was_replaced_and_deletes_nothing_newer() {
    let (stage, web) = Stage::with_password("alt");
    let while_valid = std::fs::read(stage.file()).unwrap();
    stage.lock(None);
    let store = stage.start();
    assert!(forget_all(&store, "p1").is_err());
    stage.end(store);
    let while_due = std::fs::read(stage.file()).unwrap();
    stage.service.change(|played| played.locked = false);
    for backup in [&while_valid, &while_due] {
        let store = stage.start();
        save_password(&store, &web, "label", "neu").unwrap();
        settle(&store);
        stage.end(store);
        let now = std::fs::read(stage.file()).unwrap();

        std::fs::write(stage.file(), backup).unwrap();
        let store = stage.start();
        settle(&store);
        assert_eq!(saved_password(&store, &web), None);
        settle(&store);
        stage.end(store);
        assert!(stage.service.has("password:p1"), "nothing newer is deleted");
        std::fs::write(stage.file(), now).unwrap();
        assert_eq!(stage.after_a_restart(&web).as_deref(), Some("neu"));
    }
}

#[test]
fn two_data_folders_with_the_same_profile_share_a_keyring_but_not_their_passwords() {
    let (ours, web) = Stage::with_password("unser");
    let theirs = Stage::over(ours.service.clone());
    let (a, b) = (ours.start(), theirs.start());
    assert_eq!(saved_password(&b, &web), None, "what they never saved");
    assert_eq!(forget_all(&b, "p1"), Ok(()));
    assert_eq!(saved_password(&a, &web).as_deref(), Some("unser"));

    // Es gibt nur einen Eintrag: Speichert der andere, ist unserer ersetzt, und das fällt auf.
    save_password(&b, &web, "label", "ihres").unwrap();
    assert_eq!(saved_password(&a, &web), None);
    assert_eq!(forget_all(&a, "p1"), Ok(()));
    settle(&a);
    assert_eq!(saved_password(&b, &web).as_deref(), Some("ihres"));
    theirs.is_tidy("theirs");
}

#[test]
fn a_profile_that_comes_back_with_its_id_gets_nothing_that_was_deleted_but_keeps_what_is_saved_anew() {
    // Ein Import bringt Profile mit ihrer Kennung zurück, mit demselben Ziel – auch, solange nicht gelöscht werden kann.
    let (stage, web) = Stage::with_password("alt");
    stage.fails("remove", Fails::Undone);
    let store = stage.start();
    assert!(forget_all(&store, "p1").is_err());
    assert_eq!(saved_password(&store, &web), None);
    assert!(!listed(&store, &web));
    stage.service.change(|played| played.fails.clear());
    save_password(&store, &web, "label", "neu").unwrap();
    settle(&store);
    assert_eq!(saved_password(&store, &web).as_deref(), Some("neu"));
    stage.end(store);
    assert_eq!(stage.after_a_restart(&web).as_deref(), Some("neu"));
    stage.is_tidy("saved anew");
}

#[test]
fn no_decision_reads_a_date() {
    // Was gilt, hängt an keiner Uhr. Fristen gehen nach einer, die nur vorwärts läuft und kein Datum kennt; hier ist sie
    // nachgespielt, und wie weit sie springt, ändert nichts.
    for source in [
        include_str!("linux.rs"),
        include_str!("registry.rs"),
        include_str!("ring.rs"),
        include_str!("entry.rs"),
    ] {
        for word in ["SystemTime", "UNIX_EPOCH", "unix_now", "get_modified", "get_created"] {
            assert!(!source.contains(word), "{word}");
        }
    }

    let (stage, web) = Stage::with_password("geheim");
    stage.lock(None);
    let store = stage.start();
    assert!(forget_all(&store, "p1").is_err());
    stage.end(store);
    stage.service.change(|played| played.locked = false);
    stage.service.time.pass(Duration::from_secs(400 * 24 * 3600));
    assert_eq!(stage.after_a_restart(&web), None);
    stage.is_tidy("much later");
}

// Löschen: Was gelöscht werden soll, gilt sofort nicht mehr – und wird gelöscht, oder es wird gesagt.

#[test]
fn deleting_needs_no_keyring_to_take_effect() {
    for mood in [Mood::Silent, Mood::Broken] {
        let (stage, web) = Stage::with_password("geheim");
        let (a, b) = (stage.start(), stage.start());
        assert_eq!(saved_password(&b, &web).as_deref(), Some("geheim"));
        stage.service.change(|played| played.mood = mood);
        assert!(forget_all(&a, "p1").is_err(), "it was not removed, and that is said");
        assert!(!listed(&a, &web) && !listed(&b, &web));
        // Noch liegt es da, und der andere Prozess fragt nicht einmal danach.
        stage.service.change(|played| {
            played.mood = Mood::Fine;
            played.calls.clear();
        });
        assert!(stage.service.has("password:p1"));
        assert_eq!(saved_password(&b, &web), None);
        assert!(!stage.service.called("read"));
    }
}

#[test]
fn what_was_revoked_while_it_was_being_read_is_not_lent() {
    let (stage, web) = Stage::with_password("geheim");
    let (a, b) = (stage.start(), stage.start());
    stage.service.change(|played| played.holds = vec!["read".to_owned()]);
    std::thread::scope(|scope| {
        let reading = scope.spawn(|| saved_password(&a, &web));
        eventually("it is being read", || stage.service.called("read"));
        stage.fails("remove", Fails::Undone);
        assert!(forget_all(&b, "p1").is_err());
        stage.service.change(|played| played.holds.clear());
        assert_eq!(joined(reading), None);
    });
}

#[test]
fn deleted_while_the_question_is_open_then_declined_then_unlocked_when_needed_at_the_next_start() {
    let (stage, web) = Stage::with_password("geheim");
    stage.lock(None);
    let store = stage.start();
    assert!(
        forget_all(&store, "p1").is_err(),
        "it was not removed, and that is said"
    );
    stage.service.change(|played| played.answer = Some(false));
    eventually("declined", || store.shared.session_only());
    assert!(forget_all(&store, "p1").is_err(), "declined: still not removed");
    stage.end(store);
    assert!(stage.service.has("password:p1"));

    stage.lock(Some(true));
    let store = stage.start();
    store.soon_needed();
    eventually("unlocked", || persistent(&store));
    assert_eq!(saved_password(&store, &web), None);
    settle(&store);
    assert!(stage.nothing_is_due());
    stage.is_tidy("unlocked");
}

#[test]
fn what_could_not_be_removed_is_removed_at_the_next_start() {
    for passphrase in [false, true] {
        let (stage, web) = Stage::with_password("geheim");
        let store = stage.start();
        if passphrase {
            store.set(&passphrase_key("p1"), "label", "sesam").unwrap();
        }

        stage.lock(Some(false));
        assert!(forget_all(&store, "p1").is_err());
        stage.end(store);
        stage.service.change(|played| played.locked = false);
        assert_eq!(stage.after_a_restart(&web), None);
        assert!(stage.nothing_is_due());
        assert!(stage.service.change(|played| played.items.is_empty()));
    }
}

#[test]
fn what_could_not_be_removed_is_removed_after_the_next_job_that_works() {
    let (stage, web) = Stage::with_password("geheim");
    let other = profile("p2", "other.example");
    stage.fails("remove", Fails::Undone);
    let store = stage.start();
    assert!(forget_all(&store, "p1").is_err());
    assert_eq!(saved_password(&store, &web), None);
    stage.service.change(|played| played.fails.clear());
    save_password(&store, &other, "label", "anders").unwrap();
    settle(&store);
    assert!(stage.nothing_is_due());
    stage.is_tidy("after the next job");
    assert_eq!(saved_password(&store, &other).as_deref(), Some("anders"));
}

#[test]
fn a_job_that_works_brings_back_a_deletion_that_failed_just_before() {
    // Das erste Löschen ist schon gescheitert, das zweite steht noch an; jetzt kommt ein Auftrag dazwischen, der klappt.
    let (stage, _) = Stage::with_password("geheim");
    stage.saved_before(&profile("p2", "other.example"), "anders");
    stage.lock(None);
    let store = Arc::new(stage.start());
    assert!(forget_all(&*store, "p1").is_err());
    assert!(forget_all(&*store, "p2").is_err());
    stage.fails("remove password:p1", Fails::Undone);
    stage.service.change(|played| {
        played.holds = vec!["remove password:p2".to_owned()];
        played.answer = Some(true);
    });
    eventually("the second deletion is on its way", || {
        stage.service.called("remove password:p2")
    });
    let saving = store.send(save_task(&profile("p3", "third.example"), "drittes")).0;
    stage
        .service
        .change(|played| (played.fails, played.holds) = (Vec::new(), Vec::new()));
    assert!(matches!(answered(&saving).unwrap(), Ok(Reply::Done)));
    settle(&store);
    assert!(stage.nothing_is_due());
    stage.is_tidy("after both");
}

#[test]
fn a_service_that_rested_gets_the_deletion_afterwards() {
    let (stage, web) = Stage::with_password("geheim");
    let store = stage.start();
    stage.service.change(|played| played.mood = Mood::Silent);
    assert!(forget_all(&store, "p1").is_err());
    assert!(!persistent(&store));
    stage.service.change(|played| played.mood = Mood::Fine);
    settle(&store);
    assert!(stage.service.has("password:p1"), "it rests");
    stage.service.time.pass(TIMES.rest);
    eventually("removed once it answers again", || stage.nothing_is_due());
    eventually("told", || persistent(&store));
    stage.is_tidy("rested");
    assert_eq!(saved_password(&store, &web), None);
}

#[test]
fn when_the_thread_dies_nothing_is_lent_or_kept_and_deletions_wait_for_the_next_start() {
    let (stage, web) = Stage::with_password("geheim");
    let store = stage.start();
    stage.fails("read", Fails::DiesBefore);
    assert_eq!(saved_password(&store, &web), None);
    eventually("told", || !persistent(&store));
    stage.service.change(|played| played.fails.clear());
    assert_eq!(saved_password(&store, &web), None);
    assert!(save_password(&store, &web, "label", "neu").is_err());
    assert!(
        listed(&store, &web),
        "a save that never began does not cost the old one"
    );
    assert!(forget_all(&store, "p1").is_err());
    assert!(!listed(&store, &web));
    stage.end(store);
    assert_eq!(stage.after_a_restart(&web), None);
    assert!(stage.nothing_is_due());
    stage.is_tidy("next start");
}

#[test]
fn without_a_file_to_write_a_deletion_succeeds_only_if_the_entry_is_gone() {
    // Geht weder das eine noch das andere, ist nichts geschehen, und das wird gesagt.
    let (stage, web) = Stage::with_password("geheim");
    let store = stage.start();
    stage.forbid_writing();
    for (what, fails) in [("remove", Fails::Undone), ("remove", Fails::Never)] {
        stage.fails(what, fails);
        assert!(forget_all(&store, "p1").is_err(), "{fails:?}");
        assert!(listed(&store, &web), "nothing claims that it is gone");
        stage.service.change(|played| played.fails.clear());
        stage.service.time.pass(TIMES.rest);
        assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"), "{fails:?}");
    }

    // Liegt dort nichts, gilt es aber weiter: auch das ist kein Erfolg.
    let items = stage.service.change(|played| std::mem::take(&mut played.items));
    assert!(forget_all(&store, "p1").is_err());
    stage.service.change(|played| played.items = items);

    assert_eq!(forget_all(&store, "p1"), Ok(()));
    assert!(!stage.service.has("password:p1"));
    assert_eq!(saved_password(&store, &web), None);
    stage.allow_writing();
    assert_eq!(saved_password(&store, &web), None);
    assert_eq!(forget_all(&store, "p1"), Ok(()));
    assert!(stage.nothing_is_due());
}

#[test]
fn a_data_folder_that_takes_no_locks_still_lends_and_deletes() {
    let (stage, web) = Stage::with_password("geheim");
    for name in ["lock", "change.lock"] {
        let lock = stage.file().with_extension(name);
        let _ = std::fs::remove_file(&lock);
        std::fs::create_dir(lock).unwrap();
    }

    let store = stage.start();
    assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"));
    assert!(save_password(&store, &web, "label", "neu").is_err());
    assert!(!stage.service.called("write"));
    assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"));
    assert_eq!(forget_all(&store, "p1"), Ok(()));
    assert!(!stage.service.has("password:p1"));
}

#[test]
fn forgetting_what_was_never_saved_asks_nobody() {
    let stage = Stage::new();
    for mood in [Mood::Fine, Mood::Silent] {
        let store = stage.start();
        stage.service.change(|played| {
            played.mood = mood;
            played.calls.clear();
        });
        assert_eq!(forget_all(&store, "p1"), Ok(()));
        assert!(!stage.service.called(""));
        stage.service.change(|played| played.mood = Mood::Fine);
        stage.end(store);
    }
}

#[test]
fn a_rejected_secret_is_only_forgotten_while_it_is_the_same() {
    let (stage, web) = Stage::with_password("alt");
    let store = stage.start();
    let old = lent_id(&store, &web);
    save_password(&store, &web, "label", "neu").unwrap();
    assert_eq!(store.reject(Kind::Password, "p1", old), Ok(()));
    assert_eq!(saved_password(&store, &web).as_deref(), Some("neu"));
    let new = lent_id(&store, &web);
    assert_eq!(store.reject(Kind::Password, "p1", new), Ok(()));
    assert_eq!(saved_password(&store, &web), None);
    stage.is_tidy("rejected");

    store.set(&passphrase_key("p1"), "label", "sesam").unwrap();
    let old = store.saved_passphrase("p1").unwrap().id;
    store.set(&passphrase_key("p1"), "label", "anders").unwrap();
    assert_eq!(store.reject(Kind::Passphrase, "p1", old), Ok(()));
    assert_eq!(store.get(&passphrase_key("p1")).as_deref(), Some("anders"));
    let new = store.saved_passphrase("p1").unwrap().id;
    // Lässt es sich noch nicht löschen, wird auch das gesagt; gelten tut es nicht mehr.
    stage.fails("remove", Fails::Undone);
    assert!(store.reject(Kind::Passphrase, "p1", new).is_err());
    assert_eq!(store.get(&passphrase_key("p1")), None);
}

#[test]
fn an_old_copy_of_the_profile_does_not_take_the_new_password_away() {
    // Eine Sitzung hält das Profil, wie es beim Öffnen war; inzwischen zeigt es woandershin, und dafür ist gespeichert.
    let stage = Stage::new();
    let (old, new) = (profile("p1", "old.example"), profile("p1", "new.example"));
    let store = stage.start();
    save_password(&store, &new, "label", "neu").unwrap();
    let lent = |current: Option<&Profile>| {
        let saved = store.saved_password(&old, &|| current.map(target_of));
        saved.map(|saved| saved.map(|saved| saved.secret))
    };
    assert_eq!(lent(Some(&new)), Ok(None));
    // Das Profil gibt es nicht mehr: Darüber entscheidet, wer es gelöscht hat.
    assert_eq!(lent(None), Ok(None));
    assert_eq!(saved_password(&store, &new).as_deref(), Some("neu"));

    // Passt es auch zum gespeicherten Profil nicht, wird es vergessen – und was dabei liegen bleibt, gesagt.
    stage.fails("remove", Fails::Undone);
    assert!(lent(Some(&old)).is_err());
    assert_eq!(saved_password(&store, &new), None);
}

#[test]
fn forgetting_for_another_target_spares_what_was_saved_meanwhile() {
    let (stage, web) = Stage::with_password("alt");
    let store = stage.start();
    let moved = profile("p1", "moved.example");
    let target = target_of(&moved);
    // Genau zwischen dem Lesen und dem Vergessen wird neu gespeichert.
    let saved = store.saved_password(&moved, &|| {
        save_password(&store, &web, "label", "neu").unwrap();
        Some(target.clone())
    });
    assert!(saved.unwrap().is_none());
    assert_eq!(saved_password(&store, &web).as_deref(), Some("neu"));
}

// Speichern: Erst der Eintrag, dann gilt er. Was als „nicht gespeichert“ gemeldet ist, gilt nie.

/// Was gilt, nachdem ein Speichern gescheitert ist – und verspätet doch noch geschieht, zu jedem Zeitpunkt danach.
fn a_failed_save_never_counts(stage: &Stage, store: SecretServiceStore, deliver_at: u32, what: &str) {
    let web = profile("p1", "web.example");
    let deliver = |at| {
        if at == deliver_at {
            stage.service.deliver();
        }
    };
    let not_new = |saved: Option<String>| assert_ne!(saved.as_deref(), Some("neu"), "{what}");
    deliver(0);
    stage
        .service
        .change(|played| played.fails.retain(|(_, fails)| *fails == Fails::Late));
    not_new(saved_password(&store, &web));
    stage.service.time.pass(TIMES.rest);
    not_new(saved_password(&store, &web));
    settle(&store);
    deliver(1);
    not_new(saved_password(&store, &web));
    stage.end(store);
    deliver(2);
    stage.service.change(|played| played.fails.clear());

    let store = stage.start();
    settle(&store);
    deliver(3);
    not_new(saved_password(&store, &web));
    save_password(&store, &web, "label", "neuer").unwrap();
    settle(&store);
    deliver(4);
    not_new(saved_password(&store, &web));
    settle(&store);
    stage.end(store);
    not_new(stage.after_a_restart(&web));
    // Auch der Eintrag ist weg, wann immer er kam – und ersetzte er, was inzwischen gespeichert ist, wird wieder gefragt.
    if deliver_at < 4 || stage.service.has("password:p1") {
        stage.is_tidy(what);
        assert_eq!(stage.after_a_restart(&web).as_deref(), Some("neuer"), "{what}");
    } else {
        assert!(stage.nothing_is_due(), "{what}");
    }
}

#[test]
fn what_is_reported_as_not_saved_never_counts_wherever_it_failed_and_whenever_it_arrives() {
    for old in [None, Some("alt")] {
        for step in ["locked", "write"] {
            for fails in ALL_FAILS {
                for deliver_at in 0..if fails == Fails::Late { 5 } else { 1 } {
                    let what = format!("{old:?}, {step} {fails:?}, delivered at {deliver_at}");
                    let (stage, web) = (Stage::new(), profile("p1", "web.example"));
                    if let Some(old) = old {
                        stage.saved_before(&web, old);
                    }

                    let store = stage.start();
                    stage.fails(step, fails);
                    let told = save_password(&store, &web, "label", "neu");
                    assert!(told.is_err(), "{what}");
                    // Bevor der Eintrag ersetzt sein kann, ist nichts verloren; danach behauptet nichts mehr, es gäbe ihn.
                    let kept = step == "locked" && old.is_some();
                    assert_eq!(listed(&store, &web), kept, "{what}");
                    a_failed_save_never_counts(&stage, store, deliver_at, &what);
                }
            }
        }
    }
}

#[test]
fn a_passphrase_reported_as_not_saved_is_not_used_either() {
    let stage = Stage::new();
    let store = stage.start();
    stage.fails("write passphrase", Fails::Late);
    assert!(store.set(&passphrase_key("p1"), "label", "sesam").is_err());
    stage.service.deliver();
    stage.service.time.pass(TIMES.rest);
    assert_eq!(store.get(&passphrase_key("p1")), None);
    stage.end(store);
    let store = stage.start();
    settle(&store);
    assert_eq!(store.get(&passphrase_key("p1")), None);
    stage.is_tidy("removed");
    assert!(stage.nothing_is_due());
}

#[test]
fn a_half_finished_save_does_not_lend_the_new_password_to_the_old_target() {
    let stage = Stage::new();
    let (old, new) = (profile("p1", "old.example"), profile("p1", "new.example"));
    for fails in [Fails::Undone, Fails::Done, Fails::Late, Fails::DiesAfter] {
        stage.saved_before(&old, "alt");
        let store = stage.start();
        stage.fails("write", fails);
        assert!(save_password(&store, &new, "label", "neu").is_err());
        stage.service.deliver();
        stage.service.time.pass(TIMES.rest);
        let lent = |store: &SecretServiceStore, profile| {
            let nobody = store.saved_password(profile, &|| None);
            nobody.unwrap().map(|saved| saved.secret)
        };
        assert_eq!(lent(&store, &old), None, "{fails:?}: the password of another target");
        assert_eq!(lent(&store, &new), None, "{fails:?}: reported as not saved");
        stage.end(store);
        assert_eq!(stage.after_a_restart(&old), None, "{fails:?}");
        assert_eq!(stage.after_a_restart(&new), None, "{fails:?}");
        stage.is_tidy("half finished");
    }
}

#[test]
fn locked_at_the_last_moment_nothing_is_written_and_nothing_left_to_do() {
    let (stage, web) = Stage::with_password("alt");
    let store = stage.start();
    stage
        .service
        .change(|played| played.locks_before = Some("write".to_owned()));
    assert!(save_password(&store, &web, "label", "neu").is_err());
    assert!(!listed(&store, &web));
    stage.end(store);
    stage.service.change(|played| played.locked = false);
    assert_eq!(stage.after_a_restart(&web), None);
    assert!(stage.nothing_is_due());
    stage.is_tidy("locked");
}

#[test]
fn without_a_file_to_write_nothing_is_saved_and_the_old_one_stays() {
    let (stage, web) = Stage::with_password("alt");
    let store = stage.start();
    stage.forbid_writing();
    assert_eq!(
        save_password(&store, &web, "label", "neu"),
        Err("the data folder cannot be written".to_owned())
    );
    assert!(!stage.service.called("write"));
    assert_eq!(saved_password(&store, &web).as_deref(), Some("alt"));
    assert!(persistent(&store), "the keyring itself works");
}

#[test]
fn a_file_that_cannot_be_written_in_the_middle_of_saving_makes_nothing_valid() {
    let (stage, web) = Stage::with_password("alt");
    let store = stage.start();
    stage.service.change(|played| played.holds = vec!["write".to_owned()]);
    let (saving, _) = store.send(save_task(&web, "neu"));
    eventually("it is being saved", || stage.service.called("write"));
    stage.forbid_writing();
    stage.service.change(|played| played.holds.clear());
    assert!(answered(&saving).unwrap().is_err());
    assert_eq!(saved_password(&store, &web), None);
    assert!(!listed(&store, &web));
    settle(&store);
    assert!(!stage.service.has("password:p1"), "removed all the same");
    stage.end(store);
    stage.allow_writing();
    assert_eq!(stage.after_a_restart(&web), None);
    stage.is_tidy("writable again");
    assert!(persistent(&stage.start()));
}

#[test]
fn what_is_forgotten_while_it_is_being_saved_does_not_become_valid() {
    let (stage, web) = Stage::with_password("alt");
    let (a, b) = (stage.start(), stage.start());
    for other_process in [false, true] {
        stage.service.change(|played| played.holds = vec!["write".to_owned()]);
        stage.service.change(|played| played.calls.clear());
        let (saving, _) = a.send(save_task(&web, "neu"));
        eventually("it is being saved", || stage.service.called("write"));
        std::thread::scope(|scope| {
            let forgetting = scope.spawn(|| forget_all(if other_process { &b } else { &a }, "p1"));
            // Es gilt nicht erst, wenn der Schlüsselbund an die Reihe kommt, nicht mehr.
            eventually("it is forgotten", || {
                std::fs::read_to_string(stage.file()).unwrap().contains("late")
            });
            stage.service.change(|played| played.holds.clear());
            assert!(answered(&saving).unwrap().is_err(), "{other_process}");
            let _ = joined(forgetting);
        });
        assert_eq!(saved_password(&a, &web), None);
        settle(&a);
        settle(&b);
        stage.is_tidy("forgotten meanwhile");
        assert!(stage.nothing_is_due());
    }
}

#[test]
fn a_reader_while_it_is_being_saved_takes_nothing_away() {
    let (stage, web) = Stage::with_password("alt");
    let store = stage.start();
    let other = stage.start();
    stage.service.change(|played| played.holds = vec!["write".to_owned()]);
    let (saving, _) = store.send(save_task(&web, "neu"));
    eventually("it is being saved", || stage.service.called("write"));
    // Einer im selben Prozess steht in der Schlange, einer in einem anderen liest jetzt.
    let (reading, _) = store.send(Task::Lend {
        key: password_key("p1"),
        target: target_of(&web),
    });
    assert_eq!(saved_password(&other, &web), None);
    stage.service.change(|played| played.holds.clear());
    assert!(matches!(answered(&saving).unwrap(), Ok(Reply::Done)));
    assert!(matches!(answered(&reading).unwrap(), Ok(Reply::Lent(Some(saved))) if saved.secret == "neu"));
    assert_eq!(saved_password(&other, &web).as_deref(), Some("neu"));
    stage.is_tidy("read meanwhile");
}

#[test]
fn a_job_nobody_waits_for_any_more_is_not_begun() {
    for gave_up in [true, false] {
        let (stage, web) = Stage::with_password("alt");
        let store = stage.start();
        // Der Thread ist beschäftigt, solange der Auftrag in der Schlange steht.
        stage.service.change(|played| played.holds = vec!["read".to_owned()]);
        let (_busy, _) = store.send(Task::Lend {
            key: password_key("p1"),
            target: target_of(&web),
        });
        eventually("the thread is busy", || stage.service.called("read"));
        let (saving, taken) = store.send(save_task(&web, "neu"));
        if gave_up {
            taken.store(true, Ordering::Release);
        } else {
            stage.service.time.pass(TIMES.limit);
        }

        stage.service.change(|played| played.holds.clear());
        assert!(answered(&saving).unwrap().is_err(), "it was not done");
        assert!(!stage.service.called("write") && stage.nothing_is_due());
        assert_eq!(saved_password(&store, &web).as_deref(), Some("alt"));
    }
}

#[test]
fn a_caller_that_gave_up_while_another_process_was_at_it_loses_nothing() {
    for gave_up in [true, false] {
        let (stage, web) = Stage::with_password("alt");
        let patient = Times {
            change: PATIENCE,
            ..PLAYED
        };
        let store = SecretServiceStore::start(stage.service.clone(), patient, &stage.file());
        stage.service.change(|played| played.calls.clear());
        let alone = stage.registry().alone().unwrap();
        let (saving, taken) = store.send(save_task(&web, "neu"));
        // Was der Thread vor dem Schloss prüft, hat er jetzt geprüft.
        eventually("it has begun", || stage.service.called("locked"));
        std::thread::sleep(Duration::from_millis(20));
        if gave_up {
            taken.store(true, Ordering::Release);
        } else {
            stage.service.time.pass(TIMES.limit);
        }

        drop(alone);
        assert!(answered(&saving).unwrap().is_err());
        assert!(!stage.service.called("write") && stage.nothing_is_due());
        assert_eq!(saved_password(&store, &web).as_deref(), Some("alt"));
    }
}

#[test]
fn a_caller_that_gave_up_while_it_was_saved_is_not_contradicted_either() {
    // Genau in dem Augenblick, in dem der Aufrufer aufgibt, ist der Auftrag schon in Arbeit.
    let (stage, web) = (Stage::new(), profile("p1", "web.example"));
    let store = stage.start();
    stage.service.change(|played| played.holds = vec!["write".to_owned()]);
    let (_saving, taken) = store.send(save_task(&web, "neu"));
    eventually("it is being saved", || stage.service.called("write"));
    assert!(!taken.swap(true, Ordering::AcqRel));
    stage.service.change(|played| played.holds.clear());
    settle(&store);
    assert_eq!(saved_password(&store, &web), None);
    assert!(stage.nothing_is_due());
    stage.is_tidy("gave up");
}

#[test]
fn a_caller_whose_time_is_up_just_when_it_is_saved_hears_that_it_is() {
    let (stage, web) = (Stage::new(), profile("p1", "web.example"));
    let mut store = stage.start();
    stage.service.change(|played| played.holds = vec!["write".to_owned()]);
    let (answer, taken) = store.send(save_task(&web, "neu"));
    eventually("it is being saved", || stage.service.called("write"));
    // Der Thread hat entschieden, dass gespeichert ist, kann es aber noch nicht in die Datei schreiben.
    let lock = std::fs::File::create(stage.file().with_extension("lock")).unwrap();
    lock.lock().unwrap();
    stage.service.change(|played| played.holds.clear());
    eventually("decided", || taken.load(Ordering::Acquire));
    store.times.wait = Duration::ZERO;
    std::thread::scope(|scope| {
        let (store, taken) = (&store, &taken);
        let told = scope.spawn(move || store.outcome(&answer, taken).is_ok());
        std::thread::sleep(Duration::from_millis(50));
        let hurried = told.is_finished();
        drop(lock);
        assert!(joined(told) && !hurried);
    });
    assert_eq!(saved_password(&stage.start(), &web).as_deref(), Some("neu"));
}

// Die Liste der Profile fragt den Schlüsselbund nie.

#[test]
fn the_list_asks_the_keyring_for_nothing_and_knows_what_is_saved() {
    let (stage, web) = Stage::with_password("geheim");
    let store = stage.start();
    store.set(&passphrase_key("p2"), "label", "sesam").unwrap();
    let profiles = [web, profile("p2", "db.example"), profile("p3", "none.example")];
    stage.end(store);
    for mood in [Mood::Fine, Mood::Silent, Mood::Broken] {
        stage.service.change(|played| played.mood = Mood::Fine);
        let store = stage.start();
        settle(&store);
        stage.service.change(|played| {
            played.mood = mood;
            played.calls.clear();
        });
        assert_eq!(have_saved(&store, &profiles), [true, true, false]);
        settle(&store);
        assert!(!stage.service.called(""));
    }

    // Auch gesperrt und ohne Dienst: Gespeichert ist es ja.
    stage.service.change(|played| played.mood = Mood::Fine);
    stage.lock(Some(false));
    assert_eq!(have_saved(&stage.start(), &profiles), [true, true, false]);
    stage.service.change(|played| played.mood = Mood::Absent);
    assert_eq!(have_saved(&stage.start(), &profiles), [true, true, false]);
}

// Gesperrt, stumm, langsam, fort.

#[test]
fn a_locked_keyring_lends_and_keeps_nothing_until_it_is_unlocked() {
    let (stage, web) = Stage::with_password("geheim");
    stage.lock(None);
    let store = stage.start();
    assert!(!persistent(&store), "the start does not wait for the question");
    assert_eq!(saved_password(&store, &web), None);
    assert!(save_password(&store, &web, "label", "neu").is_err());
    stage.service.change(|played| played.answer = Some(true));
    eventually("unlocked", || persistent(&store));
    assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"));
}

/// Nach einer Anmeldung ohne Passwort ist er gesperrt: Wer die App nur öffnet, wird nicht gefragt (gesehen 2026-12-03 unter Xfce
/// und sway, „Unlock Login Keyring“ schon beim Start). Gefragt wird, wenn ein Gespeichertes gelesen werden soll.
#[test]
fn locked_at_the_start_asks_nobody_until_a_saved_secret_is_read() {
    let (stage, web) = Stage::with_password("geheim");
    stage.lock(Some(true));
    let store = stage.start();
    settle(&store);
    assert!(listed(&store, &web));
    settle(&store);
    assert!(!stage.service.called("unlock"), "the start asks nobody");
    assert!(!persistent(&store));

    assert_eq!(
        saved_password(&store, &web),
        None,
        "the session does not wait for the question"
    );
    eventually("unlocked", || persistent(&store));
    assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"));
}

/// Entsperrt ein anderes Programm (der Browser) ihn inzwischen, gilt das Gespeicherte bei der ersten Verbindung, ohne Frage.
#[test]
fn locked_at_the_start_and_unlocked_from_outside_lends_at_once() {
    let (stage, web) = Stage::with_password("geheim");
    stage.lock(None);
    let store = stage.start();
    settle(&store);
    stage.service.change(|played| played.locked = false);

    assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"));
    assert!(persistent(&store));
    store.soon_needed();
    settle(&store);
    assert!(!stage.service.called("unlock"), "nobody is asked");

    // Ebenso, wenn erst eine Frage aufgeht, deren Antwort sich speichern ließe.
    let other = Stage::new();
    other.lock(None);
    let store = other.start();
    settle(&store);
    other.service.change(|played| played.locked = false);
    store.soon_needed();
    eventually("open", || persistent(&store));
    save_password(&store, &web, "label", "neu").unwrap();
    assert!(!other.service.called("unlock"), "nobody is asked");
}

/// … oder wenn eine Frage aufgeht, deren Antwort sich speichern ließe: Dann wäre das Kästchen „Speichern“ sonst aus.
#[test]
fn locked_at_the_start_is_asked_when_a_question_could_save() {
    let (stage, web) = (Stage::new(), profile("p1", "web.example"));
    stage.lock(Some(true));
    let store = stage.start();
    assert_eq!(saved_password(&store, &web), None);
    settle(&store);
    assert!(
        !stage.service.called("unlock"),
        "nothing saved, nothing to read: nobody is asked"
    );

    store.soon_needed();
    eventually("unlocked", || persistent(&store));
    save_password(&store, &web, "label", "neu").unwrap();
    assert_eq!(saved_password(&store, &web).as_deref(), Some("neu"));
    store.soon_needed();
    settle(&store);
    assert_eq!(
        stage
            .service
            .change(|played| played.calls.iter().filter(|call| *call == "unlock").count()),
        1,
        "asked once"
    );
}

#[test]
fn declined_or_unanswered_means_until_the_end_of_the_program() {
    for answer in [Some(false), None] {
        let (stage, web) = (Stage::new(), profile("p1", "web.example"));
        stage.lock(answer);
        let store = stage.start();
        store.soon_needed();
        eventually("asked", || stage.service.called("unlock"));
        if answer.is_none() {
            // Einen Augenblick vor dem Ablauf ist noch nichts entschieden.
            stage.service.time.pass(TIMES.unlock - Duration::from_millis(1));
            assert!(save_password(&store, &web, "label", "neu").is_err());
            stage.service.time.pass(Duration::from_millis(1));
        }

        eventually("decided", || store.shared.session_only());
        assert!(!persistent(&store));
        save_password(&store, &web, "label", "neu").unwrap();
        assert_eq!(saved_password(&store, &web).as_deref(), Some("neu"));
        assert!(listed(&store, &web));
        let lent = store.saved_password(&web, &|| None).unwrap().unwrap();
        assert!(lent.id.is_none());
        assert_eq!(store.reject(Kind::Password, "p1", lent.id), Ok(()));
        assert_eq!(saved_password(&store, &web), None);
        save_password(&store, &web, "label", "neu").unwrap();
        // Auch wenn er anderswo entsperrt wird: Was schon unterwegs war, kommt jetzt nicht mehr in den Schlüsselbund.
        stage.service.change(|played| played.locked = false);
        assert!(answered(&store.send(save_task(&web, "neu")).0).unwrap().is_err());
        assert!(stage.service.change(|played| played.items.is_empty()));
        assert!(!stage.file().exists());
        stage.end(store);
        assert_eq!(stage.after_a_restart(&web), None);
    }
}

#[test]
fn locked_later_is_asked_once_and_declining_lends_nothing_elsewhere() {
    let (stage, web) = Stage::with_password("geheim");
    let store = stage.start();
    stage.lock(Some(false));
    assert_eq!(saved_password(&store, &web), None);
    assert!(!persistent(&store));
    assert!(save_password(&store, &web, "label", "neu").is_err());
    assert_eq!(saved_password(&store, &web), None);
    eventually("declined", || stage.service.called("declined"));
    stage.service.change(|played| played.answer = Some(true));
    assert_eq!(saved_password(&store, &web), None);
    settle(&store);
    assert_eq!(
        saved_password(&store, &web),
        None,
        "whoever declined is not asked again"
    );

    // Anderswo entsperrt: Das Gespeicherte gilt wieder.
    stage.service.change(|played| played.locked = false);
    assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"));
    assert!(persistent(&store));
    assert!(!store.shared.session_only());
}

#[test]
fn locked_later_is_asked_and_unlocking_brings_everything_back() {
    let (stage, web) = Stage::with_password("geheim");
    let store = stage.start();
    stage.lock(None);
    assert_eq!(saved_password(&store, &web), None);
    assert!(!persistent(&store));
    stage.service.change(|played| played.answer = Some(true));
    eventually("unlocked", || persistent(&store));
    assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"));
}

#[test]
fn locked_is_asked_before_it_is_said_that_secrets_are_kept() {
    let (stage, web) = Stage::with_password("geheim");
    let store = stage.start();
    assert!(forget_all(&store, "p2").is_ok());
    stage.service.change(|played| played.hides = true);
    stage.lock(Some(false));
    // Gesperrt findet dieser Dienst nichts und sagt auch nichts dazu.
    for _ in 0..3 {
        assert!(forget_all(&store, "p1").is_err());
        settle(&store);
        assert!(!persistent(&store));
    }

    assert_eq!(stage.registry().due().len(), 1, "not finding it is not removing it");
    stage.service.change(|played| played.locked = false);
    assert_eq!(saved_password(&store, &web), None);
    assert_eq!(forget_all(&store, "p1"), Ok(()));
    stage.is_tidy("unlocked elsewhere");
}

#[test]
fn what_is_not_found_because_it_was_just_locked_is_not_removed() {
    // Als Auftrag …
    let (stage, web) = Stage::with_password("geheim");
    let store = stage.start();
    let hide = |played: &mut Played| (played.hides, played.locks_before) = (true, Some("find".to_owned()));
    stage.service.change(hide);
    assert!(forget_all(&store, "p1").is_err());
    assert!(stage.service.has("password:p1") && !stage.nothing_is_due());
    stage.end(store);
    stage.service.change(|played| played.locked = false);
    assert_eq!(stage.after_a_restart(&web), None);
    stage.is_tidy("at the next start");

    // … und nebenher: Dann wird noch einmal gefragt, und danach geht es.
    let (stage, _) = Stage::with_password("geheim");
    stage.lock(None);
    let store = stage.start();
    assert!(forget_all(&store, "p1").is_err());
    stage.service.change(hide);
    stage.service.change(|played| played.answer = Some(true));
    eventually("removed", || stage.nothing_is_due());
    stage.is_tidy("unlocked again");
}

#[test]
fn a_silent_service_rests_and_is_asked_again_afterwards() {
    let (stage, web) = Stage::with_password("geheim");
    let store = stage.start();
    assert!(persistent(&store));
    stage.service.change(|played| played.mood = Mood::Silent);
    let begun = *stage.service.time.passed.borrow();
    assert_eq!(saved_password(&store, &web), None);
    assert_eq!(
        *stage.service.time.passed.borrow() - begun,
        TIMES.limit,
        "nobody waits longer for it"
    );
    assert!(!persistent(&store));
    stage.service.change(|played| {
        played.mood = Mood::Fine;
        played.calls.clear();
    });
    assert!(save_password(&store, &web, "label", "neu").is_err());
    assert_eq!(saved_password(&store, &web), None);
    stage.service.time.pass(TIMES.rest - Duration::from_millis(1));
    assert_eq!(saved_password(&store, &web), None);
    assert!(!stage.service.called(""), "it rests");
    assert!(!persistent(&store), "nothing is told before it answers");
    stage.service.time.pass(Duration::from_millis(1));
    assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"));
    assert!(persistent(&store));
}

#[test]
fn a_job_that_takes_too_long_altogether_does_not_put_the_service_to_rest() {
    // Zwei Aufrufe, keiner davon lang genug; die Frist reicht trotzdem nicht. Das ist nicht stumm, nur langsam.
    let (stage, web) = Stage::with_password("geheim");
    let store = stage.start();
    let calls = Duration::from_millis(950);
    stage.service.change(|played| played.delay = calls);
    assert!(calls * 2 >= TIMES.limit && calls < TIMES.tick * TIMES.silent);
    assert_eq!(saved_password(&store, &web), None);
    assert!(persistent(&store), "slow is not silent");
    stage.service.change(|played| played.delay = Duration::ZERO);
    assert_eq!(
        saved_password(&store, &web).as_deref(),
        Some("geheim"),
        "asked again at once"
    );
}

#[test]
fn a_thread_that_was_not_running_does_not_take_that_for_silence() {
    // Auf einer überlasteten Maschine kommt der eigene Thread eine Weile nicht dran. Die Antwort ist da, er hat sie nur noch
    // nicht gesehen, und die Frist ist um: Das sagt nichts über den Dienst.
    let (stage, web) = Stage::with_password("geheim");
    let store = stage.start();
    stage.service.change(|played| played.stall = TIMES.limit * 3);
    assert_eq!(saved_password(&store, &web), None);
    assert!(persistent(&store));
    assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"));
}

#[test]
fn a_thread_that_does_not_answer_holds_nobody_up() {
    // Wie lange der Aufrufer wartet, bestimmt allein seine Frist, nicht, ob der Thread je antwortet. Geprüft ist die
    // Reihenfolge: Er ist fertig, solange der Dienst noch hält. Zuerst der Start …
    let (stage, web) = Stage::with_password("geheim");
    let in_time = |call: &(dyn Fn() -> bool + Sync)| {
        std::thread::scope(|scope| {
            let (done, over) = channel();
            scope.spawn(move || done.send(call()));
            let outcome = over.recv_timeout(PATIENCE);
            stage.service.change(|played| played.holds.clear());
            assert_eq!(outcome, Ok(true));
        });
    };
    stage.service.change(|played| played.holds = vec!["open".to_owned()]);
    in_time(&|| {
        let hurried = Times {
            wait: Duration::ZERO,
            ..PLAYED
        };
        let store = SecretServiceStore::start(stage.service.clone(), hurried, &stage.file());
        eventually("it is being opened", || stage.service.called("open"));
        store.shared.session_only() && !persistent(&store)
    });

    // … dann ein Auftrag.
    let mut store = stage.start();
    stage.service.change(|played| played.holds = vec!["read".to_owned()]);
    let (answer, taken) = store.send(Task::Lend {
        key: password_key("p1"),
        target: target_of(&web),
    });
    eventually("it is being read", || stage.service.called("read"));
    store.times.wait = Duration::ZERO;
    let answer = Mutex::new(answer);
    in_time(&|| matches!(store.outcome(&answer.lock().unwrap(), &taken), Err(Failure::Slow)));
    store.times.wait = PATIENCE;
    assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"));
}

#[test]
fn the_deadlines_are_those_that_are_promised() {
    let (two, sixty) = (Duration::from_secs(2), Duration::from_secs(60));
    assert_eq!((TIMES.wait, TIMES.unlock), (two, sixty));
    assert!(TIMES.limit < TIMES.wait, "whoever waits gets the answer of the thread");
}

/// Läuft der Dienst, gibt es aber noch keinen Schlüsselbund, gilt einer, der später angelegt wird, sobald wieder etwas gebraucht
/// wird – ohne Neustart und ohne Frage. Bis dahin lässt sich nichts speichern.
#[test]
fn a_keyring_created_after_the_start_counts_when_next_needed() {
    let (stage, web) = (Stage::new(), profile("p1", "web.example"));
    stage.service.change(|played| played.no_default = true);
    let store = stage.start();
    settle(&store);
    assert!(!persistent(&store));
    assert!(!store.shared.session_only(), "the service is there");
    store.soon_needed();
    settle(&store);
    assert!(!persistent(&store), "still no keyring");

    stage.service.change(|played| played.no_default = false);
    store.soon_needed();
    eventually("created", || persistent(&store));
    save_password(&store, &web, "label", "neu").unwrap();
    assert_eq!(saved_password(&store, &web).as_deref(), Some("neu"));
    assert!(!stage.service.called("unlock"), "nobody is asked");
}

#[test]
fn without_a_service_secrets_last_until_the_end_of_the_program() {
    for mood in [Mood::Broken, Mood::Silent, Mood::Absent] {
        let (stage, web) = Stage::with_password("geheim");
        stage.service.change(|played| played.mood = mood);
        let begun = *stage.service.time.passed.borrow();
        let store = stage.start();
        assert!(*stage.service.time.passed.borrow() - begun <= TIMES.limit);
        assert!(!persistent(&store));
        assert_eq!(saved_password(&store, &web), None);
        save_password(&store, &web, "label", "neu").unwrap();
        assert_eq!(saved_password(&store, &web).as_deref(), Some("neu"));
        store.set(&passphrase_key("p1"), "label", "sesam").unwrap();
        assert_eq!(store.get(&passphrase_key("p1")).as_deref(), Some("sesam"));
        // Was von früher im Schlüsselbund liegt, ist damit zurückgezogen, aber noch da – und das wird gesagt.
        assert!(forget_all(&store, "p1").is_err());
        assert_eq!(saved_password(&store, &web), None);
        assert_eq!(store.get(&passphrase_key("p1")), None);
        assert!(!listed(&store, &web));
        assert_eq!(forget_all(&store, "p2"), Ok(()));
        stage.end(store);

        stage.service.change(|played| played.mood = Mood::Fine);
        assert_eq!(stage.after_a_restart(&web), None);
        stage.is_tidy("with a service");
    }
}

#[test]
fn a_thread_that_dies_at_the_start_is_no_service() {
    let (stage, web) = Stage::with_password("geheim");
    stage.fails("locked", Fails::DiesBefore);
    let store = stage.start();
    assert!(!persistent(&store) && store.shared.session_only());
    save_password(&store, &web, "label", "neu").unwrap();
    assert_eq!(saved_password(&store, &web).as_deref(), Some("neu"));
}

#[test]
fn a_service_that_restarts_is_connected_again_in_the_same_job() {
    let (stage, web) = Stage::with_password("geheim");
    let store = stage.start();
    // Die alte Verbindung kennt er nicht mehr: Alles darüber scheitert, bis neu verbunden ist.
    let restart = || stage.service.change(|played| played.forgets_connections = true);
    restart();
    assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"));
    restart();
    save_password(&store, &web, "label", "neu").unwrap();
    restart();
    assert_eq!(forget_all(&store, "p1"), Ok(()));
    assert!(persistent(&store));
    stage.is_tidy("restarted");
}

#[test]
fn a_local_terminal_has_no_password_in_the_keyring() {
    let (stage, web) = Stage::with_password("geheim");
    let store = stage.start();
    let local = Profile {
        protocol: Some("local".to_owned()),
        ..web.clone()
    };
    stage.service.change(|played| played.calls.clear());
    assert!(save_password(&store, &local, "label", "neu").is_err());
    assert_eq!(saved_password(&store, &local), None);
    assert!(!stage.service.called(""), "the keyring is not even asked");
    assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"));
}

// Der Kern: Ein Profil geht erst, wenn nichts mehr gilt, was dazu gespeichert ist.

#[derive(Default)]
struct Events(Mutex<Vec<String>>);

impl EventSink for Events {
    fn event(&self, json: &str) {
        self.0.lock().unwrap().push(json.to_owned());
    }

    fn output(&self, _session: u64, _data: &[u8]) {}
}

impl Stage {
    /// Was mit dem Kern über diesem Datenordner geschieht, und ob er dabei warnte, dass etwas nicht gelöscht ist.
    fn with_core<T>(&self, deed: impl FnOnce(&Core) -> T) -> (T, bool) {
        let (events, store) = (Arc::new(Events::default()), Arc::new(self.start()));
        let thread = Arc::downgrade(&store.shared);
        let config = CoreConfig {
            data_dir: self.directory.clone(),
            ssh_dir: None,
            agent: None,
            x11: None,
        };
        let core = Core::new(config, store, events.clone()).unwrap();
        let outcome = deed(&core);
        drop(core);
        eventually("the core ends", || thread.strong_count() == 0);
        let events = events.0.lock().unwrap();
        (outcome, events.iter().any(|event| event.contains("secret_not_removed")))
    }

    fn has_profile(&self, id: &str) -> bool {
        let file = std::fs::read_to_string(self.directory.join("profiles.json")).unwrap();
        file.contains(&format!("\"{id}\""))
    }
}

fn request(core: &Core, request: &Json) -> Json {
    serde_json::from_str(&core.request(&request.to_string())).unwrap()
}

fn keep_profile(core: &Core, id: &str, transient: bool) {
    let profile = json!({ "id": id, "host": "web.example", "port": 22, "user": "deploy", "transient": transient });
    let saved = request(core, &json!({ "op": "profiles.save", "profile": profile }));
    assert_eq!(saved["ok"], true, "{saved}");
}

fn delete_profile(core: &Core, id: &str) -> Json {
    request(core, &json!({ "op": "profiles.delete", "id": id }))
}

#[test]
fn a_profile_stays_until_what_is_saved_for_it_is_not_valid_any_more() {
    let (stage, _) = Stage::with_password("geheim");
    stage.registry().begin("passphrase:p1", 1).unwrap();
    assert!(stage.registry().commit("passphrase:p1", 1).unwrap());
    let ((), warned) = stage.with_core(|core| {
        keep_profile(core, "p1", false);
        keep_profile(core, "p2", false);
        // Sie ist nicht zu schreiben …
        stage.forbid_writing();
        let refused = delete_profile(core, "p1");
        assert!(stage.has_profile("p1") && stage.registry().valid("password:p1").is_some());
        assert_eq!(refused["error"], "secret_not_removed", "{refused}");
        let listed = request(core, &json!({ "op": "profiles.list" }));
        assert_eq!(listed["profiles"][0]["id"], "p1", "{listed}");
        stage.allow_writing();
        // … oder nicht zu lesen: Was darin steht, kann gelten.
        let (file, aside) = (stage.file(), stage.directory.join("aside"));
        std::fs::rename(&file, &aside).unwrap();
        std::os::unix::fs::symlink(&file, &file).unwrap();
        assert_eq!(delete_profile(core, "p1")["error"], "secret_not_removed");
        std::fs::remove_file(&file).unwrap();
        std::fs::rename(&aside, &file).unwrap();
        // Steht darin nichts dazu, geht das Profil, auch wenn sie nicht zu schreiben ist.
        let lock = file.with_extension("lock");
        std::fs::remove_file(&lock).unwrap();
        std::fs::create_dir(&lock).unwrap();
        assert_eq!(delete_profile(core, "p2")["ok"], true);
        std::fs::remove_dir(&lock).unwrap();
    });
    assert!(!warned, "the answer says it, and nothing says it twice");

    // Erst gilt nichts mehr, dann geht das Profil: Wie weit ein Absturz dazwischen käme, zeigt hier ein Fehler.
    let blocked = stage.directory.join("profiles.tmp");
    stage.with_core(|core| {
        std::fs::create_dir(&blocked).unwrap();
        assert_eq!(delete_profile(core, "p1")["error"], "storage");
        assert!(stage.has_profile("p1"));
        assert!(stage.registry().all_valid().is_empty());
        std::fs::remove_dir(&blocked).unwrap();
    });
    stage.with_core(|core| assert_eq!(delete_profile(core, "p1")["ok"], true));
    assert!(!stage.has_profile("p1"));
    stage.is_tidy("deleted");
}

#[test]
fn a_profile_goes_although_the_file_is_broken_and_that_is_said() {
    // Darin gilt nichts, und ein zweiter Versuch änderte nichts: Das Profil bliebe für immer.
    for transient in [false, true] {
        let (stage, _) = Stage::with_password("geheim");
        let broken = || std::fs::write(stage.file(), "{").unwrap();
        stage.with_core(|core| keep_profile(core, "p1", transient));
        broken();
        let (_, warned) = stage.with_core(|core| delete_profile(core, "p1"));
        assert!(warned && !stage.has_profile("p1"));
    }
}

#[test]
fn a_transient_profile_stays_until_what_is_saved_for_it_is_not_valid_any_more() {
    let (stage, _) = Stage::with_password("geheim");
    stage.with_core(|core| {
        keep_profile(core, "p1", true);
        keep_profile(core, "p2", true);
        keep_profile(core, "p3", false);
    });
    stage.saved_before(&profile("p3", "web.example"), "bleibt");
    stage.forbid_writing();
    let (listed, warned) = stage.with_core(|core| request(core, &json!({ "op": "profiles.list" })));
    assert!(
        warned && stage.has_profile("p1") && !stage.has_profile("p2"),
        "{listed}"
    );
    assert_eq!(listed["profiles"].as_array().unwrap().len(), 2, "{listed}");
    stage.allow_writing();
    let ((), warned) = stage.with_core(|_| ());
    assert!(!warned && !stage.has_profile("p1") && stage.has_profile("p3"));
    assert!(stage.registry().valid("password:p3").is_some() && stage.service.has("password:p3"));
    stage.is_tidy("cleared");
}

#[test]
fn a_profile_that_is_being_deleted_does_not_hold_up_the_others() {
    // Weder auf den Schlüsselbund noch auf die Datei wird unter dem Schloss der Profile gewartet.
    for file in [false, true] {
        let (stage, _) = Stage::with_password("geheim");
        stage.with_core(|core| {
            keep_profile(core, "p1", false);
            stage.service.change(|played| played.holds = vec!["find".to_owned()]);
            let lock = std::fs::File::create(stage.file().with_extension("lock")).unwrap();
            if file {
                lock.lock().unwrap();
            }

            std::thread::scope(|scope| {
                let deleting = scope.spawn(|| delete_profile(core, "p1"));
                if !file {
                    eventually("it is being deleted", || stage.service.called("find"));
                }

                let (done, over) = channel();
                scope.spawn(move || {
                    for _ in 0..50 {
                        request(core, &json!({ "op": "profiles.list" }));
                        std::thread::sleep(Duration::from_millis(1));
                    }

                    done.send(())
                });
                let listed = over.recv_timeout(PATIENCE / 2);
                let waits = !deleting.is_finished();
                drop(lock);
                stage.service.change(|played| played.holds.clear());
                assert!(waits && listed.is_ok(), "{file}: {listed:?}");
                assert_eq!(joined(deleting)["ok"], true);
            });
        });
        stage.is_tidy("deleted");
    }
}

// Zwei Prozesse, jeder Schritt des einen zwischen jedem des anderen.

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Deed {
    Save(&'static str),
    Forget,
    /// Der Server hat abgelehnt, was vorher gelesen wurde.
    Reject,
    /// Verbinden, und das Profil zeigt inzwischen woandershin.
    ReadMoved,
    Read,
    /// Nur, was nebenher geschieht.
    Background,
}

/// Was eine Tat meldete.
#[derive(Clone, Debug, PartialEq, Eq)]
struct Told {
    ok: bool,
    lent: Option<String>,
}

fn perform(store: &SecretServiceStore, deed: Deed, read: Option<SecretId>) -> Told {
    let web = profile("p1", "web.example");
    let told = |ok| Told { ok, lent: None };
    match deed {
        Deed::Save(secret) => told(save_password(store, &web, "label", secret).is_ok()),
        Deed::Forget => told(forget_all(store, "p1").is_ok()),
        Deed::Reject => told(store.reject(Kind::Password, "p1", read).is_ok()),
        Deed::ReadMoved => Told {
            ok: true,
            lent: saved_password(store, &profile("p1", "moved.example")),
        },
        Deed::Read => Told {
            ok: true,
            lent: saved_password(store, &web),
        },
        Deed::Background => {
            // Ein Auftrag, der klappt und sonst nichts tut: Danach ist an der Reihe, was zu löschen ist.
            let _ = store.ask(Task::Remove { entries: Vec::new() });
            settle(store);
            told(true)
        }
    }
}

/// Was gelten darf, wenn eine Tat nach der anderen geschähe. Ein gescheitertes Speichern kann das bisherige kosten.
fn after(
    deed: Deed,
    told: &Told,
    state: Option<&'static str>,
    start: Option<&'static str>,
) -> Vec<Option<&'static str>> {
    match deed {
        Deed::Save(secret) if told.ok => vec![Some(secret)],
        Deed::Save(_) => vec![state, None],
        Deed::Forget => vec![None],
        // An das gebunden, was am Anfang gelesen wurde.
        Deed::Reject | Deed::ReadMoved if state == start => vec![None],
        // Gelesen wurde vielleicht auch schon das andere: auch dann für ein anderes Ziel.
        Deed::ReadMoved => vec![state, None],
        Deed::Reject | Deed::Read | Deed::Background => vec![state],
    }
}

fn interleave(first: Deed, second: Deed, stops: (usize, usize), withdrawn: bool) {
    let what = format!("{first:?} stops at {}, {second:?} at {}", stops.0, stops.1);
    let what = format!("{what}, withdrawn before: {withdrawn}");
    let (stage, web) = Stage::with_password("alt");
    let (a, b) = (stage.start(), stage.start());
    let read = lent_id(&a, &web);
    settle(&a);
    settle(&b);
    if withdrawn {
        stage.registry().revoke(&[password_key("p1")], None).unwrap();
    }

    let start = if withdrawn { None } else { Some("alt") };
    stage.service.change(|played| {
        played.stops = BTreeMap::from([(0, stops.0), (1, stops.1)]);
    });
    let stopped = |who| stage.service.change(|played| played.stopped.contains(&who));
    let go = |who| {
        stage.service.change(|played| {
            played.stops.remove(&who);
            played.stopped.remove(&who);
        });
    };
    let mut one_first = false;
    let (one, two) = std::thread::scope(|scope| {
        let one = scope.spawn(|| perform(&a, first, read));
        eventually(&what, || stopped(0) || one.is_finished());
        one_first = one.is_finished();
        let two = scope.spawn(|| perform(&b, second, read));
        eventually(&what, || stopped(1) || two.is_finished());
        go(0);
        let one = joined(one);
        go(1);
        (one, joined(two))
    });
    settle(&a);
    settle(&b);
    stage.end(a);
    stage.end(b);
    let now = stage.after_a_restart(&web);
    stage.is_tidy(&what);

    let mut allowed = Vec::new();
    let orders = [[(first, &one), (second, &two)], [(second, &two), (first, &one)]];
    for [(deed, told), (next, next_told)] in orders {
        for state in after(deed, told, start, start) {
            allowed.extend(after(next, next_told, state, start));
        }
    }

    assert!(
        allowed.contains(&now.as_deref().map(|now| match now {
            "alt" => "alt",
            "A" => "A",
            "B" => "B",
            other => panic!("{what}: {other}"),
        })),
        "{what}: {now:?}, told {one:?} and {two:?}"
    );
    // Verliehen ist, was vor oder nach der anderen Tat galt – und war die erste fertig, bevor die zweite begann, genau das.
    for (is_first, [(deed, told), (other, other_told)]) in [true, false].into_iter().zip(orders) {
        let mut lent = after(other, other_told, start, start);
        match deed {
            Deed::ReadMoved => lent = vec![None],
            Deed::Read if one_first && is_first => lent = vec![start],
            Deed::Read if one_first => {}
            // Solange gespeichert wird, gilt nichts.
            Deed::Read if matches!(other, Deed::Save(_)) => lent.extend([start, None]),
            Deed::Read => lent.push(start),
            _ => continue,
        }

        assert!(lent.contains(&told.lent.as_deref()), "{what}: {told:?}, {other_told:?}");
    }
}

/// Vor und nach wie vielen Aufrufen eine Tat höchstens anhalten kann.
fn stops(deed: Deed) -> usize {
    2 * match deed {
        Deed::Read => 2,
        Deed::Reject | Deed::Forget => 3,
        Deed::Background | Deed::Save(_) => 4,
        Deed::ReadMoved => 5,
    }
}

fn interleave_all(first: Deed) {
    let deeds = [
        Deed::Save("B"),
        Deed::Forget,
        Deed::Reject,
        Deed::ReadMoved,
        Deed::Read,
        Deed::Background,
    ];
    for second in deeds {
        // Nur dann gibt es für das Zurückgezogene etwas zu tun.
        let touches = |deed| matches!(deed, Deed::Save(_) | Deed::Background);
        for stop_first in 0..=stops(first) {
            // Nach einem Aufruf hält der Zweite nicht an: Das ist dasselbe mit vertauschten Rollen.
            for stop_second in (0..=stops(second)).step_by(2) {
                interleave(first, second, (stop_first, stop_second), false);
                if touches(first) || touches(second) {
                    interleave(first, second, (stop_first, stop_second), true);
                }
            }
        }
    }
}

#[test]
fn two_processes_saving_in_every_order() {
    interleave_all(Deed::Save("A"));
}

#[test]
fn two_processes_forgetting_in_every_order() {
    interleave_all(Deed::Forget);
}

#[test]
fn two_processes_rejecting_in_every_order() {
    interleave_all(Deed::Reject);
}

#[test]
fn two_processes_reading_in_every_order() {
    interleave_all(Deed::ReadMoved);
    interleave_all(Deed::Read);
}

#[test]
fn two_processes_clearing_up_in_every_order() {
    interleave_all(Deed::Background);
}

// Entsperren: solange der Schlüsselbund auf den Menschen wartet, fragt keine Sitzung nach dem Passwort.

mod unlock {
    use std::sync::Condvar;

    use nexus_testserver::{Options, host_key};
    use tokio::runtime::Runtime;
    use tokio::sync::broadcast::error::TryRecvError;

    use super::*;
    use crate::protocol::UnlockState;

    #[derive(Default)]
    struct UnlockRecorder {
        events: Mutex<Vec<Json>>,
        changed: Condvar,
    }

    impl EventSink for UnlockRecorder {
        fn event(&self, json: &str) {
            self.events.lock().unwrap().push(serde_json::from_str(json).unwrap());
            self.changed.notify_all();
        }

        fn output(&self, _session: u64, _data: &[u8]) {}
    }

    impl UnlockRecorder {
        fn find(&self, what: &str, matches: impl Fn(&Json) -> bool) -> Json {
            let deadline = Instant::now() + PATIENCE;
            let mut events = self.events.lock().unwrap();
            loop {
                if let Some(event) = events.iter().find(|event| matches(event)) {
                    return event.clone();
                }

                let left = deadline.saturating_duration_since(Instant::now());
                assert!(!left.is_zero(), "{what}; gesehen: {:#?}", *events);
                events = self.changed.wait_timeout(events, left).unwrap().0;
            }
        }

        fn all(&self) -> Vec<Json> {
            self.events.lock().unwrap().clone()
        }

        fn saw(&self, name: &str) -> bool {
            self.events.lock().unwrap().iter().any(|event| event["event"] == name)
        }
    }

    struct Harness {
        stage: Stage,
        store: Arc<SecretServiceStore>,
        core: Core,
        events: Arc<UnlockRecorder>,
        _server: nexus_testserver::Running,
        _runtime: Runtime,
    }

    impl Harness {
        fn start(locked_at_start: bool) -> Self {
            let runtime = Runtime::new().unwrap();
            let server = runtime.block_on(async {
                let listener = nexus_testserver::listen(0).unwrap();
                nexus_testserver::start(
                    listener,
                    host_key(1),
                    Options {
                        password: Some(("demo".to_owned(), "geheim".to_owned())),
                        ..Options::default()
                    },
                )
                .unwrap()
            });
            let port = server.address.port();
            let stage = Stage::new();
            let target = Profile {
                id: "p1".to_owned(),
                host: "127.0.0.1".to_owned(),
                port,
                user: "demo".to_owned(),
                ..Profile::default()
            };
            stage.saved_before(&target, "geheim");
            if locked_at_start {
                stage.lock(None);
            }

            let store = Arc::new(stage.start());
            let events = Arc::new(UnlockRecorder::default());
            let secrets: Arc<dyn SecretStore> = store.clone();
            let sink: Arc<dyn EventSink> = events.clone();
            let core = Core::new(
                CoreConfig {
                    data_dir: stage.directory.clone(),
                    ssh_dir: None,
                    agent: None,
                    x11: None,
                },
                secrets,
                sink,
            )
            .unwrap();
            let saved = request(
                &core,
                &json!({
                    "op": "profiles.save",
                    "profile": {
                        "id": "p1",
                        "host": "127.0.0.1",
                        "port": port,
                        "user": "demo",
                        "use_agent": false
                    }
                }),
            );
            assert_eq!(saved["ok"], true, "{saved}");
            Self {
                stage,
                store,
                core,
                events,
                _server: server,
                _runtime: runtime,
            }
        }

        fn open_and_trust(&self, session: u64) {
            let opened = request(
                &self.core,
                &json!({ "op": "session.open", "session": session, "profile_id": "p1", "cols": 80, "rows": 24 }),
            );
            assert_eq!(opened["ok"], true, "{opened}");
            let host_key = self
                .events
                .find("host key prompt", |event| event["event"] == "prompt.host_key");
            let answered = request(
                &self.core,
                &json!({ "op": "prompt.answer", "prompt": host_key["prompt"], "accept": true }),
            );
            assert_eq!(answered["ok"], true, "{answered}");
        }

        fn finish(self) {
            let thread = Arc::downgrade(&self.store.shared);
            let Self {
                stage,
                store,
                core,
                events: _,
                _server,
                _runtime,
            } = self;
            drop(core);
            drop(store);
            eventually("the core ends", || thread.strong_count() == 0);
            drop(_server);
            drop(_runtime);
            drop(stage);
        }
    }

    #[test]
    fn unlock_signals_unlocking_and_its_outcome() {
        // Am Anfang gesperrt, dann entsperrt.
        let (stage, web) = Stage::with_password("geheim");
        stage.lock(None);
        let store = stage.start();
        let status = store.unlock_status().unwrap();
        let mut events = store.unlock_events().unwrap();
        assert_eq!(status.borrow().state, None);
        assert_eq!(saved_password(&store, &web), None);
        assert_eq!(status.borrow().state, Some(UnlockState::Unlocking));
        assert_eq!(events.try_recv(), Ok(UnlockState::Unlocking));
        stage.service.change(|played| played.answer = Some(true));
        eventually("unlocked", || persistent(&store));
        settle(&store);
        assert_eq!(status.borrow().state, Some(UnlockState::Unlocked));
        assert_eq!(events.try_recv(), Ok(UnlockState::Unlocked));
        assert_eq!(events.try_recv(), Err(TryRecvError::Empty));
        assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"));
        stage.end(store);

        // Am Anfang gesperrt, abgelehnt.
        let (stage, web) = Stage::with_password("geheim");
        stage.lock(None);
        let store = stage.start();
        let status = store.unlock_status().unwrap();
        let mut events = store.unlock_events().unwrap();
        assert_eq!(saved_password(&store, &web), None);
        assert_eq!(events.try_recv(), Ok(UnlockState::Unlocking));
        stage.service.change(|played| played.answer = Some(false));
        eventually("declined", || store.shared.session_only());
        settle(&store);
        assert_eq!(status.borrow().state, Some(UnlockState::Declined));
        assert_eq!(events.try_recv(), Ok(UnlockState::Declined));
        stage.end(store);

        // Am Anfang gesperrt, keine Antwort bis zum Ablauf der 60-s-Frist (nachgespielte Uhr).
        let (stage, web) = Stage::with_password("geheim");
        stage.lock(None);
        let store = stage.start();
        let status = store.unlock_status().unwrap();
        let mut events = store.unlock_events().unwrap();
        assert_eq!(saved_password(&store, &web), None);
        assert_eq!(events.try_recv(), Ok(UnlockState::Unlocking));
        stage.service.time.pass(TIMES.unlock - Duration::from_millis(1));
        settle(&store);
        assert_eq!(status.borrow().state, Some(UnlockState::Unlocking));
        assert_eq!(events.try_recv(), Err(TryRecvError::Empty));
        stage.service.time.pass(Duration::from_millis(1));
        eventually("timed out", || store.shared.session_only());
        settle(&store);
        assert_eq!(status.borrow().state, Some(UnlockState::Declined));
        assert_eq!(events.try_recv(), Ok(UnlockState::Declined));
        stage.end(store);

        // Später gesperrt, abgelehnt: auch dann endet der Zustand mit `Declined`.
        let (stage, web) = Stage::with_password("geheim");
        let store = stage.start();
        let status = store.unlock_status().unwrap();
        let mut events = store.unlock_events().unwrap();
        stage.lock(None);
        assert_eq!(saved_password(&store, &web), None);
        assert_eq!(events.try_recv(), Ok(UnlockState::Unlocking));
        stage.service.change(|played| played.answer = Some(false));
        eventually("declined later", || {
            status.borrow().state == Some(UnlockState::Declined)
        });
        settle(&store);
        assert_eq!(events.try_recv(), Ok(UnlockState::Declined));
        assert!(!store.shared.session_only());
        stage.end(store);

        // Während die Frage offen steht, entsperrt ihn ein anderes Programm.
        let (stage, web) = Stage::with_password("geheim");
        stage.lock(None);
        let store = stage.start();
        let status = store.unlock_status().unwrap();
        let mut events = store.unlock_events().unwrap();
        assert_eq!(saved_password(&store, &web), None);
        assert_eq!(events.try_recv(), Ok(UnlockState::Unlocking));
        stage.service.change(|played| played.locked = false);
        assert_eq!(saved_password(&store, &web).as_deref(), Some("geheim"));
        assert_eq!(status.borrow().state, Some(UnlockState::Unlocked));
        assert_eq!(events.try_recv(), Ok(UnlockState::Unlocked));
        stage.end(store);
    }

    #[test]
    fn a_session_waits_for_the_keyring_to_unlock_and_uses_the_saved_password_without_asking() {
        let harness = Harness::start(true);
        harness.open_and_trust(1);

        harness.events.find("unlocking", |event| {
            event["event"] == "secrets.unlock" && event["state"] == "unlocking"
        });
        harness.stage.service.time.pass(TIMES.unlock / 2);
        settle(&harness.store);
        assert!(
            !harness.events.saw("prompt.secret"),
            "while unlocking, the app must not ask"
        );

        harness.stage.service.change(|played| played.answer = Some(true));
        harness.events.find("connected", |event| {
            event["event"] == "session.state" && event["state"] == "connected"
        });
        harness.events.find("unlocked", |event| {
            event["event"] == "secrets.unlock" && event["state"] == "unlocked"
        });

        let all = harness.events.all();
        assert!(!harness.events.saw("prompt.secret"), "no second prompt: {all:#?}");
        let unlock_states: Vec<_> = all
            .iter()
            .filter(|event| event["event"] == "secrets.unlock")
            .map(|event| event["state"].as_str().unwrap())
            .collect();
        assert_eq!(unlock_states, ["unlocking", "unlocked"]);

        let persistent_at = all
            .iter()
            .position(|event| event["event"] == "secrets.persistent" && event["persistent"] == true)
            .expect("secrets.persistent: true");
        let unlocked_at = all
            .iter()
            .position(|event| event["event"] == "secrets.unlock" && event["state"] == "unlocked")
            .expect("secrets.unlock: unlocked");
        assert!(
            persistent_at < unlocked_at,
            "persistent must arrive before unlocked: {all:#?}"
        );
        assert!(
            all.iter().all(|event| !event.to_string().contains("geheim")),
            "no secret in events"
        );
        harness.finish();
    }

    #[test]
    fn a_session_asks_for_the_password_after_unlock_is_declined_or_times_out() {
        // Abgelehnt am Start.
        let harness = Harness::start(true);
        harness.open_and_trust(1);
        harness.events.find("unlocking", |event| {
            event["event"] == "secrets.unlock" && event["state"] == "unlocking"
        });
        assert!(!harness.events.saw("prompt.secret"));
        harness.stage.service.change(|played| played.answer = Some(false));
        harness.events.find("declined", |event| {
            event["event"] == "secrets.unlock" && event["state"] == "declined"
        });
        let prompt = harness
            .events
            .find("password prompt", |event| event["event"] == "prompt.secret");
        let answered = request(
            &harness.core,
            &json!({ "op": "prompt.answer", "prompt": prompt["prompt"], "values": ["geheim"], "save": false }),
        );
        assert_eq!(answered["ok"], true, "{answered}");
        harness.events.find("connected", |event| {
            event["event"] == "session.state" && event["state"] == "connected"
        });
        harness.finish();

        // Keine Antwort: erst nach den 60 s (nachgespielte Uhr) fragt der Kern.
        let harness = Harness::start(true);
        harness.open_and_trust(1);
        harness.events.find("unlocking", |event| {
            event["event"] == "secrets.unlock" && event["state"] == "unlocking"
        });
        harness.stage.service.time.pass(TIMES.unlock - Duration::from_millis(1));
        settle(&harness.store);
        assert!(!harness.events.saw("prompt.secret"));
        let declined = harness
            .events
            .all()
            .iter()
            .any(|event| event["event"] == "secrets.unlock" && event["state"] == "declined");
        assert!(!declined);
        harness.stage.service.time.pass(Duration::from_millis(1));
        harness.events.find("timed out", |event| {
            event["event"] == "secrets.unlock" && event["state"] == "declined"
        });
        let prompt = harness
            .events
            .find("password prompt", |event| event["event"] == "prompt.secret");
        let answered = request(
            &harness.core,
            &json!({ "op": "prompt.answer", "prompt": prompt["prompt"], "values": ["geheim"], "save": false }),
        );
        assert_eq!(answered["ok"], true, "{answered}");
        harness.events.find("connected", |event| {
            event["event"] == "session.state" && event["state"] == "connected"
        });
        harness.finish();

        // Später gesperrt und abgelehnt.
        let harness = Harness::start(false);
        assert!(persistent(&harness.store));
        harness.stage.lock(None);
        harness.open_and_trust(1);
        harness.events.find("unlocking", |event| {
            event["event"] == "secrets.unlock" && event["state"] == "unlocking"
        });
        assert!(!harness.events.saw("prompt.secret"));
        harness.stage.service.change(|played| played.answer = Some(false));
        harness.events.find("declined", |event| {
            event["event"] == "secrets.unlock" && event["state"] == "declined"
        });
        let prompt = harness
            .events
            .find("password prompt", |event| event["event"] == "prompt.secret");
        let answered = request(
            &harness.core,
            &json!({ "op": "prompt.answer", "prompt": prompt["prompt"], "values": ["geheim"], "save": false }),
        );
        assert_eq!(answered["ok"], true, "{answered}");
        harness.events.find("connected", |event| {
            event["event"] == "session.state" && event["state"] == "connected"
        });
        harness.finish();
    }

    #[test]
    fn closing_a_session_while_waiting_for_unlock_asks_nobody() {
        let harness = Harness::start(true);
        harness.open_and_trust(1);
        harness.events.find("unlocking", |event| {
            event["event"] == "secrets.unlock" && event["state"] == "unlocking"
        });
        assert!(!harness.events.saw("prompt.secret"));

        let closed = request(&harness.core, &json!({ "op": "session.close", "session": 1 }));
        assert_eq!(closed["ok"], true, "{closed}");
        harness.events.find("closed", |event| {
            event["event"] == "session.state" && event["state"] == "closed"
        });
        harness.stage.service.change(|played| played.answer = Some(false));
        harness.events.find("declined", |event| {
            event["event"] == "secrets.unlock" && event["state"] == "declined"
        });
        assert!(!harness.events.saw("prompt.secret"));
        harness.finish();
    }
}
