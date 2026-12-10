//! Der Schlüsselbund von Linux: der Secret Service (GNOME Keyring, KWallet …) über D-Bus. Was davon wirklich D-Bus ist,
//! steht in [`super::ring`], was gilt, in [`super::registry`]; hier steht, wann gefragt, gespeichert und gelöscht wird.
//!
//! [`SecretStore`] ist synchron und wird von überall gerufen – aus Aufgaben des Kerns und aus Threads der App. Die
//! Bibliothek ist asynchron. Deshalb gehört der Dienst einem eigenen Thread mit eigenem Runtime ([`serve`]); alle
//! anderen schicken ihm Aufträge und warten auf die Antwort, höchstens `Times::wait`. So wird nie ein Runtime in einem
//! Thread eines anderen betrieben (`block_on` ruft nur der eigene Thread), der eigene Thread wartet auf niemanden,
//! der auf ihn warten könnte (er ruft nichts vom Kern und nichts von der App auf), und ein Dienst, der schweigt, hält
//! niemanden länger als die Frist auf – danach wird er eine Weile gar nicht mehr gefragt. Die Liste der Profile fragt ihn
//! nie.
//!
//! **Ein Geheimnis gilt, wenn die Kennung in seinem Eintrag die ist, die jetzt in der Datei gilt, und das Ziel passt.**
//! Nichts sonst entscheidet. Wer etwas vergisst, zieht die Kennung zurück: Dann gilt es nicht mehr, ob der Schlüsselbund
//! zu erreichen ist oder nicht; gelöscht wird der Eintrag gleich oder später.
//!
//! Ein gesperrter Schlüsselbund wird im Hintergrund entsperrt: Der Start wartet darauf nicht; eine Sitzung wartet über
//! [`SecretStore::unlock_status`] auf das Ende des Entsperrens (höchstens `Times::unlock`, 60 s), bevor sie selbst nach
//! einem Geheimnis fragt, damit nicht zwei Fragen zugleich aufgehen. Bis das entschieden ist, liest niemand etwas, und zu
//! speichern scheitert – nichts weicht still in den Speicher oder auf die Platte aus. Gefragt wird erst, wenn ein
//! Geheimnis gebraucht wird: ein gespeichertes gelesen, eines gespeichert oder gelöscht, oder eine Frage geht auf, deren
//! Antwort sich speichern ließe ([`SecretStore::soon_needed`]) – nie schon beim Start (nach einer Anmeldung ohne
//! Passwort ist er gesperrt, und die Frage stünde vor jedem, der die App nur öffnet).

use std::collections::VecDeque;
use std::fs::File;
use std::io;
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::path::Path;
use std::pin::{Pin, pin};
use std::rc::Rc;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{Receiver, RecvTimeoutError, SyncSender, sync_channel};
use std::time::Instant;

use tokio::sync::{broadcast, mpsc, watch};
use zeroize::Zeroizing;

use super::entry::{self, Entry};
use super::registry::{Registry, is_broken};
use super::ring::{Desktop, Fault, Opener, Ring, TIMES, Times};
use super::{
    Kind, MemorySecretStore, Saved, SecretId, SecretStore, UnlockStatus, passphrase_key, password_key, target_of,
};
use crate::profiles::Profile;
use crate::protocol::UnlockState;

/// Warum ein Auftrag scheiterte. Was der Dienst dazu sagt, kommt nicht mit: Der Satz geht in Ereignisse.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Failure {
    Locked,
    /// Ein einzelner Aufruf blieb ohne Antwort.
    Silent,
    /// Die Frist reichte nicht.
    Slow,
    Broken,
    Unwritable,
    /// Vergessen, während es gespeichert wurde.
    Revoked,
    /// Den Thread gibt es nicht mehr.
    Gone,
}

impl Failure {
    fn text(self) -> String {
        match self {
            Self::Locked => "the keyring is locked",
            Self::Silent | Self::Slow => "the keyring does not answer",
            Self::Broken => "the keyring reported an error",
            Self::Unwritable => "the data folder cannot be written",
            Self::Revoked => "it was removed meanwhile",
            Self::Gone => "the keyring is not available",
        }
        .to_owned()
    }
}

struct Shared {
    registry: Registry,
    /// Kein Dienst, abgelehnt oder nicht geantwortet: Was gespeichert wird, gilt bis zum Programmende. Entschieden wird
    /// einmal; ein Dienst, der später ausfällt, ändert daran nichts – sonst wichen Geheimnisse still in den Speicher aus.
    session_only: AtomicBool,
    memory: MemorySecretStore,
    persistent: watch::Sender<bool>,
    unlock: watch::Sender<UnlockStatus>,
    unlock_events: broadcast::Sender<UnlockState>,
    times: Times,
}

impl Shared {
    fn session_only(&self) -> bool {
        self.session_only.load(Ordering::Acquire)
    }

    fn tell(&self, persistent: bool) {
        let persistent = persistent && !self.session_only();
        self.persistent.send_if_modified(|told| {
            let changed = *told != persistent;
            *told = persistent;
            changed
        });
    }

    fn begin_unlock(&self) {
        self.unlock.send_modify(|status| {
            status.round += 1;
            status.state = Some(UnlockState::Unlocking);
        });
        let _ = self.unlock_events.send(UnlockState::Unlocking);
    }

    fn end_unlock(&self, unlocked: bool) {
        let state = if unlocked {
            UnlockState::Unlocked
        } else {
            UnlockState::Declined
        };
        let mut ended = false;
        self.unlock.send_if_modified(|status| {
            if status.state != Some(UnlockState::Unlocking) {
                return false;
            }
            status.state = Some(state);
            ended = true;
            true
        });
        if ended {
            let _ = self.unlock_events.send(state);
        }
    }
}

enum Task {
    /// Das Geheimnis, wenn es gilt und für dieses Ziel gespeichert ist.
    Lend { key: String, target: String },
    Save {
        key: String,
        label: String,
        target: String,
        secret: Zeroizing<String>,
    },
    /// Einträge, deren Kennungen zurückgezogen sind.
    Remove { entries: Vec<(String, SecretId)> },
    /// Gleich wird vielleicht etwas gespeichert: Ist er seit dem Start gesperrt, wird jetzt im Hintergrund gefragt; der Kern
    /// wartet anschließend über [`SecretStore::unlock_status`].
    Wake,
    /// Antwortet erst, wenn nebenher nichts mehr zu tun ist.
    #[cfg(test)]
    Settle,
}

enum Reply {
    Done,
    Lent(Option<Saved>),
    /// Es gilt, aber für ein anderes Ziel.
    Foreign(SecretId),
    /// Ob jeder Eintrag noch dalag.
    Removed(bool),
}

struct Job {
    task: Task,
    deadline: Instant,
    answer: SyncSender<Result<Reply, Failure>>,
    /// Wer das zuerst setzt, entscheidet: der Thread, dass gespeichert ist – der Aufrufer, dass er nicht mehr wartet.
    taken: Arc<AtomicBool>,
}

/// Geheimnisse im Schlüsselbund des Benutzers.
pub(crate) struct SecretServiceStore {
    shared: Arc<Shared>,
    jobs: mpsc::UnboundedSender<Job>,
    now: Box<dyn Fn() -> Instant + Send + Sync>,
    times: Times,
}

impl SecretServiceStore {
    /// Verbindet mit dem Dienst. Antwortet er nicht in der Frist, gibt es keinen. Ist der Schlüsselbund gesperrt, wird der
    /// Benutzer im Hintergrund gefragt. `registry` ist die Datei, in der steht, was gilt.
    pub(crate) fn connect(registry: &Path) -> Self {
        Self::start(Desktop, TIMES, registry)
    }

    fn start<O: Opener + Clone + Send + Sync>(opener: O, times: Times, registry: &Path) -> Self {
        let shared = Arc::new(Shared {
            registry: Registry::new(registry, times.write, times.change),
            session_only: AtomicBool::new(false),
            memory: MemorySecretStore::default(),
            persistent: watch::channel(false).0,
            unlock: watch::channel(UnlockStatus::default()).0,
            unlock_events: broadcast::channel(16).0,
            times,
        });
        let (jobs, queue) = mpsc::unbounded_channel();
        let (found, answer) = sync_channel(1);
        let (theirs, clock) = (Arc::clone(&shared), opener.clone());
        let thread = std::thread::Builder::new().name("nexus-keyring".to_owned());
        let spawned = thread.spawn(move || serve(&theirs, opener, queue, &found));
        if spawned.is_err() || !wait(|| answer.recv_timeout(times.wait)).unwrap_or(false) {
            shared.session_only.store(true, Ordering::Release);
            shared.tell(false);
        }

        Self {
            shared,
            jobs,
            now: Box::new(move || clock.now()),
            times,
        }
    }

    fn send(&self, task: Task) -> (Receiver<Result<Reply, Failure>>, Arc<AtomicBool>) {
        let (answer, receiver) = sync_channel(1);
        let taken = Arc::new(AtomicBool::new(false));
        // Gibt es den Thread nicht mehr, fällt der Auftrag samt `answer`, und niemand antwortet.
        let _ = self.jobs.send(Job {
            task,
            deadline: (self.now)() + self.times.limit,
            answer,
            taken: Arc::clone(&taken),
        });
        (receiver, taken)
    }

    /// Gibt dem eigenen Thread einen Auftrag und wartet auf das Ergebnis.
    fn ask(&self, task: Task) -> Result<Reply, Failure> {
        let (answer, taken) = self.send(task);
        self.outcome(&answer, &taken)
    }

    fn outcome(&self, answer: &Receiver<Result<Reply, Failure>>, taken: &AtomicBool) -> Result<Reply, Failure> {
        match wait(|| answer.recv_timeout(self.times.wait)) {
            Ok(outcome) => outcome,
            // Ist gerade gespeichert worden, gilt das; sonst weiß der Thread jetzt, dass niemand mehr wartet.
            Err(RecvTimeoutError::Timeout) if taken.swap(true, Ordering::AcqRel) => {
                wait(|| answer.recv()).unwrap_or(Err(Failure::Gone))
            }
            Err(RecvTimeoutError::Timeout) => Err(Failure::Slow),
            Err(RecvTimeoutError::Disconnected) => Err(Failure::Gone),
        }
    }

    fn lend(&self, key: &str, target: &str) -> Reply {
        if self.shared.registry.valid(key).is_none() {
            return Reply::Lent(None);
        }

        let (key, target) = (key.to_owned(), target.to_owned());
        self.ask(Task::Lend { key, target }).unwrap_or(Reply::Lent(None))
    }

    fn keep(&self, key: String, label: &str, target: String, secret: &str) -> Result<(), String> {
        let task = Task::Save {
            key,
            label: label.to_owned(),
            target,
            secret: Zeroizing::new(secret.to_owned()),
        };
        self.ask(task).map(drop).map_err(Failure::text)
    }

    /// Vergisst: Ab der Datei gilt es nicht mehr, dann geht der Eintrag. `only`: nur, wenn es noch diese Kennung ist.
    /// `Err`: Er liegt noch da – oder war nicht da, und die Datei ließ sich nicht schreiben.
    fn withdraw(&self, keys: &[String], only: Option<SecretId>) -> Result<(), String> {
        let registry = &self.shared.registry;
        let (revoked, entries) = wait(|| (registry.revoke(keys, only), registry.known(keys, only)));
        let entries = entries.map_err(|_| Failure::Unwritable.text())?;
        if entries.is_empty() {
            return Ok(());
        }

        match self.ask(Task::Remove { entries }) {
            Ok(Reply::Removed(all)) if all || revoked.is_ok() => Ok(()),
            Ok(_) => Err(Failure::Unwritable.text()),
            Err(failure) => Err(failure.text()),
        }
    }
}

fn keys_of(profile_id: &str) -> [String; 2] {
    [password_key(profile_id), passphrase_key(profile_id)]
}

/// Wartet blockierend. In einer Aufgabe des Kerns (Runtime mit mehreren Threads) übernimmt so lange ein anderer
/// Thread die übrigen Aufgaben – sonst stünden mit zwei wartenden Sitzungen alle. Überall sonst (Thread der App,
/// Runtime mit einem Thread) gibt es nichts abzugeben.
fn wait<T>(blocking: impl FnOnce() -> T) -> T {
    match tokio::runtime::Handle::try_current() {
        Ok(handle) if handle.runtime_flavor() == tokio::runtime::RuntimeFlavor::MultiThread => {
            tokio::task::block_in_place(blocking)
        }
        _ => blocking(),
    }
}

impl SecretStore for SecretServiceStore {
    fn get(&self, key: &str) -> Option<String> {
        if self.shared.session_only() {
            return self.shared.memory.get(key);
        }

        match self.lend(key, "") {
            Reply::Lent(saved) => saved.map(|saved| saved.secret),
            _ => None,
        }
    }

    fn set(&self, key: &str, label: &str, secret: &str) -> Result<(), String> {
        if self.shared.session_only() {
            return self.shared.memory.set(key, label, secret);
        }

        self.keep(key.to_owned(), label, String::new(), secret)
    }

    fn delete(&self, key: &str) {
        self.shared.memory.delete(key);
        let _ = self.withdraw(&[key.to_owned()], None);
    }

    fn saved_password(&self, profile: &Profile, current: &dyn Fn() -> Option<String>) -> Result<Option<Saved>, String> {
        if self.shared.session_only() {
            return self.shared.memory.saved_password(profile, current);
        }

        // Ein lokales Terminal meldet niemanden an: Dafür gilt kein Passwort.
        if profile.is_local() {
            return Ok(None);
        }

        let (key, target) = (password_key(&profile.id), target_of(profile));
        match self.lend(&key, &target) {
            Reply::Lent(saved) => Ok(saved),
            // Vergessen wird nur, was auch zu dem Profil nicht passt, wie es jetzt gespeichert ist: Dieses hier kann älter sein.
            Reply::Foreign(id) if current() == Some(target) => self.withdraw(&[key], Some(id)).map(|()| None),
            _ => Ok(None),
        }
    }

    fn save_password(&self, profile: &Profile, label: &str, password: &str) -> Result<(), String> {
        if self.shared.session_only() {
            return self.shared.memory.save_password(profile, label, password);
        }

        if profile.is_local() {
            return Err("a local terminal has no password".to_owned());
        }

        self.keep(password_key(&profile.id), label, target_of(profile), password)
    }

    fn saved_passphrase(&self, profile_id: &str) -> Option<Saved> {
        if self.shared.session_only() {
            return self.shared.memory.saved_passphrase(profile_id);
        }

        match self.lend(&passphrase_key(profile_id), "") {
            Reply::Lent(saved) => saved,
            _ => None,
        }
    }

    /// Aus der Datei allein, der Schlüsselbund wird nicht gefragt. Ob das Ziel noch passt, weiß sie nicht: Das stellt die
    /// nächste Verbindung fest, und dann ist es vergessen.
    fn have_saved(&self, profiles: &[Profile]) -> Vec<bool> {
        let valid = self.shared.registry.all_valid();
        let mut saved = self.shared.memory.have_saved(profiles);
        for (saved, profile) in saved.iter_mut().zip(profiles) {
            *saved |= valid.contains(&password_key(&profile.id)) || valid.contains(&passphrase_key(&profile.id));
        }

        saved
    }

    fn reject(&self, kind: Kind, profile_id: &str, id: Option<SecretId>) -> Result<(), String> {
        let key = match kind {
            Kind::Password => password_key(profile_id),
            Kind::Passphrase => passphrase_key(profile_id),
        };
        match id {
            Some(_) => self.withdraw(&[key], id),
            None => self.shared.memory.reject(kind, profile_id, None),
        }
    }

    fn forget(&self, profile_id: &str) -> Result<(), String> {
        self.shared.memory.forget(profile_id)?;
        self.withdraw(&keys_of(profile_id), None)
    }

    /// Aus der Datei allein. Nennt sie dazu nichts oder ist sie kaputt, gilt auch nichts.
    fn revoke(&self, profile_id: &str) -> Result<(), String> {
        let (registry, keys) = (&self.shared.registry, keys_of(profile_id));
        let still = wait(|| match (registry.revoke(&keys, None), registry.known(&keys, None)) {
            (Ok(()), _) => false,
            (Err(_), Ok(known)) => !known.is_empty(),
            (Err(_), Err(error)) => !is_broken(&error),
        });
        if still { Err(Failure::Unwritable.text()) } else { Ok(()) }
    }

    /// Hier stammt nie etwas von einer Version, die das Ziel nicht kannte.
    fn bind_unbound(&self, _profiles: &[Profile]) {}

    fn soon_needed(&self) {
        if !self.shared.session_only() {
            let _ = self.ask(Task::Wake);
        }
    }

    fn persistent(&self) -> Option<watch::Receiver<bool>> {
        Some(self.shared.persistent.subscribe())
    }

    fn unlock_status(&self) -> Option<watch::Receiver<UnlockStatus>> {
        Some(self.shared.unlock.subscribe())
    }

    fn unlock_events(&self) -> Option<broadcast::Receiver<UnlockState>> {
        Some(self.shared.unlock_events.subscribe())
    }
}

/// Der Thread, dem der Dienst gehört. Endet, wenn niemand mehr Aufträge geben kann.
fn serve<O: Opener>(shared: &Arc<Shared>, opener: O, jobs: mpsc::UnboundedReceiver<Job>, found: &SyncSender<bool>) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if let Ok(runtime) = tokio::runtime::Builder::new_current_thread().enable_all().build() {
            runtime.block_on(Worker::run(shared, opener, jobs, found));
        }
    }));
    shared.tell(false);
    shared.end_unlock(false);
}

/// Fragt den Benutzer (die Frage stellt der Dienst) und meldet, ob der Schlüsselbund danach offen ist.
async fn unlock<O: Opener>(opener: Rc<O>, ring: Rc<O::Ring>, until: Instant) -> bool {
    let asked = async {
        ring.unlock().await?;
        ring.is_locked().await
    };
    tokio::select! {
        biased;
        locked = asked => locked == Ok(false),
        () = opener.sleep_until(until) => false,
    }
}

/// Was der eigene Thread nebenher zu tun hat.
enum Idle {
    Nothing,
    Now,
    At(Instant),
}

/// Nächster Schritt in der Schleife von [`Worker::run`].
enum Step {
    Job(Option<Job>),
    Unlocked(bool),
    Background,
}

struct Worker<O: Opener> {
    shared: Arc<Shared>,
    opener: Rc<O>,
    ring: Option<Rc<O::Ring>>,
    /// Ob der Schlüsselbund am Anfang offen war oder danach entsperrt wurde. Vorher wird nichts darin getan.
    kept: bool,
    /// Laufendes Entsperren im Hintergrund (`unlock`).
    asking: Option<Pin<Box<dyn Future<Output = bool>>>>,
    /// Wer einmal abgelehnt hat, wird in diesem Lauf nicht wieder gefragt.
    declined: bool,
    resting: Option<Instant>,
    /// Zurückgezogenes, dessen Einträge jetzt gelöscht werden.
    removals: VecDeque<(String, SecretId)>,
}

impl<O: Opener> Worker<O> {
    async fn run(shared: &Arc<Shared>, opener: O, mut jobs: mpsc::UnboundedReceiver<Job>, found: &SyncSender<bool>) {
        let mut worker = Self {
            shared: Arc::clone(shared),
            opener: Rc::new(opener),
            ring: None,
            kept: false,
            asking: None,
            declined: false,
            resting: None,
            removals: VecDeque::new(),
        };
        let deadline = worker.deadline();
        match worker.open_ring(deadline).await {
            Ok(_) => {
                worker.kept = true;
                worker.works();
            }
            // Gefragt wird erst, wenn etwas gebraucht wird (`job`). Ebenso, wenn der Dienst antwortet, aber noch keinen
            // Schlüsselbund hat (ein frischer Benutzer mit automatischer Anmeldung): Legt er später einen an, gilt der bei der
            // nächsten Verbindung, ohne Neustart.
            Err(Failure::Locked | Failure::Broken) if worker.ring.is_some() => {}
            Err(_) => {
                let _ = found.send(false);
                return;
            }
        }
        if found.send(true).is_err() {
            return;
        }

        loop {
            let (idle, opener) = (worker.idle(), Rc::clone(&worker.opener));
            let unlocked = async {
                match worker.asking.as_mut() {
                    Some(asking) => asking.await,
                    None => std::future::pending().await,
                }
            };
            let background = async {
                match idle {
                    Idle::Now => tokio::task::yield_now().await,
                    Idle::At(when) => opener.sleep_until(when).await,
                    Idle::Nothing => std::future::pending().await,
                }
            };
            let step = tokio::select! {
                biased;
                job = jobs.recv() => Step::Job(job),
                unlocked = unlocked => Step::Unlocked(unlocked),
                () = background => Step::Background,
            };
            match step {
                Step::Job(Some(job)) => worker.job(job).await,
                Step::Job(None) => return,
                Step::Unlocked(unlocked) => {
                    worker.asking = None;
                    worker.declined = !unlocked;
                    if unlocked {
                        worker.kept = true;
                        worker.works();
                    } else if !worker.kept {
                        // Nur am Anfang: Was später gesperrt wird, weicht nicht mehr aus.
                        shared.session_only.store(true, Ordering::Release);
                    }

                    shared.end_unlock(unlocked);
                }
                Step::Background => {
                    if worker.background().await {
                        worker.start_unlock();
                    }
                }
            }
        }
    }

    /// Startet das Entsperren im Hintergrund und meldet es, solange noch keines läuft und nicht abgelehnt wurde.
    fn start_unlock(&mut self) {
        if self.asking.is_some() || self.declined || self.shared.session_only() {
            return;
        }

        if let Some(asking) = self.ask_to_unlock() {
            self.asking = Some(asking);
            self.shared.begin_unlock();
        }
    }

    /// Das Entsperren, wie es nebenher läuft.
    fn ask_to_unlock(&self) -> Option<Pin<Box<dyn Future<Output = bool>>>> {
        let until = self.opener.now() + self.shared.times.unlock;
        let ring = self.ring.clone()?;
        Some(Box::pin(unlock(Rc::clone(&self.opener), ring, until)))
    }

    fn deadline(&self) -> Instant {
        self.opener.now() + self.shared.times.limit
    }

    /// Ein Aufruf an den Dienst, mit Frist. Nur ein einzelner, der lange ohne Antwort ist, macht ihn stumm.
    async fn call<T>(&self, deadline: Instant, work: impl Future<Output = Result<T, Fault>>) -> Result<T, Failure> {
        let times = self.shared.times;
        let mut work = pin!(work);
        let mut ticks = 0;
        loop {
            let tick = deadline.min(self.opener.now() + times.tick);
            tokio::select! {
                biased;
                outcome = &mut work => return outcome.map_err(|fault| match fault {
                    Fault::Locked => Failure::Locked,
                    Fault::Absent | Fault::Broken => Failure::Broken,
                }),
                // Der letzte, von der Frist abgeschnittene zählt nicht.
                () = self.opener.sleep_until(tick) => ticks += u32::from(tick < deadline),
            }
            if self.opener.now() >= deadline {
                return Err(if ticks >= times.silent {
                    Failure::Silent
                } else {
                    Failure::Slow
                });
            }
        }
    }

    /// Der Dienst hat etwas getan, worum er gebeten wurde. Dann ist auch, was zu löschen ist, wieder an der Reihe.
    fn works(&mut self) {
        self.resting = None;
        self.shared.tell(true);
        self.removals = self.shared.registry.due().into();
        if self.asking.take().is_some() {
            self.shared.end_unlock(true);
        }
    }

    /// Zieht die Folgen aus einem Ergebnis; `true`, wenn der Schlüsselbund gesperrt ist.
    fn judge<T>(&mut self, outcome: &Result<T, Failure>) -> bool {
        match outcome {
            Ok(_) => self.works(),
            Err(failure @ (Failure::Locked | Failure::Silent)) => {
                self.shared.tell(false);
                self.removals.clear();
                if *failure == Failure::Silent {
                    self.resting = Some(self.opener.now() + self.shared.times.rest);
                }
            }
            Err(Failure::Broken) => {
                self.shared.tell(false);
                self.ring = None;
            }
            // Das sagt nichts über den Dienst; was dabei liegen blieb, geht gleich.
            Err(_) => self.removals = self.shared.registry.due().into(),
        }

        matches!(outcome, Err(Failure::Locked))
    }

    fn rests(&self) -> bool {
        self.resting.is_some_and(|until| self.opener.now() < until)
    }

    fn idle(&self) -> Idle {
        match self.resting {
            _ if !self.kept => Idle::Nothing,
            // Nach der Ruhe wird von selbst nur gefragt, wenn es etwas zu löschen gibt.
            Some(until) if !self.shared.registry.due().is_empty() => Idle::At(until),
            None if !self.removals.is_empty() => Idle::Now,
            _ => Idle::Nothing,
        }
    }

    async fn job(&mut self, job: Job) {
        #[cfg(test)]
        if matches!(job.task, Task::Settle) {
            while matches!(self.idle(), Idle::Now) {
                self.background().await;
            }

            let _ = job.answer.send(Ok(Reply::Done));
            return;
        }

        // Seit dem Start gesperrt: Erst nachsehen – ein anderes Programm (der Browser) kann ihn inzwischen entsperrt haben, dann
        // gilt das Gespeicherte gleich. Sonst wird jetzt, wo etwas gebraucht wird, gefragt (einmal). Ist schon entschieden,
        // dass alles nur bis zum Programmende gilt (abgelehnt, keine Antwort), bleibt es dabei.
        let mut locked = false;
        let checked = !self.kept;
        if checked && self.ring.is_some() && !self.shared.session_only() {
            match self.open_ring(job.deadline).await {
                Ok(_) => {
                    self.kept = true;
                    self.works();
                }
                Err(Failure::Locked) => locked = true,
                Err(_) => {}
            }
        }

        if checked && matches!(job.task, Task::Wake) {
            if locked {
                self.start_unlock();
            }

            let _ = job.answer.send(Ok(Reply::Done));
            return;
        }

        let outcome = if !self.kept {
            Err(Failure::Locked)
        } else if self.rests() {
            Err(Failure::Silent)
        } else if self.is_late(&job) {
            // Auf diesen Auftrag wartet niemand mehr: Er wird nicht begonnen.
            Err(Failure::Slow)
        } else {
            let outcome = self.attempt(&job).await;
            locked = self.judge(&outcome);
            outcome
        };
        if locked {
            self.start_unlock();
        }

        // Wartet niemand mehr, fällt die Antwort weg. Gespeichert ist dann nichts (siehe `save`).
        let _ = job.answer.send(outcome);
    }

    fn is_late(&self, job: &Job) -> bool {
        job.taken.load(Ordering::Acquire) || self.opener.now() >= job.deadline
    }

    async fn ring(&mut self, deadline: Instant) -> Result<Rc<O::Ring>, Failure> {
        if let Some(ring) = &self.ring {
            return Ok(Rc::clone(ring));
        }

        let ring = Rc::new(self.call(deadline, self.opener.open()).await?);
        self.ring = Some(Rc::clone(&ring));
        Ok(ring)
    }

    /// Eine Verbindung zum Dienst, wenn er gerade offen ist. Sonst fragte er beim Schreiben selbst, und der Auftrag wartete
    /// auf den Menschen; und gesperrt findet mancher nichts und mancher alles – keines von beidem ist eine Auskunft.
    async fn open_ring(&mut self, deadline: Instant) -> Result<Rc<O::Ring>, Failure> {
        let ring = self.ring(deadline).await?;
        if self.call(deadline, ring.is_locked()).await? {
            return Err(Failure::Locked);
        }

        Ok(ring)
    }

    /// Führt einen Auftrag aus. Kennt der Dienst die Verbindung nicht mehr (neu gestartet), entsteht sie einmal neu.
    async fn attempt(&mut self, job: &Job) -> Result<Reply, Failure> {
        let mut outcome = self.perform(job).await;
        if matches!(outcome, Err(Failure::Broken)) {
            self.ring = None;
            outcome = self.perform(job).await;
        }

        outcome
    }

    async fn perform(&mut self, job: &Job) -> Result<Reply, Failure> {
        let ring = self.open_ring(job.deadline).await?;
        match &job.task {
            Task::Lend { key, target } => self.lend(&ring, job, key, target).await,
            Task::Save {
                key,
                label,
                target,
                secret,
            } => self.save(&ring, job, key, label, target, secret).await,
            Task::Remove { entries } => {
                let _alone = self.alone()?;
                let mut all = true;
                for (key, id) in entries {
                    all &= self.remove(&ring, key, *id, job.deadline).await?;
                }

                Ok(Reply::Removed(all))
            }
            Task::Wake => Ok(Reply::Done),
            #[cfg(test)]
            Task::Settle => Ok(Reply::Done),
        }
    }

    async fn lend(&self, ring: &Rc<O::Ring>, job: &Job, key: &str, target: &str) -> Result<Reply, Failure> {
        let values = self.call(job.deadline, ring.read(key)).await?;
        // Erst danach nachgesehen: Was inzwischen zurückgezogen ist, wird nicht verliehen.
        let valid = self.shared.registry.valid(key);
        let mut found = values.iter().filter_map(|value| entry::parse(value));
        Ok(match found.find(|entry| Some(entry.id) == valid) {
            Some(entry) if entry.target == target => Reply::Lent(Some(Saved {
                secret: entry.secret.to_owned(),
                id: valid,
            })),
            Some(entry) => Reply::Foreign(entry.id),
            // Liegt nichts oder etwas anderes da, folgt daraus nichts: Es kann der falsche Schlüsselbund sein.
            None => Reply::Lent(None),
        })
    }

    /// Erst steht die Kennung in der Datei, dann kommt der Eintrag, dann gilt sie. Was dazwischen scheitert, abstürzt oder
    /// verspätet doch noch geschieht, gilt nie und steht schon unter dem, was zu löschen ist.
    async fn save(
        &self,
        ring: &Rc<O::Ring>,
        job: &Job,
        key: &str,
        label: &str,
        target: &str,
        secret: &str,
    ) -> Result<Reply, Failure> {
        let registry = &self.shared.registry;
        let id = entry::new_id().ok_or(Failure::Broken)?;
        let value = entry::build(&Entry { id, target, secret }).ok_or(Failure::Broken)?;
        let _alone = self.alone()?.ok_or(Failure::Unwritable)?;
        // Bis hier ist nichts geschehen. Wer inzwischen aufgegeben hat, behält, was bisher galt.
        if self.is_late(job) {
            return Err(Failure::Slow);
        }

        registry.begin(key, id).map_err(|_| Failure::Unwritable)?;
        let written = self.call(job.deadline, ring.write(key, label, &value)).await;
        if written == Err(Failure::Locked) {
            // Sicher nicht geschrieben.
            let _ = registry.gone(key, id, true);
        }

        written?;
        // Hat der Aufrufer schon aufgegeben und „nicht gespeichert“ gemeldet, gilt es auch nicht.
        if job.taken.swap(true, Ordering::AcqRel) {
            return Err(Failure::Slow);
        }

        match registry.commit(key, id) {
            Ok(true) => Ok(Reply::Done),
            Ok(false) => Err(Failure::Revoked),
            Err(_) => Err(Failure::Unwritable),
        }
    }

    /// Im Schlüsselbund ändert nur einer auf einmal etwas. `None`: Das Schloss lässt sich nicht anlegen. Dann kann auch
    /// niemand speichern, und Löschen geht ohne.
    fn alone(&self) -> Result<Option<File>, Failure> {
        match self.shared.registry.alone() {
            Ok(lock) => Ok(Some(lock)),
            Err(error) if error.kind() == io::ErrorKind::WouldBlock => Err(Failure::Slow),
            Err(_) => Ok(None),
        }
    }

    /// Löscht einen Eintrag, wenn er genau diese Kennung trägt. `false`: Er lag nicht (mehr) da.
    async fn remove(&self, ring: &Rc<O::Ring>, key: &str, id: SecretId, deadline: Instant) -> Result<bool, Failure> {
        let found = self.call(deadline, ring.remove(key, id)).await?;
        // Gesperrt findet mancher nichts. Sperrte er sich eben erst, heißt „nicht gefunden“ nicht „weg“.
        if !found && self.call(deadline, ring.is_locked()).await? {
            return Err(Failure::Locked);
        }

        // Lässt es sich nicht schreiben, steht es weiter da: Beim nächsten Mal ist dann nichts zu tun.
        let _ = self.shared.registry.gone(key, id, found);
        Ok(found)
    }

    /// Ein Schritt von dem, worauf niemand wartet: Ein zurückgezogener Eintrag wird gelöscht. Dazwischen kommt jeder Auftrag
    /// an die Reihe.
    async fn background(&mut self) -> bool {
        if self.resting.take().is_some() {
            self.removals = self.shared.registry.due().into();
        }

        let Some((key, id)) = self.removals.pop_front() else {
            return false;
        };
        let outcome = self.remove_due(&key, id).await;
        match &outcome {
            Ok(()) => self.shared.tell(true),
            // Ein einzelner Eintrag, mit dem etwas nicht stimmt, sagt nichts über die übrigen.
            Err(Failure::Broken) => self.ring = None,
            Err(Failure::Locked | Failure::Silent) => return self.judge(&outcome),
            Err(_) => {}
        }

        false
    }

    async fn remove_due(&mut self, key: &str, id: SecretId) -> Result<(), Failure> {
        let deadline = self.deadline();
        let ring = self.open_ring(deadline).await?;
        let _alone = self.alone()?;
        // Als das auf die Liste kam, wurde es vielleicht gerade gespeichert – und gilt jetzt.
        if self.shared.registry.due().contains(&(key.to_owned(), id)) {
            self.remove(&ring, key, id, deadline).await?;
        }

        Ok(())
    }
}

#[cfg(test)]
#[path = "linux_tests.rs"]
mod played;

#[cfg(test)]
mod tests {
    use std::sync::Mutex;
    use std::time::Duration;

    use super::*;

    /// Gewartet wird in Aufgaben des Kerns, in deren blockierenden Threads, in Runtimes mit einem Thread und in Threads
    /// der App – nirgends darf das scheitern (`block_in_place` täte es in einem Runtime mit einem Thread).
    #[test]
    fn waiting_works_in_every_kind_of_thread() {
        use tokio::runtime::Builder;

        assert_eq!(wait(|| 1), 1);
        let kernel = Builder::new_multi_thread().worker_threads(2).build().unwrap();
        kernel.block_on(async {
            assert_eq!(wait(|| 2), 2);
            assert_eq!(tokio::spawn(async { wait(|| 3) }).await.unwrap(), 3);
            assert_eq!(tokio::task::spawn_blocking(|| wait(|| 4)).await.unwrap(), 4);
        });
        let single = Builder::new_current_thread().build().unwrap();
        assert_eq!(single.block_on(async { wait(|| 5) }), 5);
    }

    /// Wartende Aufgaben halten den Rest des Kerns nicht an, auch nicht mehr davon, als er Threads hat.
    #[test]
    fn tasks_that_wait_leave_the_threads_to_the_others() {
        let kernel = tokio::runtime::Builder::new_multi_thread()
            .worker_threads(2)
            .enable_all()
            .build()
            .unwrap();
        kernel.block_on(async {
            let (release, gate) = std::sync::mpsc::channel::<()>();
            let gate = Arc::new(Mutex::new(gate));
            let waiting: Vec<_> = (0..4)
                .map(|_| {
                    let gate = Arc::clone(&gate);
                    tokio::spawn(async move {
                        wait(|| {
                            let _ = gate.lock().unwrap().recv_timeout(Duration::from_secs(120));
                        });
                    })
                })
                .collect();

            // Kommt nur dran, wenn die Wartenden keinen Thread besetzen.
            let other = tokio::spawn(async { tokio::task::yield_now().await });
            let ran = tokio::time::timeout(Duration::from_secs(60), other).await;
            drop(release);
            for task in waiting {
                task.await.unwrap();
            }

            assert!(ran.is_ok());
        });
    }
}
