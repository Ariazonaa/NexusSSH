//! Upload und Download über SFTP, mit Warteschlange, Fortschritt und Abbruch (Spec §7).
//!
//! Ein Transfer ist eine Datei oder ein ganzes Verzeichnis. Höchstens [`CONCURRENT`] laufen gleichzeitig, die
//! übrigen warten – in der Reihenfolge, in der sie eingereiht wurden ([`Slots`]). Den Stand meldet der Kern als
//! `transfer.state`-Ereignis.

use std::collections::{HashMap, HashSet, VecDeque};
use std::future::Future;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::task::Poll;
use std::time::{Duration, Instant};

use russh_sftp::client::SftpSession;
use russh_sftp::protocol::{FileAttributes, OpenFlags};
use serde::{Deserialize, Serialize};
use tokio::io::{AsyncReadExt, AsyncSeekExt, AsyncWriteExt};
use tokio::sync::{Notify, watch};

use crate::core::Shared;
use crate::excludes::Excludes;
use crate::protocol::{Direction, Event, TransferPhase, TreeEntry};
use crate::sftp::{Failure, base_name, is_special, join, not_a_file};
use crate::targets::{self, Point, Side, Spot};
use crate::times::Age;

/// Wie viele Transfers gleichzeitig laufen.
pub(crate) const CONCURRENT: usize = 2;

/// Endung der Datei, in die ein Transfer schreibt, bis er vollständig ist. Die App kennt sie auch
/// (`VirtualDrop.PartialSuffix`): Beim Ziehen in ein anderes Programm liest sie die Teil-Datei mit.
pub(crate) const PARTIAL_SUFFIX: &str = ".nexus-part";

const CHUNK: usize = 256 * 1024;

/// So viel vor der Stelle, an der ein Upload fortgesetzt wird, vergleicht der Kern mit der lokalen Datei. Schreiben
/// läuft dem Server voraus: Bis zu 16 Pakete von 32 KiB sind unterwegs, ohne bestätigt zu sein, und reißt die
/// Verbindung, ist offen, welche davon noch angekommen sind. Was fehlen oder nur halb angekommen sein kann, liegt
/// also im letzten halben MiB vor dem Ende – der Vergleich reicht mit Abstand darüber hinaus.
const RESUME_CHECK: u64 = 1024 * 1024;

/// Wie viele Dateien eines Verzeichnisses zugleich unterwegs sind. Bei vielen kleinen Dateien bestimmt nicht die
/// Leitung das Tempo, sondern das Warten auf die Antworten des Servers – mehrere Dateien nebeneinander verkürzen
/// es entsprechend. Der Server sieht dabei höchstens so viele offene Dateien.
const FILES_AT_ONCE: usize = 8;

/// Über FTP nur so viele: Dort hat jede Datei ihre eigene Verbindung, und viele Server lassen je Benutzer oder
/// Adresse nur eine Handvoll zu – mit zwei Transfers zugleich und der Verbindung für die Listen sind es so fünf.
const FILES_AT_ONCE_FEW: usize = 2;

/// Wie viele Dateien ein Transfer über diese Sitzungen zugleich überträgt.
fn files_at_once(sessions: &[&SftpSession]) -> usize {
    let few = sessions
        .iter()
        .any(|sftp| crate::metered::of(sftp).is_some_and(|meter| meter.few()));
    if few { FILES_AT_ONCE_FEW } else { FILES_AT_ONCE }
}

/// Mehr Einträge nennt [`tree`] nicht. Wer einen Baum vorab wissen will, hält ihn als Ganzes im Speicher und reicht
/// ihn weiter (der Explorer bekommt je Eintrag gut ein halbes Kilobyte) – darüber ist „Herunterladen“ der Weg.
pub(crate) const TREE_LIMIT: usize = 20_000;

/// Mehr Einträge lädt ein einzelner Ordner-Download nicht – weit über jedem echten Ordner, aber ein Ende.
pub(crate) const DOWNLOAD_LIMIT: usize = 2_000_000;
const PROGRESS_INTERVAL: Duration = Duration::from_millis(150);

/// Wie viele Verzeichnisse zugleich aufgelistet werden, wenn ein Baum erfasst wird – aus demselben Grund wie
/// [`FILES_AT_ONCE`]: Jedes Auflisten ist ein Hin und Her von mehreren Nachrichten, und bei Hunderten von
/// Verzeichnissen bestimmt das Warten darauf die Dauer. Gemessen über eine Leitung mit 23 ms Laufzeit: 421
/// Verzeichnisse brauchen einzeln 40 s, mit 8 zugleich 5,2 s, mit 16 zugleich 2,7 s. Mehr als bei den Dateien,
/// weil ein Verzeichnis nach wenigen Nachrichten wieder geschlossen ist.
const DIRECTORIES_AT_ONCE: usize = 16;

/// So viele Verzeichnisse erfasst [`plan`] an einem Stück, bevor wieder gefragt wird, ob abgebrochen wurde oder
/// die Obergrenze erreicht ist.
const DIRECTORIES_PER_ROUND: usize = 4 * DIRECTORIES_AT_ONCE;

/// Die Obergrenze für die Bandbreite aller Transfers zusammen; 0 = keine.
///
/// Jeder Block, der übertragen wurde, bucht seine Zeit auf einer gemeinsamen Uhr: Der nächste darf erst weiter, wenn
/// die Leitung bei der eingestellten Rate so weit wäre. So teilen sich mehrere Transfers die Grenze von selbst, und
/// wer eine Weile nichts schickt, spart dabei nichts an – eine Pause ergibt keinen Schub danach.
pub(crate) struct Limiter {
    rate: AtomicU64,
    free_at: Mutex<Instant>,
}

impl Default for Limiter {
    fn default() -> Self {
        Self {
            rate: AtomicU64::new(0),
            free_at: Mutex::new(Instant::now()),
        }
    }
}

impl Limiter {
    /// Setzt die Grenze in Bytes je Sekunde; 0 hebt sie auf. Gilt sofort, auch für laufende Transfers.
    pub(crate) fn set(&self, bytes_per_second: u64) {
        self.rate.store(bytes_per_second, Ordering::Relaxed);
    }

    /// Wie lange nach `bytes` übertragenen Bytes zu warten ist, von `now` an.
    fn delay(&self, bytes: usize, now: Instant) -> Duration {
        let rate = self.rate.load(Ordering::Relaxed);
        if rate == 0 || bytes == 0 {
            return Duration::ZERO;
        }

        let mut free_at = lock(&self.free_at);
        let start = (*free_at).max(now);
        *free_at = start + Duration::from_secs_f64(bytes as f64 / rate as f64);
        *free_at - now
    }

    /// Wartet, bis die Leitung bei der eingestellten Rate so weit wäre – höchstens ein paar Sekunden am Stück,
    /// damit ein Abbruch und eine geänderte Grenze nicht lange auf sich warten lassen.
    pub(crate) async fn take(&self, bytes: usize) {
        let wait = self.delay(bytes, Instant::now()).min(Duration::from_secs(5));
        if !wait.is_zero() {
            tokio::time::sleep(wait).await;
        }
    }
}

/// Die Plätze der Warteschlange. Wer zuerst eingereiht wurde, läuft zuerst – unabhängig davon, in welcher
/// Reihenfolge die Aufgaben der Transfers zum Zug kommen. Deshalb zieht ein Transfer seine Wartenummer schon in
/// der Anfrage ([`Slots::enqueue`]) und nicht erst, wenn seine Aufgabe läuft.
///
/// Zu keiner Zeit schreiben zwei Transfers an dieselbe Stelle: Wer an der Reihe ist und weiß, was er schreibt, beansprucht
/// alles auf einmal ([`Slots::claim`]), bevor das erste Byte fließt. Gehört davon etwas einem anderen, gibt er seinen Platz
/// zurück und wartet in der Reihe, bis der zu Ende ist – die hinter ihm kommen vorbei. Weil niemand etwas hält und auf mehr
/// wartet, können zwei einander nicht blockieren; weil ein Wartender auch denen vorgeht, die nach ihm kamen und dasselbe
/// wollen, kommt jeder an die Reihe.
#[derive(Default)]
pub(crate) struct Slots {
    state: Mutex<SlotState>,
    changed: Notify,
    hash: std::collections::hash_map::RandomState,
}

/// Die Stellen, an die ein Transfer schreibt ([`Spot::loose`]).
type Places = Arc<HashSet<u64>>;

/// Was Transfers am Ziel hinterlassen haben, nach der Stelle ([`Point::file`], [`Point::partial`]): je Stelle das Letzte, denn
/// das liegt dort.
type Left = HashMap<u64, Rest>;

/// Mehr merkt sich der Kern nicht; was darüber hinausgeht, ist nicht geschützt. Ein Eintrag kostet in der Tabelle gut 90 Bytes
/// (Schlüssel, [`Rest`], Verwaltung, Luft), das sind hier rund 45 MB.
const LEFT_LIMIT: usize = 500_000;

#[derive(Clone, Copy, Debug)]
struct Rest {
    /// Es gilt den Transfers mit einer kleineren Nummer: Sie wurden davor eingereiht.
    until: u64,
    /// [`Point::loose`].
    loose: u64,
    /// Aus welcher Quelle ([`Progress::origin`]).
    origin: u64,
    /// Es ist die ganze Datei.
    done: bool,
    /// Eine vorhandene Datei, an Ort und Stelle überschrieben und nicht fertig geworden.
    half: bool,
    /// Der Benutzer hat abgebrochen: Es will niemand mehr haben.
    given_up: bool,
}

/// Einer, der einen Platz hat.
struct Runner {
    ticket: u64,
    /// Was er beansprucht hat; `None`: Er weiß noch nicht, was er schreibt.
    places: Option<Places>,
    /// Wer vor ihm in der Reihe stand, als er den Platz bekam, und wer da schon lief: Denen geht er auch jetzt nicht vor.
    ahead: Vec<u64>,
}

#[derive(Default)]
struct SlotState {
    running: Vec<Runner>,
    /// Die Wartenden in der Reihenfolge, in der sie an die Reihe kommen. Mit Stellen: wer schon an der Reihe war und wartet,
    /// bis sie frei sind.
    waiting: Vec<(u64, Option<Places>)>,
    next_ticket: u64,
    /// Wer den nächsten Platz bekommt; `None`: Gerade niemand. Ausgerechnet wird es einmal je Änderung, nicht von jedem, der
    /// wartet.
    turn: Option<u64>,
    left: Left,
    /// Ob schon gesagt ist, dass [`LEFT_LIMIT`] erreicht wurde – einmal je Lauf genügt.
    full: bool,
}

impl SlotState {
    /// Rechnet aus, wer an der Reihe ist. Gehört nach jede Änderung an den Laufenden und an der Reihe.
    fn arrange(&mut self) {
        let free = |index: usize, places: &Option<Places>| match places {
            Some(places) => {
                let running = self.running.iter().filter_map(|runner| runner.places.as_ref());
                let earlier = self.waiting[..index].iter().filter_map(|(_, theirs)| theirs.as_ref());
                !running.chain(earlier).any(|theirs| meet(places, theirs))
            }
            None => true,
        };
        let mut waiting = self.waiting.iter().enumerate();
        self.turn = match self.running.len() < CONCURRENT {
            true => waiting
                .find(|(index, (_, places))| free(*index, places))
                .map(|(_, (ticket, _))| *ticket),
            false => None,
        };
    }

    /// Vergisst, was niemand mehr wissen muss: Es gilt nur denen, die davor eingereiht wurden, und von denen, die schon
    /// wissen, was sie schreiben, nur, wenn es eine ihrer Stellen ist.
    fn forget(&mut self) {
        let running = self.running.iter().map(|runner| (runner.ticket, &runner.places));
        let waiting = self.waiting.iter().map(|(ticket, places)| (*ticket, places));
        let mut oldest = u64::MAX;
        let mut known = Vec::new();
        for (ticket, places) in running.chain(waiting) {
            match places {
                Some(places) => known.push((ticket, places)),
                None => oldest = oldest.min(ticket),
            }
        }

        self.left.retain(|_, rest| {
            let concerned = |(ticket, places): &(u64, &Places)| *ticket < rest.until && places.contains(&rest.loose);
            oldest < rest.until || known.iter().any(concerned)
        });
        // Nach einem großen Ordner hielte die Tabelle sonst ihren Platz.
        if self.left.is_empty() {
            self.left.shrink_to_fit();
        }
    }
}

fn meet(one: &HashSet<u64>, two: &HashSet<u64>) -> bool {
    !one.is_disjoint(two)
}

/// Ein belegter Platz; er wird frei, wenn der Wert fällt.
pub(crate) struct Slot<'a>(&'a Slots, u64);

impl Slots {
    fn state(&self) -> std::sync::MutexGuard<'_, SlotState> {
        self.state.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
    }

    /// Reiht einen Transfer ein und liefert seine Wartenummer.
    pub(crate) fn enqueue(&self) -> u64 {
        let mut state = self.state();
        let ticket = state.next_ticket;
        state.next_ticket += 1;
        state.waiting.push((ticket, None));
        state.arrange();
        ticket
    }

    /// Wartet, bis ein Platz frei ist und niemand davor steht, der selbst an die Reihe kommen könnte.
    pub(crate) async fn acquire(&self, ticket: u64) -> Slot<'_> {
        loop {
            // Erst zum Wecken anmelden, dann nachsehen – sonst ginge ein Wecken dazwischen verloren.
            let notified = self.changed.notified();
            tokio::pin!(notified);
            notified.as_mut().enable();

            {
                let mut state = self.state();
                if state.turn == Some(ticket)
                    && let Some(index) = state.waiting.iter().position(|(waiting, _)| *waiting == ticket)
                {
                    let (_, places) = state.waiting.remove(index);
                    let before = state.waiting[..index].iter().map(|(waiting, _)| *waiting);
                    let running = state.running.iter().map(|runner| runner.ticket);
                    let ahead = before.chain(running).collect();
                    state.running.push(Runner { ticket, places, ahead });
                    state.arrange();
                    drop(state);

                    // Der Nächste in der Reihe kann jetzt vorn stehen.
                    self.changed.notify_waiters();
                    return Slot(self, ticket);
                }
            }

            notified.await;
        }
    }

    /// Beansprucht die Stellen, an die ein laufender Transfer schreiben will – alle oder keine. `false`: Eine davon gehört
    /// einem, der läuft, oder einem, der schon vor diesem darauf wartet. Dann hat er seinen Platz verloren und steht wieder
    /// in der Reihe, hinter denen, die davor standen; mit dem nächsten Platz gehören ihm die Stellen.
    fn claim(&self, ticket: u64, places: HashSet<u64>) -> bool {
        let places = Arc::new(places);
        let mut state = self.state();
        let Some(index) = state.running.iter().position(|runner| runner.ticket == ticket) else {
            return true;
        };
        let me = &state.running[index];
        let others = state.running.iter().filter(|runner| runner.ticket != ticket);
        let earlier = state.waiting.iter().filter(|(waiting, _)| me.ahead.contains(waiting));
        let free = me.places.as_ref().is_some_and(|mine| places.is_subset(mine))
            || !(others.filter_map(|runner| runner.places.as_ref()))
                .chain(earlier.filter_map(|(_, theirs)| theirs.as_ref()))
                .any(|theirs| meet(&places, theirs));
        if free {
            state.running[index].places = Some(places);
        } else {
            let Runner { ahead, .. } = state.running.remove(index);
            let behind = state.waiting.iter().rposition(|(waiting, _)| ahead.contains(waiting));
            state
                .waiting
                .insert(behind.map_or(0, |index| index + 1), (ticket, Some(places)));
        }

        // Auch wer läuft, kann beim zweiten Blick weniger wollen: Dann ist frei, worauf ein anderer wartet.
        state.arrange();
        drop(state);
        self.changed.notify_waiters();
        free
    }

    /// Hält fest, was ein Transfer hinterließ – bevor sein Platz frei wird. `true`: Zum ersten Mal passte nicht alles hinein.
    fn leave_behind(&self, left: Left) -> bool {
        let mut state = self.state();
        let until = state.next_ticket;
        let mut full = false;
        for (place, rest) in left {
            if state.left.len() < LEFT_LIMIT || state.left.contains_key(&place) {
                state.left.insert(place, Rest { until, ..rest });
            } else {
                full = true;
            }
        }

        let first = full && !state.full;
        state.full |= full;
        first
    }

    /// Ob an einer dieser Stellen liegt, was ein anderer Transfer aus einer anderen Quelle dort hinterließ, seit dieser
    /// eingereiht ist.
    fn left_by_another(&self, ticket: u64, point: &Point, origin: u64) -> bool {
        let state = self.state();
        [point.file, point.partial]
            .iter()
            .filter_map(|place| state.left.get(place))
            .any(|rest| rest.until > ticket && rest.origin != origin && !rest.given_up)
    }

    /// Ob dort seither einer eine Datei liegen ließ, die er nur halb überschrieben hat.
    fn left_half(&self, ticket: u64, point: &Point) -> bool {
        let rest = self.state().left.get(&point.file).copied();
        rest.is_some_and(|rest| rest.until > ticket && rest.half && !rest.done)
    }

    /// Eine Zahl für einen Pfad auf einem Rechner; gilt nur in diesem Lauf.
    fn hash(&self, server: &str, path: &str) -> u64 {
        use std::hash::BuildHasher;
        self.hash.hash_one((server, path))
    }

    /// Nimmt einen wartenden Transfer aus der Reihe (Abbruch, bevor er an der Reihe war).
    pub(crate) fn leave(&self, ticket: u64) {
        let mut state = self.state();
        state.waiting.retain(|(waiting, _)| *waiting != ticket);
        state.forget();
        state.arrange();
        drop(state);
        self.changed.notify_waiters();
    }

    /// Stellt einen wartenden Transfer vor einen anderen wartenden – oder, ohne `before`, ans Ende der Reihe.
    /// `false`, wenn einer der beiden nicht (mehr) wartet: Dann bleibt die Reihe, wie sie ist.
    pub(crate) fn move_before(&self, ticket: u64, before: Option<u64>) -> bool {
        let mut state = self.state();
        let place = |state: &SlotState, wanted: u64| state.waiting.iter().position(|(waiting, _)| *waiting == wanted);
        let Some(from) = place(&state, ticket) else {
            return false;
        };
        if before.is_some_and(|before| before == ticket || place(&state, before).is_none()) {
            return false;
        }

        let moved = state.waiting.remove(from);
        let at = before
            .and_then(|before| place(&state, before))
            .unwrap_or(state.waiting.len());
        state.waiting.insert(at, moved);
        // Wer schon einen Platz hat, richtet sich nicht mehr danach, wo dieser vorher stand.
        for runner in &mut state.running {
            runner.ahead.retain(|ahead| *ahead != ticket);
        }
        state.arrange();
        drop(state);

        // Wer jetzt vorn steht, hat sich geändert.
        self.changed.notify_waiters();
        true
    }
}

impl Drop for Slot<'_> {
    fn drop(&mut self) {
        let mut state = self.0.state();
        state.running.retain(|runner| runner.ticket != self.1);
        state.forget();
        state.arrange();
        drop(state);
        self.0.changed.notify_waiters();
    }
}

/// Was die App zu einem Transfer angibt.
pub(crate) struct Job {
    pub(crate) transfer: u64,
    /// Wartenummer aus [`Slots::enqueue`].
    pub(crate) ticket: u64,
    pub(crate) direction: Direction,
    /// Upload: die lokale Datei bzw. das Verzeichnis. Download: das lokale Zielverzeichnis.
    pub(crate) local: PathBuf,
    /// Upload: das Zielverzeichnis auf dem Server. Download: die Datei bzw. das Verzeichnis dort.
    pub(crate) remote: String,
    /// Der Name am Ziel, wenn er nicht der der Quelle sein soll: beim Upload im Zielverzeichnis des Servers, beim
    /// Download im lokalen Zielverzeichnis.
    pub(crate) name: Option<String>,
    /// Bei einem Ordner: nur diese Dateien übertragen, genannt als Pfade unterhalb des Ordners der Quelle, mit
    /// `/` getrennt. Alles andere bleibt, wie es ist – so wird aus einem Ordner-Transfer ein Abgleich.
    pub(crate) only: Option<Vec<String>>,
    /// Bei einem Ordner: Was auf diese Muster passt, bleibt aus ([`crate::excludes`]). Leer: alles geht mit.
    pub(crate) exclude: Excludes,
    /// Von Server zu Server ([`Direction::Relay`]): der Dateikanal des Ziels. `remote` nennt dann die Quelle auf
    /// dem Server der Sitzung, `local` das Zielverzeichnis auf dem anderen.
    pub(crate) relay: Option<Arc<SftpSession>>,
    /// Das Profil des Servers; von Server zu Server das der Quelle.
    pub(crate) profile: Option<String>,
    /// Der Rechner, zu dem die Sitzung verbunden ist.
    pub(crate) host: Option<String>,
    /// Von Server zu Server: das Profil des Ziels.
    pub(crate) target: Option<String>,
    /// Ein neuer Versuch: so viel hatte der abgebrochene schon übertragen. Nur dann zählt, was der Kern von ihm
    /// noch weiß ([`Trail`]) – und beim Upload einer einzelnen Datei geht es an dieser Stelle weiter
    /// ([`resume_point`]).
    pub(crate) resume: Option<u64>,
    /// Mehr Bytes überträgt der Transfer nicht (`too_large`); `None` = keine Grenze.
    pub(crate) limit: Option<u64>,
    /// Welche vorhandenen Dateien am Ziel bleiben, statt überschrieben zu werden; `None` = keine.
    pub(crate) keep: Option<crate::protocol::Keep>,
    /// Übertragene Dateien behalten ihre Änderungszeit und zum Server hin ihre Rechte ([`keep_remote_stamp`],
    /// [`keep_local_time`]) – auf Wunsch des Benutzers.
    pub(crate) preserve: bool,
    /// Wo er schreibt.
    pub(crate) side: Side,
    /// Der Rechner, von dem er liest ([`Side::server`]); leer beim Upload.
    pub(crate) from: String,
}

impl Job {
    /// Woran der Kern einen neuen Versuch desselben Transfers erkennt.
    fn key(&self) -> Key {
        Key {
            direction: self.direction,
            local: self.local.clone(),
            remote: self.remote.clone(),
            name: self.name.clone(),
            profile: self.profile.clone(),
            target: self.target.clone(),
        }
    }
}

/// Warum ein Transfer aufhören soll, bevor er fertig ist.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Halt {
    /// Der Benutzer hat ihn abgebrochen oder seine Sitzung geschlossen.
    Cancelled,
    /// Die Verbindung, über die er lief, ist zu Ende.
    Lost,
}

pub(crate) enum Stop {
    Cancelled,
    Failed(Failure),
    /// Was er schreiben will, gehört gerade einem anderen ([`Slots::claim`]): Geschrieben hat er noch nichts.
    Taken,
    /// Unter diesem Namen liegt, was ein anderer Transfer brachte ([`Progress::begin`]).
    Foreign(String),
    /// Unter diesem Namen läge die Quelle selbst: Nichts wurde angefasst, und nichts darf weggeräumt werden.
    Itself(String),
}

impl Stop {
    /// Ob die Verbindung schuld ist – dann hat das, was schon übertragen ist, seinen Wert behalten.
    pub(crate) fn lost(&self) -> bool {
        matches!(self, Self::Failed(failure) if failure.lost())
    }

    /// Ob es an diesem Rechner liegt.
    fn local(&self) -> bool {
        matches!(self, Self::Failed(failure) if failure.code.starts_with("local_"))
    }

    /// Ob es am Ziel eines Uploads liegt: nicht an der Verbindung, nicht an diesem Rechner, nicht am Benutzer.
    fn of_the_target(&self, progress: &Progress<'_>) -> bool {
        !self.lost() && !self.local() && !self.final_for(progress) && !matches!(self, Self::Itself(_))
    }

    /// Ob damit erledigt ist, was in einer Teil-Datei steht: Der Benutzer hat abgebrochen, oder unter dem Namen liegt jetzt
    /// etwas anderes. Ein Fehler allein erledigt nichts – was sich fortsetzen lässt, bleibt.
    fn final_for(&self, progress: &Progress<'_>) -> bool {
        match self {
            Self::Cancelled => true,
            Self::Failed(failure) => progress.cancelled() || failure.code == "exists",
            Self::Taken | Self::Foreign(_) | Self::Itself(_) => false,
        }
    }
}

/// Größe und Änderungszeit einer Datei: Daran erkennt ein neuer Versuch, ob die Quelle noch dieselbe ist.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
struct Stamp {
    size: u64,
    /// Seit 1970. Ohne Zeit gilt eine Datei nie als dieselbe.
    modified: Option<Duration>,
    /// Die Zeit stammt aus einer Liste, die sie nicht genau oder gar nicht nennt ([`crate::times::Times::tells`]): Dass
    /// sie gleich geblieben ist, sagt nicht, dass die Datei es ist.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    vague: bool,
    /// Was der Server dann über die Datei selbst sagte ([`crate::times::exact`]). Nur untereinander zu vergleichen.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    asked: Option<u64>,
}

impl Stamp {
    fn local(metadata: &std::fs::Metadata) -> Self {
        Self {
            size: metadata.len(),
            modified: metadata
                .modified()
                .ok()
                .and_then(|time| time.duration_since(std::time::UNIX_EPOCH).ok()),
            vague: false,
            asked: None,
        }
    }

    /// Eine Datei des Servers, wie seine Liste sie nennt.
    fn listed(times: &crate::times::Times, size: u64, modified: Option<u64>) -> Self {
        Self {
            size,
            modified: modified.map(Duration::from_secs),
            vague: !times.tells(modified),
            asked: None,
        }
    }

    /// Wie [`Stamp::listed`]. Sagt die Liste nicht genau, wie alt die Datei ist, und lohnt es sich (eine kleine ist
    /// schneller neu geholt), fragt der Kern nach ihr selbst – bevor das erste Byte fließt. Die dafür geöffnete Datei
    /// kommt mit zurück, zum Lesen. Kommt die Frage nicht an, ist das ein Fehler und keine Antwort: Was schon übertragen
    /// ist, verliert daran nichts.
    async fn remote(
        sftp: &SftpSession,
        path: &str,
        size: u64,
        modified: Option<u64>,
        progress: &Progress<'_>,
    ) -> Result<(Self, Option<russh_sftp::client::fs::File>), Stop> {
        let times = crate::times::of(sftp);
        let mut stamp = Self::listed(&times, size, modified);
        let mut open = None;
        // An einer Frage, an deren Antwort nichts hängt, scheitert kein Transfer.
        let matters = progress.asked_before(path);
        if stamp.vague && times.worth_asking(matters) && size >= RESUME_CHECK {
            let file = sftp.open(path).await?;
            stamp.asked = match crate::times::exact(&file).await {
                Err(failure) if matters => return Err(failure.into()),
                asked => asked.ok().flatten(),
            };
            open = Some(file);
        }

        Ok((stamp, open))
    }

    /// Ob die offene Datei noch die ist, die diese Liste meint: In einem Ordner liegen zwischen dem Auflisten und dem Öffnen
    /// einer späten Datei alle davor. Wer die Datei selbst gefragt hat, tat es nach dem Öffnen und weiß es schon.
    async fn still(self, sftp: &SftpSession, path: &str, file: &russh_sftp::client::fs::File) -> Result<bool, Stop> {
        if self.vague {
            return Ok(true);
        }

        // Nicht jeder Server kann das an einer offenen Datei.
        let now = match file.metadata().await.map_err(Stop::from) {
            Err(stop) if !stop.lost() => sftp.metadata(path).await?,
            now => now?,
        };
        let modified = now.mtime.map(u64::from).map(Duration::from_secs);
        Ok(crate::sftp::shown_size(now.size) == self.size && modified == self.modified)
    }

    /// Ob überhaupt eine Zeit dasteht: 1970 ist keine.
    fn named(self) -> bool {
        self.modified.is_some_and(|modified| modified.as_secs() > 0)
    }

    /// Ob die Datei dieselbe ist, soweit die beiden Blicke es sagen – genug, um etwas Vollständiges stehen zu lassen.
    fn same(self, other: Self) -> bool {
        match (self.asked, other.asked) {
            (Some(one), Some(two)) => self.size == other.size && one == two,
            _ => self.modified.is_some() && self.size == other.size && self.modified == other.modified,
        }
    }

    /// Ob Größe und Zeit der Datei dieselben sind, die Zeit auf die Sekunde genau. Das verlangt, wer mitten in ihr
    /// weitermacht: Sonst stünde danach der Anfang der einen Fassung vor dem Ende der anderen.
    fn exactly_same(self, other: Self) -> bool {
        self.same(other)
            && match (self.asked, other.asked) {
                (Some(_), Some(_)) => true,
                (None, None) => self.named() && !self.vague && !other.vague,
                _ => false,
            }
    }
}

/// Wie weit eine Datei bei einem Versuch kam.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
enum Reached {
    /// Sie ist vollständig übertragen.
    Whole,
    /// Upload und von Server zu Server: So viele Bytes waren geschickt, als der Versuch endete.
    Sent(u64),
    /// Download: Die Teil-Datei liegt noch auf diesem Rechner, so lang, wie sie ist.
    Kept(PathBuf),
    /// Download, der gerade läuft: Die Teil-Datei wird geschrieben, und bis `safe` steht sie sicher auf der Platte
    /// ([`SYNC_BYTES`]). Liest ein Kern das aus der Datei, ist der davor mittendrin geendet (Absturz): Dann gilt
    /// nur, was sicher war – dahinter kann nach einem Absturz von Windows Beliebiges stehen.
    Writing { partial: PathBuf, safe: u64 },
}

impl Reached {
    /// Die Teil-Datei, die nur dieser Spur wegen auf der Platte liegt.
    fn partial(&self) -> Option<&Path> {
        match self {
            Self::Kept(partial) | Self::Writing { partial, .. } => Some(partial),
            Self::Whole | Self::Sent(_) => None,
        }
    }
}

#[derive(Serialize, Deserialize)]
struct Mark {
    /// Wie die Quelle aussah, als die Datei übertragen wurde.
    source: Stamp,
    reached: Reached,
    /// Hinauf und von Server zu Server: Der letzte Versuch wollte an dieser Stelle weitermachen, und das Ziel nahm kein Byte
    /// ([`refused`]).
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    refused: bool,
}

/// Was ein Versuch geschafft hat, Datei für Datei – benannt nach ihrer Quelle: beim Upload der lokale Pfad, sonst der
/// auf dem Server, von dem sie kommt. Ein neuer Versuch überspringt damit, was vollständig drüben ist, und setzt fort,
/// was unterwegs war. Fällt eine Spur, verschwinden mit ihr die Teil-Dateien, die nur ihretwegen liegen geblieben
/// sind – wer eine Spur nur weglegen will, gibt sie [`Trails::keep`].
#[derive(Default)]
struct Trail {
    files: HashMap<String, Mark>,
    /// Welche Datei welche Teil-Datei hat ([`place`]): Wer eine neu beginnt, fragt jede Spur danach, und das je Datei.
    partials: HashMap<PathBuf, String>,
    /// Der Rechner, an dem er lief – ein Profil kann inzwischen auf einen anderen zeigen.
    host: Option<String>,
    /// Quellen, deren Ziel ein anderer Transfer brachte ([`Stop::Foreign`]): Auch ein neuer Versuch lässt sie aus. Wer sie
    /// trotzdem übertragen will, beginnt den Transfer neu.
    foreign: HashSet<String>,
}

impl Trail {
    fn new(files: HashMap<String, Mark>, host: Option<String>, foreign: HashSet<String>) -> Self {
        let mut trail = Self::default();
        (trail.host, trail.foreign) = (host, foreign);
        for (source, mark) in files {
            trail.insert(source, mark);
        }

        trail
    }

    fn is_empty(&self) -> bool {
        self.files.is_empty() && self.foreign.is_empty()
    }

    fn insert(&mut self, source: String, mark: Mark) {
        self.remove(&source);
        if let Some(partial) = mark.reached.partial() {
            self.strike(partial);
            self.partials.insert(place(partial), source.clone());
        }

        self.files.insert(source, mark);
    }

    fn remove(&mut self, source: &str) -> Option<Mark> {
        let mark = self.files.remove(source)?;
        if let Some(partial) = mark.reached.partial() {
            self.partials.remove(&place(partial));
        }

        Some(mark)
    }

    /// Die Teil-Datei gehört dieser Spur nicht mehr; liefert, ob sie es tat. Die Datei selbst bleibt.
    fn strike(&mut self, partial: &Path) -> bool {
        match self.partials.remove(&place(partial)) {
            Some(source) => self.files.remove(&source).is_some(),
            None => false,
        }
    }

    /// Teil-Dateien, die anders geschrieben dieselbe sein können: gleich heißend, in einem anderen Ordner.
    fn namesakes<'a>(&'a self, partial: &'a Path) -> impl Iterator<Item = &'a PathBuf> {
        let others = self.partials.keys();
        others.filter(move |other| other.file_name() == partial.file_name() && *other != partial)
    }

    /// Ob an dieser Spur ein angefangenes Stück hängt (Download-Teil-Datei oder angefangener Upload/Relay).
    fn started(&self) -> bool {
        !self.partials.is_empty()
            || self
                .files
                .values()
                .any(|mark| matches!(mark.reached, Reached::Sent(sent) if sent > 0))
    }

    /// Vergisst alles, ohne etwas wegzuräumen.
    fn clear(&mut self) {
        self.files.clear();
        self.partials.clear();
    }
}

impl Drop for Trail {
    fn drop(&mut self) {
        for mark in self.files.values() {
            if let Some(partial) = mark.reached.partial() {
                remove_partial(partial);
            }
        }
    }
}

/// Räumt eine Teil-Datei weg – und nur eine solche: Der Pfad kann aus der gespeicherten Datei stammen, und was dort
/// steht, soll den Kern nie dazu bringen, etwas anderes zu löschen.
fn remove_partial(path: &Path) {
    if path.to_string_lossy().ends_with(PARTIAL_SUFFIX) {
        let _ = std::fs::remove_file(path);
    }
}

/// Ein Pfad, wie er mit anderen verglichen wird: nach seinen Teilen, unter Windows ohne Rücksicht auf Groß- und
/// Kleinschreibung.
pub(crate) fn place(path: &Path) -> PathBuf {
    if cfg!(windows) {
        path.components()
            .map(|part| part.as_os_str().to_string_lossy().to_lowercase())
            .collect()
    } else {
        path.components().collect()
    }
}

/// Woran der Kern einen Transfer wiedererkennt – wie in [`Job`]. Die Server gehören dazu: Derselbe Ordner unter demselben
/// Pfad an zwei Servern sind zwei Transfers, und was der eine bekam, hat der andere nicht.
#[derive(Clone, Debug, PartialEq, Eq)]
pub(crate) struct Key {
    pub(crate) direction: Direction,
    pub(crate) local: PathBuf,
    pub(crate) remote: String,
    pub(crate) name: Option<String>,
    pub(crate) profile: Option<String>,
    pub(crate) target: Option<String>,
}

impl Key {
    /// Ob beide dasselbe an dieselbe Stelle übertragen – gleich, an welchem Server.
    fn same_work(&self, other: &Self) -> bool {
        self.direction == other.direction
            && self.local == other.local
            && self.remote == other.remote
            && self.name == other.name
    }
}

/// So viele abgebrochene Transfers merkt sich der Kern; bei mehr fällt der älteste heraus.
const TRAILS: usize = 32;

/// Die Spuren der Transfers, die nicht zu Ende gekommen sind – bis zum nächsten Versuch, auch über das Ende des
/// Kerns hinaus: Sie stehen in `trails.json` im Datenordner. Dort steht auch, wie weit die laufenden Transfers
/// gerade sind (höchstens alle [`SAVE_INTERVAL`] neu geschrieben, und am Ende jedes Transfers): Stürzt die App ab,
/// findet der nächste Start den Stand von kurz davor – samt den Teil-Dateien, die dabei entstanden sind.
#[derive(Default)]
pub(crate) struct Trails {
    /// Ohne Datei leben die Spuren nur im Speicher.
    path: Option<PathBuf>,
    all: Mutex<VecDeque<(Key, Trail)>>,
    /// Die Spuren der laufenden Transfers, nach ihrer Nummer. Jeder Transfer schreibt in seine eigene.
    running: Mutex<Vec<(u64, Key, Held<Trail>)>>,
    /// Ob im Speicher etwas anderes steht als in der Datei.
    unsaved: AtomicBool,
    /// Wann die Datei zuletzt geschrieben wurde.
    saved_at: Mutex<Option<Instant>>,
}

/// So oft schreiben laufende Transfers ihren Stand höchstens in die Datei – bei tausenden kleiner Dateien wäre
/// sie sonst ständig in Arbeit.
const SAVE_INTERVAL: Duration = Duration::from_secs(1);

/// Nach so vielen Bytes, spätestens nach [`SYNC_INTERVAL`], schreibt ein Download seine Teil-Datei fest auf die
/// Platte und merkt sich, bis wohin sie sicher stimmt ([`Reached::Writing`]).
const SYNC_BYTES: u64 = 64 * 1024 * 1024;
const SYNC_INTERVAL: Duration = Duration::from_secs(5);

/// Was ein laufender Transfer und [`Trails`] gemeinsam halten.
type Held<T> = Arc<Mutex<T>>;

fn lock<T>(mutex: &Mutex<T>) -> std::sync::MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
}

/// `trails.json`, wie sie geschrieben wird.
#[derive(Serialize)]
struct Saving<'a> {
    version: u32,
    trails: Vec<Writing<'a>>,
}

type Writing<'a> = SavedTrail<&'a Path, &'a str, &'a HashMap<String, Mark>, &'a HashSet<String>>;
type Reading = SavedTrail<PathBuf, String, HashMap<String, Mark>, HashSet<String>>;

/// `trails.json`, wie sie gelesen wird.
#[derive(Deserialize)]
struct Saved {
    version: u32,
    trails: Vec<Reading>,
}

#[derive(Serialize, Deserialize)]
struct SavedTrail<P, S, F, G> {
    direction: Direction,
    local: P,
    remote: S,
    #[serde(default)]
    name: Option<S>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    profile: Option<S>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    target: Option<S>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    host: Option<S>,
    files: F,
    /// [`Trail::foreign`].
    #[serde(default, skip_serializing_if = "Option::is_none")]
    foreign: Option<G>,
}

const TRAILS_VERSION: u32 = 1;

impl Trails {
    /// Liest die Spuren aus dem Datenordner. Eine fehlende oder unlesbare Datei heißt: Es gibt keine – dann
    /// beginnt eben jeder Transfer von vorn.
    pub(crate) fn load(path: PathBuf) -> Self {
        let saved = std::fs::read_to_string(&path)
            .ok()
            .and_then(|text| serde_json::from_str::<Saved>(&text).ok())
            .filter(|saved| saved.version == TRAILS_VERSION);
        let all = saved
            .into_iter()
            .flat_map(|saved| saved.trails)
            .map(|trail| {
                let key = Key {
                    direction: trail.direction,
                    local: trail.local,
                    remote: trail.remote,
                    name: trail.name,
                    profile: trail.profile,
                    target: trail.target,
                };
                let foreign = trail.foreign.unwrap_or_default();
                (key, Trail::new(trail.files, trail.host, foreign))
            })
            .collect();
        Self {
            path: Some(path),
            all: Mutex::new(all),
            running: Mutex::default(),
            unsaved: AtomicBool::new(false),
            saved_at: Mutex::default(),
        }
    }

    fn all(&self) -> std::sync::MutexGuard<'_, VecDeque<(Key, Trail)>> {
        lock(&self.all)
    }

    /// Ein Transfer beginnt: Seine Spur steht ab jetzt mit in der Datei.
    fn start(&self, transfer: u64, key: Key, trail: Arc<Mutex<Trail>>) {
        lock(&self.running).push((transfer, key, trail));
    }

    /// Ein Transfer ist zu Ende; was aus seiner Spur wird, entscheidet er selbst ([`Trails::keep`]).
    fn finish(&self, transfer: u64) {
        lock(&self.running).retain(|(number, _, _)| *number != transfer);
        self.unsaved.store(true, Ordering::Relaxed);
    }

    /// Ein laufender Transfer ist weitergekommen. Geschrieben wird höchstens alle [`SAVE_INTERVAL`].
    fn changed(&self) {
        self.unsaved.store(true, Ordering::Relaxed);
        let due = lock(&self.saved_at).is_none_or(|saved| saved.elapsed() >= SAVE_INTERVAL);
        if due {
            self.save();
        }
    }

    /// Holt die Spur eines Transfers heraus. Wer sie nicht benutzt, lässt sie fallen – ein Transfer, der ohne sie
    /// neu beginnt, macht sie ungültig. Eine, die keinen Server nennt (bis 0.7.0), gehört zu keinem ([`Trails::retain`]), und
    /// eine von einem anderen Rechner gehört nicht zu diesem, auch wenn das Profil dasselbe ist.
    fn take(&self, key: &Key, host: Option<&str>) -> Option<Trail> {
        key.profile.as_ref()?;
        let mut all = self.all();
        let here = |trail: &Trail| trail.host.is_none() || host.is_none() || trail.host.as_deref() == host;
        let index = all.iter().position(|(other, trail)| other == key && here(trail))?;
        self.unsaved.store(true, Ordering::Relaxed);
        all.remove(index).map(|(_, trail)| trail)
    }

    /// Eine Teil-Datei wird neu begonnen: Was andere Spuren in ihr liegen haben – eine Datei gleichen Namens, in denselben
    /// Ordner geholt –, ist damit weg. Auch die eines Transfers, der noch auf seinen Platz wartet (seine Spur hat er schon);
    /// nur nicht die eigene (`transfer`).
    fn disown(&self, partial: &Path, transfer: u64) {
        let strike = |trail: &mut Trail| {
            if trail.strike(partial) {
                self.unsaved.store(true, Ordering::Relaxed);
            }
        };
        // In derselben Reihenfolge wie beim Speichern.
        let mut all = self.all();
        all.iter_mut().for_each(|(_, trail)| strike(trail));
        for (number, _, trail) in lock(&self.running).iter() {
            if *number != transfer {
                strike(&mut lock(trail));
            }
        }
    }

    /// Was andere Spuren unter demselben Dateinamen kennen ([`Trail::namesakes`]).
    fn namesakes(&self, partial: &Path, transfer: u64) -> Vec<PathBuf> {
        let partial = place(partial);
        let all = self.all();
        let mut found: Vec<PathBuf> = all
            .iter()
            .flat_map(|(_, trail)| trail.namesakes(&partial))
            .cloned()
            .collect();
        for (number, _, trail) in lock(&self.running).iter() {
            if *number != transfer {
                found.extend(lock(trail).namesakes(&partial).cloned());
            }
        }

        found
    }

    fn keep(&self, key: Key, trail: Trail) {
        let mut all = self.all();
        if let Some(index) = all.iter().position(|(other, _)| other == &key)
            && let Some((_, mut old)) = all.remove(index)
        {
            // Der alte Stand fällt – aber nicht die Teil-Dateien, die auch der neue kennt.
            for partial in trail.files.values().filter_map(|mark| mark.reached.partial()) {
                old.strike(partial);
            }
        }

        // Zuerst fällt die älteste ohne angefangene Datei – bevor die neue dazu kommt, sonst fiele sie selbst sofort.
        while all.len() >= TRAILS {
            let without = all.iter().position(|(_, trail)| !trail.started());
            all.remove(without.unwrap_or(0));
        }

        all.push_back((key, trail));

        self.unsaved.store(true, Ordering::Relaxed);
    }

    /// Behält nur die Spuren dieser Transfers: Die übrigen zeigt die App nicht mehr, niemand wird sie fortsetzen. Eine Spur
    /// ohne Server (bis 0.7.0) bekommt den ihres Transfers, wenn es genau eine solche und genau einen solchen gibt. Ist es
    /// nicht eindeutig, wird sie nicht fortgesetzt, aber auch nicht weggeräumt: Vielleicht ist es doch die des Transfers, den
    /// die App noch zeigt.
    pub(crate) fn retain(&self, keys: &[Key]) {
        {
            let mut all = self.all();
            for index in 0..all.len() {
                let key = all[index].0.clone();
                if key.profile.is_some() {
                    continue;
                }

                let alone = all
                    .iter()
                    .filter(|(other, _)| other.profile.is_none() && other.same_work(&key))
                    .count()
                    == 1;
                let mut jobs: Vec<&Key> = keys
                    .iter()
                    .filter(|job| job.profile.is_some() && job.same_work(&key))
                    .collect();
                jobs.dedup();
                if let ([job], true) = (jobs.as_slice(), alone)
                    && !all.iter().any(|(other, _)| other == *job)
                {
                    all[index].0 = (*job).clone();
                    self.unsaved.store(true, Ordering::Relaxed);
                }
            }

            let before = all.len();
            all.retain(|(key, _)| {
                keys.contains(key) || (key.profile.is_none() && keys.iter().any(|job| job.same_work(key)))
            });
            if all.len() != before {
                self.unsaved.store(true, Ordering::Relaxed);
            }
        }

        self.save();
    }

    /// Schreibt die Spuren in den Datenordner, wenn sich seit dem letzten Mal etwas geändert hat.
    pub(crate) fn save(&self) {
        let Some(path) = &self.path else {
            return;
        };
        // Wer die gespeicherten Spuren hält, schreibt – so überholt nie ein älterer Stand einen neueren.
        let all = self.all();
        if !self.unsaved.swap(false, Ordering::Relaxed) {
            return;
        }

        let running = lock(&self.running);
        let current: Vec<_> = running.iter().map(|(_, key, trail)| (key, lock(trail))).collect();
        let saving = Saving {
            version: TRAILS_VERSION,
            trails: all
                .iter()
                .map(|(key, trail)| (key, trail))
                .chain(current.iter().map(|(key, trail)| (*key, &**trail)))
                .filter(|(_, trail)| !trail.is_empty())
                .map(|(key, trail)| SavedTrail {
                    direction: key.direction,
                    local: key.local.as_path(),
                    remote: key.remote.as_str(),
                    name: key.name.as_deref(),
                    profile: key.profile.as_deref(),
                    target: key.target.as_deref(),
                    host: trail.host.as_deref(),
                    files: &trail.files,
                    foreign: Some(&trail.foreign).filter(|foreign| !foreign.is_empty()),
                })
                .collect(),
        };

        // Geht das Schreiben schief, bleibt der Stand im Speicher gültig; nur ein Neustart wüsste nichts davon.
        if let Ok(text) = serde_json::to_string(&saving) {
            let _ = crate::profiles::write_atomically(path, &text);
        }
        *lock(&self.saved_at) = Some(Instant::now());
    }
}

impl Drop for Trails {
    fn drop(&mut self) {
        // Der Kern endet, die Spuren bleiben gültig: Sie stehen in der Datei, und die Teil-Dateien bleiben liegen –
        // auch die der Transfers, die nicht mehr rechtzeitig zu Ende kamen.
        self.save();
        for (_, trail) in self.all().iter_mut() {
            trail.clear();
        }
        for (_, _, trail) in lock(&self.running).iter() {
            lock(trail).clear();
        }
    }
}

impl From<Failure> for Stop {
    fn from(failure: Failure) -> Self {
        Self::Failed(failure)
    }
}

impl From<russh_sftp::client::error::Error> for Stop {
    fn from(error: russh_sftp::client::error::Error) -> Self {
        Self::Failed(error.into())
    }
}

impl From<std::io::Error> for Stop {
    fn from(error: std::io::Error) -> Self {
        Self::Failed(error.into())
    }
}

struct Progress<'a> {
    shared: &'a Shared,
    transfer: u64,
    halt: watch::Receiver<Option<Halt>>,
    // Mehrere Dateien eines Verzeichnisses laufen nebeneinander und zählen alle hier hinein.
    bytes: AtomicU64,
    total: AtomicU64,
    /// Fertige und alle Dateien – der Fortschritt, wenn es keine Bytes gibt.
    files_done: AtomicU64,
    files: AtomicU64,
    /// So viel war von einem Versuch davor schon übertragen und ging nicht noch einmal über die Leitung; 0 = alles
    /// von vorn.
    resumed: AtomicU64,
    reported: Mutex<Instant>,
    /// Obergrenze für die Bytes dieses Transfers, siehe [`Job::limit`].
    limit: Option<u64>,
    /// Was am Ziel bleibt, siehe [`Job::keep`].
    keep: Option<crate::protocol::Keep>,
    /// Zeit und Rechte der Quelle mitnehmen, siehe [`Job::preserve`].
    preserve: bool,
    /// Was ein Ordner-Transfer auslässt, siehe [`Job::exclude`].
    exclude: Excludes,
    /// Zu Beginn, was der Versuch davor geschafft hat; jede Datei nimmt ihren Eintrag heraus und trägt ein, wie
    /// weit sie diesmal kam. [`Trails`] schreibt sie unterwegs mit in die Datei.
    trail: Arc<Mutex<Trail>>,
    /// Dateien, deren Ziel beim Versuch davor nicht weitermachen wollte ([`Mark::refused`]).
    refused: Mutex<HashSet<String>>,
    /// Seine Wartenummer, siehe [`Job::ticket`].
    ticket: u64,
    side: Side,
    from: String,
    /// Was er am Ziel anfasst.
    touched: Mutex<Left>,
    /// Was von einem Ordner ausblieb, weil ein anderer Transfer es brachte.
    foreign: Mutex<Vec<String>>,
}

/// Die erste von mehreren Dateien und wie viele es noch sind.
fn named(names: &[String]) -> Option<String> {
    let first = names.first()?;
    Some(match names.len() {
        1 => first.clone(),
        count => format!("{first} (+{})", count - 1),
    })
}

/// Hält fest, was ein Transfer hinterließ, ehe sein Platz frei wird – auch wenn er nicht bis an sein Ende kam.
struct Leaving<'a, 'b>(&'a Progress<'b>);

impl Drop for Leaving<'_, '_> {
    fn drop(&mut self) {
        let left = self.0.left_behind(self.0.cancelled());
        if self.0.shared.transfer_slots.leave_behind(left) {
            self.0.shared.emit(Event::Warning {
                code: "transfers_remembered",
                message: format!(
                    "more than {LEFT_LIMIT} places written by transfers: beyond that, a waiting transfer may overwrite them"
                ),
            });
        }
    }
}

impl Progress<'_> {
    /// Beginnt von vorn: Er musste warten, und inzwischen kann alles anders sein.
    fn restart(&self) {
        let counted = [&self.bytes, &self.total, &self.files_done, &self.files, &self.resumed];
        for number in counted {
            number.store(0, Ordering::Relaxed);
        }
    }

    /// Die Stelle mit diesem Pfad am Ziel; er ist aufgelöst ([`targets`]).
    fn point(&self, path: &str) -> Point {
        Point::new(
            |server, path| self.shared.transfer_slots.hash(server, path),
            &self.side,
            path,
        )
    }

    /// Die Stelle einer Datei am Server: ihr Ordner und ihr Name – und, ist der Name ein Link, auch das, worauf er zeigt.
    fn spot(&self, found: &targets::Found) -> Spot {
        Spot {
            at: self.point(&found.real),
            through: found.link.as_ref().map(|link| Box::new(self.point(link))),
        }
    }

    /// Beansprucht alles, was er schreiben wird – bevor er etwas davon ansieht oder anfasst.
    fn claim<'a>(&self, spots: impl Iterator<Item = &'a Spot>) -> Result<(), Stop> {
        let places = spots.flat_map(Spot::points).map(|point| point.loose).collect();
        if self.shared.transfer_slots.claim(self.ticket, places) {
            Ok(())
        } else {
            Err(Stop::Taken)
        }
    }

    /// Woher eine Datei kommt, als Zahl.
    fn origin(&self, source: &str) -> u64 {
        let hash = |path: &str| self.shared.transfer_slots.hash(&self.from, path);
        if self.from.is_empty() {
            hash(&place(Path::new(source)).to_string_lossy())
        } else {
            hash(source)
        }
    }

    /// Von jetzt an fasst er die Datei am Ziel an. Liegt dort, was ein anderer Transfer hinterließ, seit dieser eingereiht ist
    /// – fertig oder zum Fortsetzen –, gilt, was die App davor fragte, dafür nicht: Es bleibt ([`Stop::Foreign`]). Nur was aus
    /// derselben Quelle kam, darf sie ersetzen. `there` sieht nach, ob es noch da ist; `path` nennt die Meldung.
    async fn begin(
        &self,
        spot: &Spot,
        source: &str,
        path: &str,
        there: impl Future<Output = Result<bool, Stop>>,
    ) -> Result<(), Stop> {
        // Schon beim Versuch davor lag dort, was ein anderer brachte: „Wiederholen“ überschreibt es nicht – solange es dort
        // noch liegt.
        let before = self.trail().foreign.contains(source);
        let origin = self.origin(source);
        let foreign = before
            || spot.points().any(|point| {
                let touched = lock(&self.touched);
                // Auch zwei Dateien eines Ordners können am Ziel an derselben Stelle liegen.
                let other = |place: &u64| touched.get(place).is_some_and(|rest| rest.origin != origin);
                other(&point.file)
                    || other(&point.partial)
                    || self.shared.transfer_slots.left_by_another(self.ticket, point, origin)
            });
        if foreign && there.await? {
            self.trail().foreign.insert(source.to_owned());
            self.shared.trails.changed();
            return Err(Stop::Foreign(path.to_owned()));
        }

        if before {
            self.trail().foreign.remove(source);
            self.shared.trails.changed();
        }

        let mut touched = lock(&self.touched);
        for point in spot.points() {
            let begun = Rest {
                until: 0,
                loose: point.loose,
                origin,
                done: false,
                half: false,
                given_up: false,
            };
            touched.insert(point.file, begun);
            touched.insert(point.partial, begun);
        }

        Ok(())
    }

    /// Eine Datei eines Ordners, die ein anderer Transfer brachte, bleibt aus; die übrigen gehen weiter.
    fn pass_over(&self, result: Result<(), Stop>, size: u64) -> Result<(), Stop> {
        match result {
            Err(Stop::Foreign(path)) => {
                self.unexpect(size);
                self.files.fetch_sub(1, Ordering::Relaxed);
                lock(&self.foreign).push(path);
                Ok(())
            }
            result => result,
        }
    }

    /// Das Ende eines Ordners: Es nennt, was ausblieb.
    fn passed_over(&self) -> Result<(), Stop> {
        let mut foreign = lock(&self.foreign);
        foreign.sort_unstable();
        match named(&foreign) {
            Some(names) => Err(Stop::Foreign(names)),
            None => Ok(()),
        }
    }

    /// Was es dort schon gab, ist zum Überschreiben geöffnet – und ab jetzt keine ganze Datei mehr.
    fn overwriting(&self, spot: &Spot) {
        let mut touched = lock(&self.touched);
        for point in spot.points() {
            if let Some(rest) = touched.get_mut(&point.file) {
                rest.half = true;
            }
        }
    }

    /// Die Datei ist am Ziel angekommen – oder nicht: Dann liegt dort nur noch etwas von ihr, wenn sie schon angefasst war oder
    /// die Spur ihre Teil-Datei kennt.
    fn ended(&self, spot: &Spot, source: &str, arrived: bool) {
        let origin = self.origin(source);
        let known = self.trail().files.contains_key(source);
        let mut touched = lock(&self.touched);
        for point in spot.points() {
            let Some(rest) = touched.get_mut(&point.file).filter(|rest| rest.origin == origin) else {
                continue;
            };
            rest.done = arrived;
            let changed = arrived || rest.half;
            if !changed {
                touched.remove(&point.file);
            }
            if changed || !known {
                touched.remove(&point.partial);
            }
        }
    }

    /// Was er am Ziel hinterlässt. Wer abgebrochen wurde, gibt auf, was nicht fertig ist.
    fn left_behind(&self, cancelled: bool) -> Left {
        let mut touched = std::mem::take(&mut *lock(&self.touched));
        for rest in touched.values_mut() {
            rest.given_up |= cancelled && !rest.done;
        }

        touched
    }

    /// Was die Regel für Vorhandenes an einer Stelle gilt, an der am Server geschrieben wird: keine, wenn dort eine halbe
    /// Datei liegt – die ist nichts Vorhandenes.
    fn keep_at(&self, spot: &Spot) -> Option<crate::protocol::Keep> {
        let half = |point| self.shared.transfer_slots.left_half(self.ticket, point);
        self.keep.filter(|_| !spot.points().any(half))
    }

    fn trail(&self) -> std::sync::MutexGuard<'_, Trail> {
        lock(&self.trail)
    }

    /// Ob der Versuch davor nach der Zeit dieser Datei fragte – und damit, ob an der Antwort etwas hängt.
    fn asked_before(&self, source: &str) -> bool {
        self.trail()
            .files
            .get(source)
            .is_some_and(|mark| mark.source.asked.is_some())
    }

    /// Ein Versuch ist gescheitert, ehe er etwas änderte: Es gilt weiter, was der davor geschafft hatte.
    fn restore(&self, source: &str, stamp: Stamp, before: Option<Reached>) {
        if let Some(before) = before
            && !self.trail().files.contains_key(source)
        {
            let refused = lock(&self.refused).contains(source);
            self.note_mark(source, stamp, before, refused);
        }
    }

    /// Nimmt eine Datei aus der Spur – ihre Teil-Datei ist schon weg.
    fn forget(&self, source: &str) {
        let removed = self.trail().remove(source);
        if removed.is_some() {
            self.shared.trails.changed();
        }
    }

    /// Wie weit die Datei beim Versuch davor kam – wenn ihre Quelle seither dieselbe geblieben ist.
    fn earlier(&self, source: &str, stamp: Stamp) -> Option<Reached> {
        let mark = self.trail().remove(source)?;
        let same = match mark.reached {
            Reached::Whole => mark.source.same(stamp),
            _ => mark.source.exactly_same(stamp),
        };
        if same {
            if mark.refused {
                lock(&self.refused).insert(source.to_owned());
            }

            return Some(mark.reached);
        }

        // Die Quelle ist eine andere geworden: Was von der alten liegen blieb, passt zu nichts mehr.
        if let Some(partial) = mark.reached.partial() {
            remove_partial(partial);
        }

        None
    }

    fn note(&self, source: &str, stamp: Stamp, reached: Reached) {
        self.note_mark(source, stamp, reached, false);
    }

    fn note_mark(&self, source: &str, stamp: Stamp, reached: Reached, refused: bool) {
        let mark = Mark {
            source: stamp,
            reached,
            refused,
        };
        self.trail().insert(source.to_owned(), mark);
        self.shared.trails.changed();
    }

    /// Das Ziel wollte an der Stelle `from` nicht weitermachen. Beim zweiten Mal in Folge gilt, dass es das nie tut: Der
    /// nächste Versuch beginnt von vorn – sonst scheiterte er für immer. Vergessen wird die Datei nicht: Sonst gälte wieder,
    /// was die App als Stelle nennt.
    fn note_refused(&self, source: &str, stamp: Stamp, from: u64) {
        let again = lock(&self.refused).contains(source);
        let from = if again { 0 } else { from };
        self.note_mark(source, stamp, Reached::Sent(from), !again);
    }

    /// Dateien, die ein Transfer ausließ, weil ihr Name der ist, unter dem eine andere unterwegs ist.
    fn left_out(&self, names: &[String]) {
        if let Some(message) = named(names) {
            self.shared.emit(Event::Warning {
                code: "left_out",
                message,
            });
        }
    }

    /// Eine Datei, die der Versuch davor vollständig übertragen hat, geht nicht noch einmal über die Leitung.
    fn skip(&self, bytes: u64) {
        self.resumed.fetch_add(bytes, Ordering::Relaxed);
        self.bytes.fetch_add(bytes, Ordering::Relaxed);
        self.report();
    }

    fn emit(&self, phase: TransferPhase, message: Option<String>) {
        *self.reported.lock().unwrap_or_else(|poisoned| poisoned.into_inner()) = Instant::now();
        self.shared.emit(Event::TransferState {
            transfer: self.transfer,
            state: phase,
            bytes: self.bytes.load(Ordering::Relaxed),
            total: self.total.load(Ordering::Relaxed),
            files_done: self.files_done.load(Ordering::Relaxed),
            files: self.files.load(Ordering::Relaxed),
            resumed: Some(self.resumed.load(Ordering::Relaxed)).filter(|from| *from > 0),
            message,
        });
    }

    /// Eine Datei geht ab `from` weiter: Was davor liegt, ist schon am Ziel und zählt als übertragen.
    fn resume(&self, from: u64) {
        self.resumed.fetch_add(from, Ordering::Relaxed);
        self.bytes.fetch_add(from, Ordering::Relaxed);
        self.emit(TransferPhase::Running, None);
    }

    /// Nimmt weitere Bytes in die Gesamtmenge auf.
    fn expect(&self, bytes: u64) {
        self.total.fetch_add(bytes, Ordering::Relaxed);
    }

    /// Nimmt Bytes wieder aus der Gesamtmenge.
    fn unexpect(&self, bytes: u64) {
        self.total.fetch_sub(bytes, Ordering::Relaxed);
    }

    /// So viele Dateien überträgt der Transfer; steht fest, wenn der Baum erfasst ist.
    fn expect_files(&self, files: usize) {
        self.files.fetch_add(files as u64, Ordering::Relaxed);
    }

    /// Eine Datei ist fertig – übertragen oder übersprungen. Bei lauter leeren Dateien ist das der einzige
    /// Fortschritt, deshalb wird er auch gemeldet.
    fn file_done(&self) {
        self.files_done.fetch_add(1, Ordering::Relaxed);
        self.report();
    }

    /// Bremst nach einem übertragenen Block, wenn eine Obergrenze für die Bandbreite gilt ([`Limiter`]).
    async fn throttle(&self, bytes: usize) {
        self.shared.limiter.take(bytes).await;
    }

    /// Zählt weiter, meldet höchstens alle [`PROGRESS_INTERVAL`] und prüft, ob abgebrochen wurde.
    fn advance(&self, bytes: usize) -> Result<(), Stop> {
        let so_far = self.bytes.fetch_add(bytes as u64, Ordering::Relaxed) + bytes as u64;

        // Die Grenze gilt dem, was wirklich ankommt – nicht der Größe, die der Server vorher genannt hat.
        if self.limit.is_some_and(|limit| so_far > limit) {
            return Err(Stop::Failed(Failure {
                code: "too_large",
                message: "the server sent more than the size it had announced allows".to_owned(),
            }));
        }

        self.check()?;
        self.report();
        Ok(())
    }

    /// Meldet den Stand, wenn die letzte Meldung [`PROGRESS_INTERVAL`] her ist.
    fn report(&self) {
        let due = self
            .reported
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .elapsed()
            >= PROGRESS_INTERVAL;
        if due {
            self.emit(TransferPhase::Running, None);
        }
    }

    /// Ob der Benutzer den Transfer abgebrochen hat (Abbrechen, Tab zu) – auch wenn die Datei, die gerade lief, das
    /// als Fehler der Verbindung erlebt hat.
    fn cancelled(&self) -> bool {
        *self.halt.borrow() == Some(Halt::Cancelled)
    }

    fn check(&self) -> Result<(), Stop> {
        match *self.halt.borrow() {
            None => Ok(()),
            Some(Halt::Cancelled) => Err(Stop::Cancelled),
            Some(Halt::Lost) => Err(Stop::Failed(Failure {
                code: "connection",
                message: "the connection was closed".to_owned(),
            })),
        }
    }
}

/// Läuft, bis der Transfer fertig, gescheitert oder abgebrochen ist, und meldet das Ende.
pub(crate) async fn run(
    shared: Arc<Shared>,
    sftp: Arc<SftpSession>,
    job: Job,
    mut halt: watch::Receiver<Option<Halt>>,
) {
    // Was der Versuch davor geschafft hat, gilt nur für einen, den die App als neuen Versuch ausweist. Jeder andere
    // Transfer derselben Dateien beginnt von vorn – und was der alte liegen ließ, ist damit überholt.
    let key = job.key();
    let earlier = shared
        .trails
        .take(&key, job.host.as_deref())
        .filter(|_| job.resume.is_some());
    let mut trail = earlier.unwrap_or_default();
    trail.host.clone_from(&job.host);
    let progress = Progress {
        shared: &shared,
        transfer: job.transfer,
        halt: halt.clone(),
        bytes: AtomicU64::new(0),
        total: AtomicU64::new(0),
        files_done: AtomicU64::new(0),
        files: AtomicU64::new(0),
        resumed: AtomicU64::new(0),
        reported: Mutex::new(Instant::now()),
        trail: Arc::new(Mutex::new(trail)),
        refused: Mutex::default(),
        ticket: job.ticket,
        side: job.side.clone(),
        from: job.from.clone(),
        touched: Mutex::default(),
        foreign: Mutex::default(),
        limit: job.limit,
        keep: job.keep,
        preserve: job.preserve,
        exclude: job.exclude.clone(),
    };
    shared.trails.start(job.transfer, key.clone(), progress.trail.clone());
    progress.emit(TransferPhase::Queued, None);

    let (slot, outcome) = loop {
        // Auf einen freien Platz warten – oder auf den Abbruch, je nachdem, was zuerst kommt.
        let slot = tokio::select! {
            slot = shared.transfer_slots.acquire(job.ticket) => Some(slot),
            _ = halt.wait_for(Option::is_some) => {
                shared.transfer_slots.leave(job.ticket);
                None
            }
        };
        if slot.is_none() {
            break (None, Err(progress.check().err().unwrap_or(Stop::Cancelled)));
        }

        progress.emit(TransferPhase::Running, None);
        let _leaving = Leaving(&progress);
        match transfer(&sftp, &job, &progress).await {
            // Sein Ziel gehört gerade einem anderen: Er steht wieder in der Reihe, und die Zeile sagt es.
            Err(Stop::Taken) => {
                drop(slot);
                progress.restart();
                progress.emit(TransferPhase::Queued, None);
            }
            outcome => break (slot, outcome),
        }
    };

    // Schließt der Benutzer die Sitzung, erlebt die Datei, die gerade läuft, das als Fehler der Verbindung.
    // Gewollt war es trotzdem.
    let outcome = match outcome {
        Err(Stop::Failed(_) | Stop::Foreign(_) | Stop::Itself(_)) if progress.cancelled() => Err(Stop::Cancelled),
        Err(Stop::Foreign(names)) => Err(Stop::Failed(Failure {
            code: "exists",
            message: format!("{names} was written by another transfer in the meantime"),
        })),
        Err(Stop::Itself(path)) => Err(Stop::Failed(Failure {
            code: "exists",
            message: format!("{path} is where it would be read from"),
        })),
        other => other,
    };

    // Erst festhalten, was dieser Versuch geschafft hat (nach einem guten Ende fällt die Spur), dann den Transfer
    // vergessen, dann das Ende melden: Wer das Ende gesehen hat, findet den Transfer im Kern nicht mehr vor – und
    // für einen neuen Versuch schon alles vor. Wer wartet, bis der Kern keinen Transfer mehr kennt (sein Ende), kann
    // sich darauf verlassen, dass die Spuren gespeichert sind.
    let trail = std::mem::take(&mut *progress.trail());
    shared.trails.finish(job.transfer);
    if outcome.is_err() && !trail.is_empty() {
        shared.trails.keep(key, trail);
    } else {
        drop(trail);
    }

    shared.trails.save();
    // Erst jetzt kommt an die Reihe, wer an dieselbe Stelle schreiben will: Die Spur ist weggelegt, und was sie kennt, sagt
    // [`Trails::disown`] ihr ab.
    drop(slot);
    shared.forget_transfer(job.transfer);

    match outcome {
        Ok(()) => {
            progress
                .bytes
                .store(progress.total.load(Ordering::Relaxed), Ordering::Relaxed);
            progress.emit(TransferPhase::Completed, None);
        }
        Err(Stop::Cancelled | Stop::Taken | Stop::Foreign(_) | Stop::Itself(_)) => {
            progress.emit(TransferPhase::Cancelled, None)
        }
        Err(Stop::Failed(failure)) => progress.emit(
            TransferPhase::Failed,
            Some(format!("{}: {}", failure.code, failure.message)),
        ),
    }
}

/// Die Übertragung selbst.
async fn transfer(shared: &Arc<SftpSession>, job: &Job, progress: &Progress<'_>) -> Result<(), Stop> {
    // Wer Zeiten erhält, liest sie auf beiden Seiten in UTC, mit jeder Regel: Gesetzt werden sie in UTC, und mit der Uhr
    // des Servers verglichen läge eine Änderung aus Stunden scheinbar davor.
    if job.preserve {
        crate::times::of(shared).ask();
        if let Some(target) = &job.relay {
            crate::times::of(target).ask();
        }
    }

    let sftp = if job.preserve {
        crate::shellfs::in_utc(shared).await?
    } else {
        Arc::clone(shared)
    };
    let target = match &job.relay {
        Some(target) if job.preserve => Some(crate::shellfs::in_utc(target).await?),
        other => other.clone(),
    };
    // Auf einer langsamen Leitung liefe sonst die Frist der vorausgeschickten Anfragen ab – auch die des Dateibrowsers in
    // der Sitzung daneben, der sich die Leitung damit teilt.
    let _patient = [&sftp, shared].map(|sftp| crate::metered::patient(sftp));
    let sessions = [target.as_deref(), job.relay.as_deref()];
    let _patient_target = sessions.map(|sftp| sftp.map(crate::metered::patient));
    match job.direction {
        Direction::Upload => {
            upload(
                &sftp,
                &job.local,
                &job.remote,
                job.name.as_deref(),
                job.only.as_deref(),
                job.resume,
                progress,
            )
            .await
        }
        Direction::Relay => match (&target, job.local.to_str()) {
            (Some(target), Some(directory)) => {
                relay(&sftp, &job.remote, job.name.as_deref(), target, directory, progress).await
            }
            _ => Err(unsafe_name(&job.local.display().to_string()).into()),
        },
        Direction::Download => {
            download(
                &sftp,
                &job.remote,
                &job.local,
                job.name.as_deref(),
                job.only.as_deref(),
                progress,
            )
            .await
        }
    }
}

/// Lässt alle Aufgaben nebeneinander laufen und wartet, bis jede fertig ist.
async fn join_all<F: Future>(futures: Vec<F>) -> Vec<F::Output> {
    let mut running: Vec<_> = futures.into_iter().map(|future| (Box::pin(future), None)).collect();
    std::future::poll_fn(|context| {
        let mut pending = false;
        for (future, output) in &mut running {
            if output.is_none() {
                match future.as_mut().poll(context) {
                    Poll::Ready(value) => *output = Some(value),
                    Poll::Pending => pending = true,
                }
            }
        }

        if pending { Poll::Pending } else { Poll::Ready(()) }
    })
    .await;
    running.into_iter().filter_map(|(_, output)| output).collect()
}

/// Arbeitet die Dateien eines Verzeichnisses ab, höchstens `at_once` zugleich ([`files_at_once`]). Scheitert eine oder wird
/// abgebrochen, beginnt keine neue mehr; die laufenden kommen noch zu ihrem Ende und räumen dabei ihre Teil-Datei
/// selbst weg – deshalb wird hier auf alle gewartet, statt beim ersten Fehler alles fallen zu lassen.
async fn each<T, W, R>(items: Vec<T>, at_once: usize, work: W) -> Result<(), Stop>
where
    W: Fn(T) -> R,
    R: Future<Output = Result<(), Stop>>,
{
    map(items, at_once, work).await.map(|_| ())
}

/// Wie [`each`], mit einem Ergebnis je Eintrag: Höchstens `at_once` laufen zugleich, die Ergebnisse stehen in der
/// Reihenfolge der Einträge – gleich, welcher zuerst fertig war.
async fn map<T, W, R, O>(items: Vec<T>, at_once: usize, work: W) -> Result<Vec<O>, Stop>
where
    W: Fn(T) -> R,
    R: Future<Output = Result<O, Stop>>,
{
    let results: Mutex<Vec<Option<O>>> = Mutex::new(items.iter().map(|_| None).collect());
    let queue = Mutex::new(items.into_iter().enumerate());
    let stopped = AtomicBool::new(false);
    let (queue, results, stopped, work) = (&queue, &results, &stopped, &work);
    let worker = || async move {
        loop {
            if stopped.load(Ordering::Relaxed) {
                return Ok(());
            }

            let next = queue.lock().unwrap_or_else(|poisoned| poisoned.into_inner()).next();
            let Some((index, item)) = next else {
                return Ok(());
            };
            match work(item).await {
                Ok(output) => results.lock().unwrap_or_else(|poisoned| poisoned.into_inner())[index] = Some(output),
                Err(stop) => {
                    stopped.store(true, Ordering::Relaxed);
                    return Err(stop);
                }
            }
        }
    };

    let workers: Vec<_> = (0..at_once).map(|_| worker()).collect();
    join_all(workers).await.into_iter().collect::<Result<(), Stop>>()?;
    Ok(results
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
        .drain(..)
        .flatten()
        .collect())
}

async fn upload(
    sftp: &SftpSession,
    local: &Path,
    remote_directory: &str,
    name: Option<&str>,
    only: Option<&[String]>,
    resume: Option<u64>,
    progress: &Progress<'_>,
) -> Result<(), Stop> {
    // Ohne eigenen Namen heißt das Ziel wie die lokale Datei. Ein genannter Name muss ein einzelner Name sein –
    // das Ziel liegt immer im genannten Verzeichnis.
    let name = match name {
        Some(name) if name.is_empty() || name == "." || name == ".." || name.contains('/') => {
            return Err(unsafe_name(name).into());
        }
        Some(name) => name,
        None => local
            .file_name()
            .and_then(|name| name.to_str())
            .ok_or_else(|| unsafe_name(&local.display().to_string()))?,
    };
    let target = join(remote_directory, name);

    let metadata = tokio::fs::symlink_metadata(local).await?;
    if !metadata.is_dir() {
        // Gelesen wird nur eine gewöhnliche Datei, auch hinter einem Verweis: Eine Pipe hielte den Transfer für immer an, ein Gerät
        // wie /dev/zero liefe ohne Ende. Das gilt für alles, was die App nennt – aus dem Dialog, gezogen aus dem Dateimanager.
        let metadata = if metadata.file_type().is_symlink() {
            tokio::fs::metadata(local).await?
        } else {
            metadata
        };
        if !metadata.is_file() {
            return Err(not_a_file(&local.display().to_string()).into());
        }

        // Ob die Datei hier noch dieselbe ist, hat die App geprüft, bevor sie `resume` nannte.
        progress.expect(metadata.len());
        progress.expect_files(1);
        let spot = progress.spot(&targets::find(sftp, &target).await?);
        progress.claim(std::iter::once(&spot))?;
        let file = Outgoing {
            local: local.to_owned(),
            remote: target,
            stamp: Stamp::local(&metadata),
            spot,
        };
        // Wie viel geschickt war, nennt die App – nach einem Absturz weiß es nur die Spur des Kerns (unterwegs
        // mitgeschrieben, siehe [`copy_up`]). Die ist dann die genauere Zahl.
        // Nennt ihr Laufwerk keine Zeit, kann auch die App nicht wissen, ob sie noch dieselbe ist.
        // Kennt die Spur die Datei und passt sie nicht, weiß sie es besser.
        let known = progress.trail().files.contains_key(&file.source());
        let earlier = progress
            .earlier(&file.source(), file.stamp)
            .or(resume.filter(|_| !known && file.stamp.named()).map(Reached::Sent));
        return upload_file(sftp, &file, false, earlier, progress).await;
    }

    // Bei einem Verzeichnis sagt die Zahl der App nichts über die einzelne Datei: Mehrere liefen nebeneinander.
    // Wie weit jede kam, weiß der Kern selbst ([`Trail`]) – und prüft auch selbst, ob sie hier noch dieselbe ist.

    // Erst den ganzen Baum erfassen: Dann steht die Gesamtgröße fest, bevor das erste Byte fließt.
    let mut directories = vec![(local.to_owned(), target.clone())];
    let mut files = Vec::new();
    let mut index = 0;
    while index < directories.len() {
        let (directory, remote) = directories[index].clone();
        index += 1;
        let mut entries = tokio::fs::read_dir(&directory).await?;
        while let Some(entry) = entries.next_entry().await? {
            progress.check()?;
            let Some(name) = entry.file_name().to_str().map(str::to_owned) else {
                continue;
            };
            // Was der Benutzer ausschließt, bleibt hier – und ein ausgeschlossener Ordner wird nicht betreten.
            if below(&join(&remote, &name), &target).is_some_and(|relative| progress.exclude.skips(relative)) {
                continue;
            }

            // Links werden übersprungen statt verfolgt: Ein Link im Kreis würde nie enden.
            let kind = entry.file_type().await?;
            if kind.is_dir() {
                directories.push((entry.path(), join(&remote, &name)));
            } else if kind.is_file() {
                let metadata = entry.metadata().await?;
                files.push(Outgoing {
                    local: entry.path(),
                    remote: join(&remote, &name),
                    stamp: Stamp::local(&metadata),
                    spot: Spot::default(),
                });
            }
        }
    }

    // Ein Abgleich schickt nur die genannten Dateien – und legt nur die Verzeichnisse an, in denen eine von ihnen
    // liegt.
    if let Some(only) = only {
        let wanted: HashSet<&str> = only.iter().map(String::as_str).collect();
        files.retain(|file| below(&file.remote, &target).is_some_and(|relative| wanted.contains(relative)));
        directories
            .retain(|(_, remote)| *remote == target || files.iter().any(|file| below(&file.remote, remote).is_some()));
    }

    let remotes: Vec<String> = files.iter().map(|file| file.remote.clone()).collect();
    let stays = apart_from_partials(&remotes, |path| whole_of(path));
    let left_out: Vec<String> = files
        .iter()
        .zip(&stays)
        .filter(|(_, stays)| !**stays)
        .map(|(file, _)| file.source())
        .collect();
    let mut stays = stays.into_iter();
    files.retain(|_| stays.next().unwrap_or(true));

    let grounds = directories.iter().map(|(_, remote)| remote.as_str());
    let top = targets::find(sftp, &target).await?;
    let grounds = targets::grounds(sftp, top, grounds, || progress.check()).await?;
    for file in &mut files {
        file.spot = progress.point(&real_in(&grounds, &file.remote)).into();
    }
    progress.claim(files.iter().map(|file| &file.spot))?;
    progress.left_out(&left_out);

    for file in &files {
        progress.expect(file.stamp.size);
    }
    progress.expect_files(files.len());

    // Verzeichnisse der Reihe nach, Eltern vor Kindern. In einem, das gerade erst entstanden ist, kann noch nichts
    // liegen: Dort braucht weder ein Unterverzeichnis noch eine Datei die Frage, ob es sie schon gibt – bei
    // tausenden Dateien ist das ein Viertel aller Anfragen.
    let mut created = HashSet::new();
    for (_, remote) in &directories {
        progress.check()?;
        if grounds.get(remote.as_str()).is_none_or(|ground| !ground.there) && make_folder(sftp, remote).await? {
            created.insert(remote.as_str());
        }
    }

    let created = &created;
    let there = files.iter().map(|file| file.remote.as_str());
    learn_zone(progress, sftp, there.filter(|path| !created.contains(parent(path)))).await?;
    let (files, doubles) = apart(files, |file| &file.spot);
    let send = |file: Outgoing| async move {
        // In einem Verzeichnis, das gerade erst entstanden ist, liegt auch vom Versuch davor nichts mehr.
        let fresh = created.contains(parent(&file.remote));
        let earlier = progress.earlier(&file.source(), file.stamp).filter(|_| !fresh);
        let sent = upload_file(sftp, &file, fresh, earlier, progress).await;
        progress.pass_over(sent, file.stamp.size)
    };
    each(files, files_at_once(&[sftp]), send).await?;
    each(doubles, 1, send).await?;
    progress.passed_over()
}

/// Legt einen Ordner am Server an; liefert, ob er vorher fehlte. Zwei Transfers können denselben brauchen.
async fn make_folder(sftp: &SftpSession, path: &str) -> Result<bool, Stop> {
    match sftp.create_dir(path).await {
        Ok(()) => Ok(true),
        Err(_) if sftp.try_exists(path).await.unwrap_or(false) => Ok(false),
        Err(error) => Err(error.into()),
    }
}

/// Wo eine Datei in einem Ordner liegt, den [`targets::grounds`] kennt.
fn real_in(grounds: &HashMap<&str, targets::Ground>, path: &str) -> String {
    let folder = parent(path);
    let real = grounds.get(folder).map_or(folder, |ground| ground.real.as_str());
    join(real, base_name(path))
}

/// Ob am Server unter diesem Namen oder als Teil-Datei dazu etwas liegt. Lehnt er das Nachsehen ab, gilt es als ja; ein
/// Abriss sagt nichts.
async fn something_there(sftp: &SftpSession, path: &str) -> Result<bool, Stop> {
    for path in [path, &format!("{path}{PARTIAL_SUFFIX}")] {
        match sftp.metadata(path).await.map_err(Stop::from) {
            Err(Stop::Failed(failure)) if failure.code == "not_found" => {}
            Err(stop) if stop.lost() => return Err(stop),
            _ => return Ok(true),
        }
    }

    Ok(false)
}

/// Wie [`something_there`], auf diesem Rechner. Fehlt der ganze Ordner, ist das keine Antwort ([`length_of`]).
async fn something_here(path: &Path) -> Result<bool, Stop> {
    for path in [path, &partial_path(path)] {
        match tokio::fs::symlink_metadata(path).await {
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
            Err(error) => return Err(error.into()),
            Ok(_) => return Ok(true),
        }
    }

    length_of(path).await?;
    Ok(false)
}

/// Trennt ab, was am Ziel an derselben Stelle liegen kann wie eine Datei davor (zwei Ordner dort sind einer, oder die
/// Schreibung zählt nicht): Das kommt danach, eines nach dem anderen – zugleich schrieben beide in eine Teil-Datei.
fn apart<T>(files: Vec<T>, spot: impl Fn(&T) -> &Spot) -> (Vec<T>, Vec<T>) {
    let mut seen = HashSet::new();
    files.into_iter().partition(|file| seen.insert(spot(file).at.loose))
}

/// Trennt aus einer Liste von Zielpfaden, was unter dem Namen steht, unter dem eine andere dieser Dateien unterwegs ist
/// (`X.nexus-part` neben `X`): Beide zugleich zu übertragen hieße, in dieselbe Datei zu schreiben. Liefert, welche bleiben.
fn apart_from_partials<P: std::hash::Hash + Eq + Clone>(paths: &[P], whole: impl Fn(&P) -> Option<P>) -> Vec<bool> {
    let all: HashSet<&P> = paths.iter().collect();
    // Ob eine Datei bleibt, hängt an der, deren Teil-Datei sie wäre – und so weiter; die kürzeste bleibt immer.
    let stays = |path: &P| {
        let mut chain = 0usize;
        let mut at = path.clone();
        while let Some(shorter) = whole(&at).filter(|shorter| all.contains(shorter)) {
            chain += 1;
            at = shorter;
        }

        chain.is_multiple_of(2)
    };
    paths.iter().map(stays).collect()
}

/// Zu welcher Datei ein Pfad am Server die Teil-Datei wäre.
fn whole_of(path: &str) -> Option<String> {
    path.strip_suffix(PARTIAL_SUFFIX).map(str::to_owned)
}

/// Der Pfad von `path` unterhalb des Verzeichnisses `directory`; `None`, wenn er nicht darin liegt.
fn below<'a>(path: &'a str, directory: &str) -> Option<&'a str> {
    path.strip_prefix(directory)?.strip_prefix('/')
}

/// Das Verzeichnis, in dem ein SFTP-Pfad liegt.
pub(crate) fn parent(path: &str) -> &str {
    path.rsplit_once('/').map_or("", |(parent, _)| parent)
}

/// Eine Datei, die ein Upload schickt.
struct Outgoing {
    local: PathBuf,
    remote: String,
    /// Wie sie aussah, als der Transfer sie erfasst hat.
    stamp: Stamp,
    spot: Spot,
}

impl Outgoing {
    /// Unter diesem Namen steht sie in der [`Trail`].
    fn source(&self) -> String {
        self.local.to_string_lossy().into_owned()
    }
}

/// Ein Versuch, der am Server mitten in einer Datei weitermachen wollte.
struct Continued {
    from: u64,
    /// So lang war sie davor. Mehr als `from` nach einem Absturz: Die Spur hinkt hinterher.
    size: u64,
}

impl Continued {
    const NOWHERE: Self = Self { from: 0, size: 0 };
}

/// Sieht nach einem Fehler am Ziel nach, was von dem Versuch dort liegt. Eine Teil-Datei ohne ein Byte verschwindet. `true`:
/// Das Ziel wollte an der Stelle nicht weitermachen – ein Server, der `REST` vor `STOR` nicht erlaubt, ein SFTP-Server vor
/// einem Objektspeicher. Zu sehen ist das daran, dass die Datei noch endet, wo es weitergehen sollte. Liegt dort mehr, als die
/// Spur weiß, sagt ihre Länge nur etwas, wenn der Versuch kein Byte loswurde (`untouched`) oder der Server nur anhängen kann
/// (FTP). Eine volle Platte ist etwas anderes: Ist wieder Platz, geht es dort weiter.
async fn refused(sftp: &SftpSession, path: &str, continued: &Continued, untouched: bool) -> bool {
    let Ok(left) = sftp.metadata(path).await else {
        return false;
    };
    if left.size == Some(0) && path.ends_with(PARTIAL_SUFFIX) {
        let _ = sftp.remove_file(path).await;
        return false;
    }

    let untouched = untouched || crate::metered::of(sftp).is_some_and(|meter| meter.few());
    if continued.from == 0 || !(left.size == Some(continued.from) || (untouched && left.size == Some(continued.size))) {
        return false;
    }

    // Über SFTP lässt sich fragen (OpenSSH kann es); wo nicht, sieht beides gleich aus.
    let full =
        |space: &russh_sftp::extensions::Statvfs| space.blocks_avail.saturating_mul(space.fragment_size) < CHUNK as u64;
    !matches!(sftp.fs_info(path).await, Ok(Some(space)) if full(&space))
}

/// Lädt eine Datei hoch und hält fest, wie weit sie kam. `fresh`: Das Zielverzeichnis hat dieser Transfer selbst
/// angelegt – die Datei kann es dort noch nicht geben. `earlier`: wie weit sie bei einem Versuch davor kam.
async fn upload_file(
    sftp: &SftpSession,
    file: &Outgoing,
    fresh: bool,
    earlier: Option<Reached>,
    progress: &Progress<'_>,
) -> Result<(), Stop> {
    let before = earlier.clone();
    let result = upload_one(sftp, file, fresh, earlier, progress).await;
    if result.is_err() {
        progress.restore(&file.source(), file.stamp, before);
    }

    progress.ended(&file.spot, &file.source(), result.is_ok());
    result
}

async fn upload_one(
    sftp: &SftpSession,
    file: &Outgoing,
    fresh: bool,
    earlier: Option<Reached>,
    progress: &Progress<'_>,
) -> Result<(), Stop> {
    // Die Regel des Benutzers für das, was es am Ziel schon gibt: Bleibt die Datei dort, zählt sie als erledigt.
    let times = crate::times::of(sftp);
    let mut _measuring = None;
    if !fresh
        && let Some(keep) = progress.keep_at(&file.spot)
        && let Ok(existing) = sftp.metadata(file.remote.as_str()).await
        && !is_special(&existing)
    {
        let modified = file.stamp.modified.map(|modified| modified.as_secs());
        let listed = existing.mtime.map(u64::from);
        let there = in_utc(progress, sftp, &file.remote, listed).await?;
        let there = keep.judged(there, listed);
        let leaves = |age| keep.leaves(file.stamp.size, modified, existing.size, there, age);
        let rule = || crate::times::upload(progress.preserve, &times, &file.remote, listed);
        let (left, first) = stays(&times, rule, leaves, progress).await?;
        _measuring = first;
        if left {
            progress.skip(file.stamp.size);
            progress.note(&file.source(), file.stamp, Reached::Whole);
            progress.file_done();
            return Ok(());
        }
    }

    let there = something_there(sftp, &file.remote);
    progress.begin(&file.spot, &file.source(), &file.remote, there).await?;
    let (mut sent, mut stuck) = (0, None);
    let result = send_file(sftp, file, fresh, earlier, &mut sent, &mut stuck, progress).await;
    match &result {
        Ok(()) => {
            if progress.preserve {
                let modified = file.stamp.modified.map(|modified| modified.as_secs());
                keep_remote_stamp(sftp, &file.remote, modified, local_mode(&file.local).await).await;
            }

            progress.note(&file.source(), file.stamp, Reached::Whole);
            progress.file_done();
        }
        Err(_) => match stuck {
            Some(from) => progress.note_refused(&file.source(), file.stamp, from),
            None if sent > 0 => progress.note(&file.source(), file.stamp, Reached::Sent(sent)),
            None => {}
        },
    }

    result
}

/// Die Zeit aus einer Liste, wie ein Transfer sie vergleicht und setzt: Wer Zeiten erhält, liest sie in UTC.
async fn in_utc(
    progress: &Progress<'_>,
    sftp: &SftpSession,
    path: &str,
    listed: Option<u64>,
) -> Result<Option<u64>, Stop> {
    if progress.preserve {
        Ok(crate::times::utc(sftp, path, listed).await?)
    } else {
        Ok(listed)
    }
}

/// Vor einem Ordner, dessen Dateien am Ziel verglichen werden: findet heraus, in welcher Zone dessen Listen stehen, aus allem,
/// was dort schon liegt. Eine Datei nach der anderen gefragt, kostete es im ungünstigen Fall je Datei einen Befehl.
async fn learn_zone(
    progress: &Progress<'_>,
    sftp: &SftpSession,
    paths: impl Iterator<Item = &str>,
) -> Result<(), Stop> {
    if !progress.preserve || progress.keep.is_none() || !crate::times::of(sftp).needs_zone() {
        return Ok(());
    }

    let paths: HashSet<&str> = paths.collect();
    let directories: HashSet<&str> = paths.iter().map(|path| parent(path)).collect();
    let mut there = Vec::new();
    for directory in directories {
        progress.check()?;
        // Was sich nicht auflisten lässt, sagt beim Vergleichen, warum.
        for entry in crate::sftp::read_dir(sftp, directory).await.into_iter().flatten() {
            if paths.contains(entry.path().as_str()) {
                there.push((entry.path(), entry.metadata().mtime.map(u64::from)));
            }
        }
    }

    let there = there.iter_mut().map(|(path, listed)| (path.as_str(), listed));
    crate::times::all_in_utc(sftp, there.collect(), || progress.check()).await
}

/// Ob eine Datei am Ziel bleibt, wie sie ist. Ginge sie nur noch einmal, weil genau verglichen wird, und ist in dieser
/// Verbindung noch nicht gemessen, ob Zeiten ankommen, geht eine allein voraus (sie hält das Zeichen, bis sie fertig
/// ist) und die anderen warten: Verspricht der Server es nur, geht sonst je Verbindung ein ganzer Schwung noch einmal.
async fn stays<'a>(
    times: &'a crate::times::Times,
    rule: impl Fn() -> Age,
    leaves: impl Fn(Age) -> bool,
    progress: &Progress<'_>,
) -> Result<(bool, Option<tokio::sync::MutexGuard<'a, ()>>), Stop> {
    let age = rule();
    if leaves(age) {
        return Ok((true, None));
    }

    if age != Age::Same || !leaves(Age::NotOlder(0)) {
        return Ok((false, None));
    }

    // Die eine kann groß sein: Wer wartet, hört auf einen Abbruch.
    let mut halt = progress.halt.clone();
    let first = tokio::select! {
        first = times.first() => first,
        _ = halt.wait_for(Option::is_some) => return Err(progress.check().err().unwrap_or(Stop::Cancelled)),
    };
    Ok(match first {
        Some(first) => (false, Some(first)),
        None => (leaves(rule()), None),
    })
}

/// `sent` nennt, wie viel geschickt ist, `stuck` die Stelle, an der das Ziel nicht weitermachen wollte ([`refused`]).
async fn send_file(
    sftp: &SftpSession,
    file: &Outgoing,
    fresh: bool,
    earlier: Option<Reached>,
    sent: &mut u64,
    stuck: &mut Option<u64>,
    progress: &Progress<'_>,
) -> Result<(), Stop> {
    let (local, remote) = (file.local.as_path(), file.remote.as_str());
    let resume = match earlier {
        Some(Reached::Sent(bytes)) => Some(bytes),
        _ => None,
    };
    // Unterwegs festhalten, wie viel geschickt ist: Stürzt die App ab, weiß der nächste Versuch sonst nichts davon.
    let noted = |sent| progress.note(&file.source(), file.stamp, Reached::Sent(sent));

    // Eine vorhandene Datei wird an Ort und Stelle überschrieben: Nur so behält sie Besitzer, Rechte und harte
    // Links. Bricht das ab, bleibt sie unvollständig zurück – ein neuer Versuch setzt dort fort.
    if !fresh {
        match sftp.metadata(remote).await {
            // In eine Pipe oder ein Gerät wird nicht geschrieben – siehe `is_special`.
            Ok(existing) if is_special(&existing) => return Err(not_a_file(remote).into()),
            // Der Versuch davor hat sie vollständig geschickt, und sie ist dort noch so groß wie hier.
            Ok(existing) if earlier == Some(Reached::Whole) && existing.size == Some(file.stamp.size) => {
                progress.skip(file.stamp.size);
                return Ok(());
            }
            Ok(existing) => {
                let from = resume_point(sftp, local, remote, existing.size, resume).await?;
                let result = copy_up(sftp, file, remote, from, sent, progress, &noted).await;
                let size = existing.size.unwrap_or(from);
                if matches!(&result, Err(stop) if stop.of_the_target(progress))
                    && refused(sftp, remote, &Continued { from, size }, *sent <= from).await
                {
                    *stuck = Some(from);
                }

                return result;
            }
            Err(error) => {
                let failure = Failure::from(error);
                if failure.code != "not_found" {
                    return Err(failure.into());
                }
            }
        }
    }

    // Eine neue Datei entsteht erst unter einem Nachbarnamen: Ein abgebrochener Upload hinterlässt dann nichts.
    // Was ein gescheiterter Versuch dort liegen ließ, setzt der nächste fort.
    let partial = format!("{remote}{PARTIAL_SUFFIX}");
    let mut size = 0;
    let from = match resume {
        Some(_) => match sftp.metadata(partial.as_str()).await.map_err(Stop::from) {
            Ok(left) if !is_special(&left) => {
                size = left.size.unwrap_or(0);
                resume_point(sftp, local, &partial, left.size, resume).await?
            }
            Err(stop) if stop.lost() => return Err(stop),
            _ => 0,
        },
        None => 0,
    };
    let copied = copy_up(sftp, file, &partial, from, sent, progress, &noted).await;
    let arrived = copied.is_ok();
    let result = match copied {
        Ok(()) => settle(sftp, &partial, remote).await,
        Err(stop) => Err(stop),
    };
    // Weggeräumt wird die Teil-Datei, wenn der Benutzer abgebrochen hat. Scheitert der Transfer, gleich woran – ein Abriss,
    // angehalten, der Server lehnt ab –, bleibt sie liegen: In ihr geht es beim nächsten Versuch weiter.
    match &result {
        Err(stop) if stop.final_for(progress) => {
            let _ = sftp.remove_file(partial).await;
        }
        // Scheitert erst das Umbenennen, ist sie ganz dort: Daran ändert ein neuer Anfang nichts.
        Err(stop)
            if !arrived
                && stop.of_the_target(progress)
                && refused(sftp, &partial, &Continued { from, size }, *sent <= from).await =>
        {
            *stuck = Some(from);
        }
        _ => {}
    }

    result
}

/// Eine Datei, die unverändert stehen blieb ([`same_content`]), bekommt die Zeit von jetzt – wie eine überschriebene. Sonst
/// läse „nur neuere“ oder „gleich groß“ sie bei jedem Abgleich wieder ganz. Lehnt der Server es ab, bleibt es dabei.
async fn touch(sftp: &SftpSession, path: &str) {
    let now = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH);
    let Some(now) = now.ok().and_then(|now| u32::try_from(now.as_secs()).ok()) else {
        return;
    };
    let wanted = FileAttributes {
        atime: Some(now),
        mtime: Some(now),
        ..FileAttributes::empty()
    };
    let _ = sftp.set_metadata(path, wanted).await;
}

/// Gibt einer übertragenen Datei am Server die Zeit der Quelle (Zugriff und Änderung) und, wenn bekannt, ihre Rechte
/// ([`Job::preserve`]). Was der Server nicht annimmt – FTP ohne `MFMT`, eine Datei, die dem Konto nicht gehört –,
/// bleibt, wie es ist: Die Datei ist angekommen, daran scheitert der Transfer nicht. Ob die Zeit ankam, merkt sich die
/// Sitzung ([`crate::times`]).
async fn keep_remote_stamp(sftp: &SftpSession, path: &str, modified: Option<u64>, mode: Option<u32>) {
    // SFTP führt Zeiten als 32 Bit; was nicht hineinpasst, geht nicht mit.
    let time = modified.and_then(|modified| u32::try_from(modified).ok());
    if time.is_none() && mode.is_none() {
        return;
    }

    // Getrennt: Verweigert der Server das eine (IIS kennt kein `SITE CHMOD`), soll das andere trotzdem ankommen.
    if let Some(time) = time {
        let wanted = FileAttributes {
            atime: Some(time),
            mtime: Some(time),
            ..FileAttributes::empty()
        };
        let set = sftp.set_metadata(path, wanted).await;
        if let Some(arrived) = time_arrived(sftp, path, set, u64::from(time)).await {
            crate::times::of(sftp).measured_there(arrived);
        }
    }

    if let Some(mode) = mode {
        let rights = FileAttributes {
            permissions: Some(mode & 0o7777),
            ..FileAttributes::empty()
        };
        let _ = sftp.set_metadata(path, rights).await;
    }
}

/// Ob eine eben gesetzte Zeit an der Datei steht. `None`: Das lässt sich nicht sagen – die Verbindung ist weg, oder die
/// Datei ist es.
async fn time_arrived(
    sftp: &SftpSession,
    path: &str,
    set: Result<(), russh_sftp::client::error::Error>,
    wanted: u64,
) -> Option<bool> {
    use russh_sftp::client::error::Error;
    use russh_sftp::protocol::StatusCode;
    let times = crate::times::of(sftp);
    match set {
        Ok(()) => {}
        Err(Error::Status(answer)) => {
            let refused = matches!(
                answer.status_code,
                StatusCode::PermissionDenied | StatusCode::OpUnsupported | StatusCode::Failure
            );
            // Über die Zeit sagt eine Ablehnung nur etwas, wenn es die Datei gibt. Gilt schon, dass keine ankommt, ändert
            // sie nichts mehr, und der Blick danach entfällt. Nach einer, die ankam, zählt sie: Nicht jede Datei am
            // Server muss diesem Konto gehören.
            let there = refused && times.kept_there() && sftp.metadata(path).await.is_ok();
            return there.then_some(false);
        }
        Err(_) => return None,
    }

    // Nennt die Liste keine Sekunden, zeigt der Blick zurück nichts, was die Antwort nicht schon sagt. Über FTP kostet
    // er eine ganze Liste: Hat sie einmal gezeigt, ob `MFMT` wirkt, genügt danach dessen Antwort je Datei.
    let few = crate::metered::of(sftp).is_some_and(|meter| meter.few());
    if times.rough() || (few && times.known_there()) {
        return Some(true);
    }

    let there = sftp.metadata(path).await.ok()?.mtime?;
    Some(u64::from(there).abs_diff(wanted) <= crate::times::SLACK)
}

/// Die Rechte einer lokalen Datei, wie ein Unix-Server sie versteht. Unter Windows gibt es keine – dort geht nur
/// die Zeit mit.
async fn local_mode(local: &Path) -> Option<u32> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        tokio::fs::metadata(local)
            .await
            .ok()
            .map(|metadata| metadata.permissions().mode() & 0o7777)
    }
    #[cfg(not(unix))]
    {
        let _ = local;
        None
    }
}

/// Gibt einer heruntergeladenen Datei die Änderungszeit, die der Server nennt ([`Job::preserve`]). Rechte nicht:
/// Die eines Unix-Servers bedeuten hier nichts. Scheitert es, bleibt die Zeit des Downloads. Liefert, ob sie ankam;
/// `None`, wenn es nichts zu setzen gab oder die Datei sich nicht öffnen oder danach nicht mehr ansehen ließ (gerade
/// verschoben, vom Virenscanner gehalten) – das sagt nichts über das Laufwerk.
async fn keep_local_time(local: &Path, modified: Option<u64>) -> Option<bool> {
    let wanted = std::time::UNIX_EPOCH + Duration::from_secs(modified?);
    let local = local.to_owned();
    tokio::task::spawn_blocking(move || {
        let file = std::fs::File::options().write(true).open(&local).ok()?;
        arrived_here(&file, &local, wanted)
    })
    .await
    .ok()
    .flatten()
}

/// Setzt die Zeit einer offenen Datei und sieht nach, ob sie unter ihrem Namen steht.
fn arrived_here(file: &std::fs::File, local: &Path, wanted: std::time::SystemTime) -> Option<bool> {
    if file.set_modified(wanted).is_err() {
        return Some(false);
    }

    let there = std::fs::metadata(local).ok()?.modified().ok()?;
    let apart = there
        .duration_since(wanted)
        .unwrap_or_else(|earlier| earlier.duration());
    Some(apart <= Duration::from_secs(crate::times::SLACK))
}

/// Ab welchem Byte ein abgebrochener Upload weitergehen kann – 0, wenn er von vorn beginnen muss.
///
/// `sent` ist, was der abgebrochene Versuch geschickt hat, `size` die Größe dessen, was auf dem Server liegt.
/// Weiter geht es am kleineren von beiden: Mehr als geschickt wurde, stammt nicht von hier, und mehr als drüben
/// liegt, ist nicht angekommen. Davor muss der Server haben, was in der lokalen Datei steht – verglichen wird das
/// Stück vor der Stelle ([`RESUME_CHECK`]), nicht die ganze Datei: Die noch einmal zu holen, kostete, was das
/// Fortsetzen spart. Passt etwas nicht oder lässt es sich nicht prüfen, beginnt der Upload von vorn.
async fn resume_point(
    sftp: &SftpSession,
    local: &Path,
    remote: &str,
    size: Option<u64>,
    sent: Option<u64>,
) -> Result<u64, Stop> {
    let (Some(size), Some(sent)) = (size, sent) else {
        return Ok(0);
    };
    let source = tokio::fs::metadata(local).await?;
    // Mehr als die lokale Datei kann der abgebrochene Versuch nicht hinterlassen haben – das hat jemand anders
    // geschrieben. Fortsetzen ließe dessen Ende stehen.
    if size > source.len() {
        return Ok(0);
    }

    let from = size.min(sent);
    let start = from.saturating_sub(RESUME_CHECK);
    match same_bytes(sftp, local, remote, start, (from - start) as usize).await {
        Ok(true) => Ok(from),
        // Ein Abriss beim Vergleichen heißt nicht „verschieden“: Von vorn zu beginnen kürzte, was am Server liegt.
        // Und lässt sich die lokale Datei nicht lesen, gibt es nichts zu schicken.
        Err(stop) if stop.lost() || stop.local() => Err(stop),
        _ => Ok(0),
    }
}

/// Ob Server und lokale Datei an derselben Stelle dasselbe enthalten.
async fn same_bytes(sftp: &SftpSession, local: &Path, remote: &str, start: u64, length: usize) -> Result<bool, Stop> {
    if length == 0 {
        return Ok(false);
    }

    let (mut here, mut there) = (vec![0; length], vec![0; length]);
    let mut source = tokio::fs::File::open(local).await?;
    source.seek(std::io::SeekFrom::Start(start)).await?;
    source.read_exact(&mut here).await?;

    let mut target = sftp.open(remote).await?;
    target.seek(std::io::SeekFrom::Start(start)).await.map_err(remote_io)?;
    target.read_exact(&mut there).await.map_err(remote_io)?;
    Ok(here == there)
}

/// Schreibt die lokale Datei auf den Server – ab `from`; was davor liegt, ist schon dort ([`resume_point`]).
/// `sent` nennt auch nach einem Fehler, bis wohin geschickt wurde, `noted` erfährt es unterwegs höchstens alle
/// [`SAVE_INTERVAL`]. Mehr als die Wahrheit ist das nie: Die Zahl hinkt hinterher, und was sie nennt, ist geschickt
/// – ob es ankam, prüft ein neuer Versuch ohnehin am Server. Ist die lokale Datei nicht mehr die, die der Transfer erfasst
/// hat, beginnt er von vorn.
async fn copy_up(
    sftp: &SftpSession,
    file: &Outgoing,
    remote: &str,
    from: u64,
    sent: &mut u64,
    progress: &Progress<'_>,
    noted: &(dyn Fn(u64) + Sync),
) -> Result<(), Stop> {
    let mut source = tokio::fs::File::open(&file.local).await?;
    let from = match from {
        0 => 0,
        from if Stamp::local(&source.metadata().await?).same(file.stamp) => from,
        _ => 0,
    };
    *sent = from;
    // Liegt dort schon genau das, ist es vielleicht diese Datei selbst (ein NAS als Laufwerk): nicht kürzen.
    if from == 0 && remote == file.remote {
        let now = async { Ok::<_, Stop>(Some(tokio::fs::metadata(&file.local).await?.len())) };
        if same_content(
            &mut source,
            now,
            (sftp, remote),
            file.stamp.size,
            None,
            Stop::from,
            progress,
        )
        .await?
        {
            *sent = source.metadata().await?.len();
            if !progress.preserve {
                touch(sftp, remote).await;
            }

            return Ok(());
        }
    }

    // Eine Teil-Datei anzulegen kürzte, was unter ihrem Namen liegt. Die Quelle kann es nur sein, wenn sie so heißt.
    let name = file.local.file_name().map(|name| name.to_string_lossy());
    let named_like = name.is_some_and(|name| same_name(&name, base_name(remote)));
    if from == 0 && remote != file.remote && named_like {
        check_not_itself(sftp, remote).await?;
    }

    let opened = match from {
        0 => sftp.create(remote).await,
        // Öffnen, ohne zu kürzen: Was der abgebrochene Versuch geschrieben hat, bleibt stehen.
        _ => sftp.open_with_flags(remote, OpenFlags::WRITE).await,
    };
    let opened = opened.map_err(Stop::from);
    if remote == file.remote && opened.as_ref().err().is_none_or(Stop::lost) {
        progress.overwriting(&file.spot);
    }

    let mut target = opened?;
    if from > 0 {
        source.seek(std::io::SeekFrom::Start(from)).await?;
        target.seek(std::io::SeekFrom::Start(from)).await.map_err(remote_io)?;
        progress.resume(from);
    }

    let mut buffer = vec![0; CHUNK];
    let mut noted_at = Instant::now();
    loop {
        let read = source.read(&mut buffer).await?;
        if read == 0 {
            break;
        }

        target.write_all(&buffer[..read]).await.map_err(remote_io)?;
        *sent += read as u64;
        if noted_at.elapsed() >= SAVE_INTERVAL {
            noted(*sent);
            noted_at = Instant::now();
        }

        progress.advance(read)?;
        progress.throttle(read).await;
    }

    target.shutdown().await.map_err(remote_io)?;
    Ok(())
}

/// Etwas, das ein Download anlegt.
struct Planned {
    remote: String,
    local: PathBuf,
    /// Bei Verzeichnissen 0.
    size: u64,
    modified: Option<u64>,
    /// Die Zeit, wie die Liste sie nennt – `modified` kann in UTC umgerechnet oder unbekannt sein.
    listed: Option<u64>,
    spot: Spot,
}

/// Was ein Download anlegt, in der Reihenfolge, in der er es tut.
struct Plan {
    /// Jedes Verzeichnis vor denen, die in ihm liegen.
    directories: Vec<Planned>,
    files: Vec<Planned>,
    /// Was die Ausschlüsse ausgelassen haben – jeweils der oberste Eintrag, mit „ist ein Verzeichnis“.
    skipped: Vec<(Planned, bool)>,
}

/// Erfasst, was ein Download von `remote` unter `target` anlegt. Der Download selbst und die Auskunft vorab
/// ([`tree`]) gehen beide hier durch – so nennt die Auskunft genau die Namen, unter denen die Dateien dann ankommen.
/// `seen` bekommt die Größe jedes Eintrags (bei Verzeichnissen 0) und kann abbrechen.
async fn plan(
    sftp: &SftpSession,
    remote: &str,
    target: PathBuf,
    exclude: &Excludes,
    mut seen: impl FnMut(u64) -> Result<(), Stop>,
) -> Result<Plan, Stop> {
    let attributes = sftp.metadata(remote).await?;
    if is_special(&attributes) {
        return Err(not_a_file(remote).into());
    }

    let top = Planned {
        remote: remote.to_owned(),
        local: target,
        size: 0,
        modified: attributes.mtime.map(u64::from),
        listed: attributes.mtime.map(u64::from),
        spot: Spot::default(),
    };
    if !attributes.file_type().is_dir() {
        let size = crate::sftp::shown_size(attributes.size);
        seen(size)?;
        return Ok(Plan {
            directories: Vec::new(),
            files: vec![Planned { size, ..top }],
            skipped: Vec::new(),
        });
    }

    seen(0)?;
    let mut directories = vec![top];
    let mut files = Vec::new();
    let mut skipped = Vec::new();
    let mut listed = 0;
    while listed < directories.len() {
        // Die nächsten Verzeichnisse zugleich auflisten. Ausgewertet werden sie danach der Reihe nach: So steht
        // alles dort, wo es auch stünde, wenn ein Verzeichnis nach dem anderen an die Reihe käme.
        let round: Vec<_> = directories[listed..]
            .iter()
            .take(DIRECTORIES_PER_ROUND)
            .map(|directory| (directory.remote.clone(), directory.local.clone()))
            .collect();
        listed += round.len();
        let listings = map(round, DIRECTORIES_AT_ONCE, |(directory, local)| async move {
            // In fester Reihenfolge: Welcher von zwei Namen, die hier zusammenfallen, den Zusatz bekommt, hängt
            // dann nicht davon ab, wie der Server sie gerade aufzählt.
            let mut entries: Vec<_> = crate::sftp::read_dir(sftp, directory.as_str()).await?.collect();
            entries.sort_by_key(|entry| entry.file_name());
            Ok::<_, Stop>((local, entries))
        })
        .await?;

        for (local, entries) in listings {
            let mut taken = Taken::default();
            for entry in entries {
                // Links werden übersprungen statt verfolgt, Pipes und Geräte nie geöffnet (`is_special`).
                let kind = entry.file_type();
                let metadata = entry.metadata();
                let wanted = kind.is_dir() || (!kind.is_symlink() && !is_special(&metadata));
                if !wanted {
                    continue;
                }

                // Der Name kommt vom Server und wird Teil eines lokalen Pfads – siehe `local_name`.
                let file_name = entry.file_name();
                // Ausschlüsse: Was ausgelassen wird, zählt nicht – belegt aber weiter seinen Namen auf diesem Rechner.
                // Sonst hieße eine andere Datei mit Ausschluss anders als ohne (`a:b.txt` und `a_b.txt` fallen hier
                // zusammen) und überschriebe, was ein früherer Download unter dem Namen abgelegt hat (Hinweis von
                // Codex).
                let entry_path = entry.path();
                if below(&entry_path, remote.trim_end_matches('/')).is_some_and(|relative| exclude.skips(relative)) {
                    let claimed = local_name(&file_name).map(|name| taken.claim(name));
                    skipped.push((
                        Planned {
                            remote: entry_path,
                            local: local.join(claimed.unwrap_or_default()),
                            size: 0,
                            modified: metadata.mtime.map(u64::from),
                            listed: metadata.mtime.map(u64::from),
                            spot: Spot::default(),
                        },
                        kind.is_dir(),
                    ));
                    continue;
                }

                let name = taken.claim(local_name(&file_name).ok_or_else(|| unsafe_name(&file_name))?);
                let planned = Planned {
                    remote: entry.path(),
                    local: local.join(name),
                    size: if kind.is_dir() {
                        0
                    } else {
                        crate::sftp::shown_size(metadata.size)
                    },
                    modified: metadata.mtime.map(u64::from),
                    listed: metadata.mtime.map(u64::from),
                    spot: Spot::default(),
                };
                seen(planned.size)?;
                if kind.is_dir() {
                    directories.push(planned);
                } else {
                    files.push(planned);
                }
            }
        }
    }

    Ok(Plan {
        directories,
        files,
        skipped,
    })
}

async fn download(
    sftp: &SftpSession,
    remote: &str,
    local_directory: &Path,
    name: Option<&str>,
    only: Option<&[String]>,
    progress: &Progress<'_>,
) -> Result<(), Stop> {
    // Ein genannter Name muss einer sein, den dieser Rechner so nimmt – das Ziel liegt immer im genannten Ordner.
    let target = match name {
        Some(name) if local_name(name).as_deref() == Some(name) => local_directory.join(name),
        Some(name) => return Err(unsafe_name(name).into()),
        None => download_target(local_directory, remote).ok_or_else(|| unsafe_name(remote))?,
    };
    // Auch ein Download hat eine Grenze: Ein Server, der in jedem Verzeichnis ein weiteres nennt, ließe den Plan
    // sonst endlos wachsen, bevor ein Byte geschrieben ist.
    let mut count = 0usize;
    let mut plan = plan(sftp, remote, target, &progress.exclude, |size| {
        progress.check()?;
        count += 1;
        if count > DOWNLOAD_LIMIT {
            return Err(Stop::Failed(Failure {
                code: "too_many",
                message: format!("more than {DOWNLOAD_LIMIT} entries"),
            }));
        }

        if only.is_none() {
            progress.expect(size);
        }

        Ok(())
    })
    .await?;

    // Ein Abgleich holt nur die genannten Dateien – und legt nur die Ordner an, in denen eine von ihnen liegt.
    if let Some(only) = only {
        let wanted: HashSet<&str> = only.iter().map(String::as_str).collect();
        plan.files
            .retain(|file| below(&file.remote, remote).is_some_and(|relative| wanted.contains(relative)));
        let files = &plan.files;
        plan.directories.retain(|directory| {
            directory.remote == remote
                || files
                    .iter()
                    .any(|file| below(&file.remote, &directory.remote).is_some())
        });
        for file in &plan.files {
            progress.expect(file.size);
        }
    }
    // Nach dem Namen auf diesem Rechner: Dort kämen sie sich in die Quere.
    let places: Vec<PathBuf> = plan.files.iter().map(|file| place(&file.local)).collect();
    let stays = apart_from_partials(&places, |path| {
        let name = path.file_name()?.to_str()?.strip_suffix(PARTIAL_SUFFIX)?;
        Some(path.with_file_name(name))
    });
    let mut left_out = Vec::new();
    for (file, _) in plan.files.iter().zip(&stays).filter(|(_, stays)| !**stays) {
        progress.unexpect(file.size);
        left_out.push(file.remote.clone());
    }
    let mut stays = stays.into_iter();
    plan.files.retain(|_| stays.next().unwrap_or(true));

    let mut folders: HashMap<PathBuf, PathBuf> = HashMap::new();
    for file in &mut plan.files {
        let folder = file.local.parent().unwrap_or(Path::new(""));
        let real = match folders.get(folder) {
            Some(real) => real,
            None => {
                let real = targets::local(folder).await;
                folders.entry(folder.to_owned()).or_insert(real)
            }
        };
        file.spot = progress.point(&targets::in_local(real, &file.local)).into();
    }
    progress.claim(plan.files.iter().map(|file| &file.spot))?;
    progress.left_out(&left_out);

    progress.expect_files(plan.files.len());
    if progress.preserve {
        let files = plan
            .files
            .iter_mut()
            .map(|file| (file.remote.as_str(), &mut file.modified));
        crate::times::all_in_utc(sftp, files.collect(), || progress.check()).await?;
    }

    for directory in &plan.directories {
        progress.check()?;
        tokio::fs::create_dir_all(&directory.local).await?;
    }

    let (files, doubles) = apart(plan.files, |file| &file.spot);
    let fetch = |file: Planned| async move {
        let fetched = download_file(sftp, &file, progress).await;
        progress.pass_over(fetched, file.size)
    };
    each(files, files_at_once(&[sftp]), fetch).await?;
    each(doubles, 1, fetch).await?;
    progress.passed_over()
}

/// Eine Datei, die von einem Server zum anderen geht.
struct Passing {
    source: String,
    target: String,
    size: u64,
    /// Wann die Quelle zuletzt geändert wurde, in Sekunden – für die Regel des Benutzers ([`Progress::keep`]).
    modified: Option<u64>,
    /// Dieselbe Zeit, wie die Liste sie nennt ([`Planned::listed`]).
    listed: Option<u64>,
    /// Ihre Rechte, wie der Quell-Server sie nennt – das Ziel bekommt sie auf Wunsch ([`Job::preserve`]).
    mode: Option<u32>,
    spot: Spot,
}

fn onto_itself(path: &str) -> Stop {
    Stop::Itself(path.to_owned())
}

fn short_read(got: u64, expected: u64) -> Stop {
    Stop::Failed(Failure {
        code: "short_read",
        message: format!("the file ended early ({got} of {expected} bytes)"),
    })
}

/// Vergleicht Dateinamen ohne Rücksicht auf Groß- und Kleinschreibung – auf Zielen wie Windows oder einem NAS
/// meinen `Y.bin.nexus-part` und `y.bin.nexus-part` dieselbe Datei.
fn same_name(one: &str, other: &str) -> bool {
    one.to_lowercase() == other.to_lowercase()
}

/// Ob am Ziel unter dem Namen der Teil-Datei schon etwas liegt – oder sich das nicht ausschließen lässt: Alles
/// außer „gibt es nicht“ (`Ok(false)`) und einem Abriss gilt als „auf sich selbst“ ([`Stop::Itself`]), damit ein
/// Abbruch dazwischen die Quelle nicht löscht.
async fn check_not_itself(sftp: &SftpSession, path: &str) -> Result<(), Stop> {
    match sftp.try_exists(path).await.map_err(Stop::from) {
        Ok(false) => Ok(()),
        Err(stop) if stop.lost() => Err(stop),
        _ => Err(onto_itself(path)),
    }
}

/// Von Server zu Server: Datei oder Verzeichnis `remote` des einen in das Verzeichnis `directory` des anderen –
/// gelesen und geschrieben in einem Zug, ohne die Platte dieses Rechners. Die beiden Server müssen einander nicht
/// erreichen; die Bytes laufen über den Kern. Namen bleiben, wie der Quell-Server sie nennt (hier wird nichts
/// zu einem lokalen Pfad) – außer dem obersten, wenn `name` einen anderen nennt („umbenennen“ statt
/// überschreiben). Links werden übersprungen, Pipes und Geräte nie geöffnet – wie beim Download.
///
/// Ein neuer Versuch baut auf dem auf, was der davor ans Ziel brachte: Eine Datei, die er vollständig schickte, bleibt,
/// und in einer Teil-Datei geht es weiter ([`relay_point`]) – beides nur, wenn die Quelle noch dieselbe ist ([`Trail`],
/// benannt nach dem Pfad beim Quell-Server) und am Ziel das steht, was die Quelle dort hat. Das Zweite allein genügt
/// nicht: Verglichen wird nur ein Stück, und davor kann sich die Quelle geändert haben.
async fn relay(
    source: &SftpSession,
    remote: &str,
    name: Option<&str>,
    target: &SftpSession,
    directory: &str,
    progress: &Progress<'_>,
) -> Result<(), Stop> {
    // Wie beim Upload: Ein genannter Name muss ein einzelner Name sein – das Ziel liegt im genannten Verzeichnis.
    let name = match name {
        Some(name) if crate::sftp::leaves_directory(name) => return Err(unsafe_name(name).into()),
        Some(name) => name,
        None => remote
            .trim_end_matches('/')
            .rsplit('/')
            .next()
            .filter(|name| !name.is_empty() && *name != "." && *name != "..")
            .ok_or_else(|| unsafe_name(remote))?,
    };
    let top = join(directory, name);

    let attributes = source.metadata(remote).await?;
    if is_special(&attributes) {
        return Err(not_a_file(remote).into());
    }

    // Auf sich selbst: Das Ziel zum Schreiben zu öffnen, leerte die Quelle, ehe ein Byte gelesen ist. Mit demselben Konto
    // fällt es schon am Pfad auf; sonst erst am Inhalt ([`same_content`]).
    let found = targets::find(target, &top).await?;
    let own = match progress.from == progress.side.server {
        true => Some(targets::resolve(source, remote).await?),
        false => None,
    };
    if let Some(own) = &own
        && found.leads_to(own, attributes.file_type().is_dir())
    {
        return Err(onto_itself(&top));
    }

    // Die Quellen, wo sie wirklich liegen, wenn das Ziel derselbe Server ist.
    let mut owns = HashSet::new();
    if !attributes.file_type().is_dir() {
        let size = crate::sftp::shown_size(attributes.size);
        let spot = progress.spot(&found);
        progress.claim(std::iter::once(&spot))?;
        progress.expect(size);
        progress.expect_files(1);
        owns.extend(own);
        let file = Passing {
            spot,
            source: remote.to_owned(),
            target: top,
            size,
            modified: in_utc(progress, source, remote, attributes.mtime.map(u64::from)).await?,
            listed: attributes.mtime.map(u64::from),
            mode: attributes.permissions,
        };
        return relay_file(source, target, &file, &owns, progress).await;
    }

    // Erst den ganzen Baum erfassen: Dann steht die Gesamtgröße fest, bevor das erste Byte fließt.
    let mut directories = vec![(remote.trim_end_matches('/').to_owned(), top)];
    let mut files = Vec::new();
    let mut index = 0;
    while index < directories.len() {
        let (from, to) = directories[index].clone();
        index += 1;
        progress.check()?;
        let mut entries: Vec<_> = crate::sftp::read_dir(source, from.as_str()).await?.collect();
        entries.sort_by_key(|entry| entry.file_name());
        for entry in entries {
            let (kind, metadata, name) = (entry.file_type(), entry.metadata(), entry.file_name());
            if kind.is_symlink() || name.contains('/') || name == "." || name == ".." {
                continue;
            }

            if below(&entry.path(), remote.trim_end_matches('/'))
                .is_some_and(|relative| progress.exclude.skips(relative))
            {
                continue;
            }

            if kind.is_dir() {
                directories.push((entry.path(), join(&to, &name)));
            } else if !is_special(&metadata) {
                let size = crate::sftp::shown_size(metadata.size);
                progress.expect(size);
                let below = entry.path();
                let below = below.strip_prefix(remote.trim_end_matches('/')).unwrap_or_default();
                owns.extend(own.as_ref().map(|own| format!("{own}{below}")));
                files.push(Passing {
                    spot: Spot::default(),
                    source: entry.path(),
                    target: join(&to, &name),
                    size,
                    modified: metadata.mtime.map(u64::from),
                    listed: metadata.mtime.map(u64::from),
                    mode: metadata.permissions,
                });
            }
        }
    }
    let targets: Vec<String> = files.iter().map(|file| file.target.clone()).collect();
    let stays = apart_from_partials(&targets, |path| whole_of(path));
    let mut left_out = Vec::new();
    for (file, _) in files.iter().zip(&stays).filter(|(_, stays)| !**stays) {
        progress.unexpect(file.size);
        left_out.push(file.source.clone());
    }
    let mut stays = stays.into_iter();
    files.retain(|_| stays.next().unwrap_or(true));

    let grounds = directories.iter().map(|(_, to)| to.as_str());
    let grounds = targets::grounds(target, found, grounds, || progress.check()).await?;
    // Auch ein Ordner darin kann am Ziel ein Link zurück sein.
    for file in &mut files {
        let real = real_in(&grounds, &file.target);
        if owns.contains(&real) || owns.contains(&format!("{real}{PARTIAL_SUFFIX}")) {
            return Err(onto_itself(&file.target));
        }

        file.spot = progress.point(&real).into();
    }
    progress.claim(files.iter().map(|file| &file.spot))?;
    progress.left_out(&left_out);

    progress.expect_files(files.len());
    if progress.preserve {
        let files = files.iter_mut().map(|file| (file.source.as_str(), &mut file.modified));
        crate::times::all_in_utc(source, files.collect(), || progress.check()).await?;
    }

    for (_, to) in &directories {
        progress.check()?;
        if grounds.get(to.as_str()).is_none_or(|ground| !ground.there) {
            make_folder(target, to).await?;
        }
    }

    learn_zone(progress, target, files.iter().map(|file| file.target.as_str())).await?;
    let (files, doubles) = apart(files, |file| &file.spot);
    let owns = &owns;
    let pass = |file: Passing| async move {
        let passed = relay_file(source, target, &file, owns, progress).await;
        progress.pass_over(passed, file.size)
    };
    each(files, files_at_once(&[source, target]), pass).await?;
    each(doubles, 1, pass).await?;
    progress.passed_over()
}

/// Eine Datei von Server zu Server. Eine neue entsteht erst unter einem Nachbarnamen und bekommt ihren Namen, wenn
/// sie vollständig ist; eine vorhandene wird an Ort und Stelle überschrieben – wie beim Upload.
async fn relay_file(
    source: &SftpSession,
    target: &SftpSession,
    file: &Passing,
    owns: &HashSet<String>,
    progress: &Progress<'_>,
) -> Result<(), Stop> {
    let mut before = None;
    let result = relay_one(source, target, file, owns, &mut before, progress).await;
    if result.is_err()
        && let Some((stamp, before)) = before
    {
        progress.restore(&file.source, stamp, Some(before));
    }

    progress.ended(&file.spot, &file.source, result.is_ok());
    result
}

/// `before`: was der Versuch davor geschafft hat, solange dieser nichts daran geändert hat. `owns`: die Quellen, wo sie
/// wirklich liegen, wenn das Ziel derselbe Server ist.
async fn relay_one(
    source: &SftpSession,
    target: &SftpSession,
    file: &Passing,
    owns: &HashSet<String>,
    before: &mut Option<(Stamp, Reached)>,
    progress: &Progress<'_>,
) -> Result<(), Stop> {
    let existing = target.metadata(file.target.as_str()).await;
    // Derselbe Server: Was es dort schon gibt, kann ein Link auf eine der Quellen sein.
    if !owns.is_empty()
        && existing.is_ok()
        && targets::link(target, &file.target)
            .await?
            .is_some_and(|link| owns.contains(&link))
    {
        return Err(onto_itself(&file.target));
    }

    let (from, to) = (crate::times::of(source), crate::times::of(target));
    let mut _measuring = None;
    // Die Regel des Benutzers für das, was es am Ziel schon gibt: Bleibt die Datei dort, zählt sie als erledigt.
    if let Some(keep) = progress.keep_at(&file.spot)
        && let Ok(existing) = &existing
        && !is_special(existing)
    {
        let listed = existing.mtime.map(u64::from);
        let there = in_utc(progress, target, &file.target, listed).await?;
        let (there, modified) = (keep.judged(there, listed), keep.judged(file.modified, file.listed));
        let leaves = |age| keep.leaves(file.size, modified, existing.size, there, age);
        let rule = || crate::times::relay(progress.preserve, (&from, file.modified), &to, &file.target, listed);
        let (left, first) = stays(&to, rule, leaves, progress).await?;
        _measuring = first;
        if left {
            progress.skip(file.size);
            let stamp = Stamp::listed(&from, file.size, file.modified);
            progress.note(&file.source, stamp, Reached::Whole);
            progress.file_done();
            return Ok(());
        }
    }

    let there = something_there(target, &file.target);
    progress.begin(&file.spot, &file.source, &file.target, there).await?;

    // Was der Versuch davor von dieser Datei geschafft hat – wenn sie noch dieselbe ist.
    let (stamp, open) = Stamp::remote(source, &file.source, file.size, file.modified, progress).await?;
    let earlier = progress.earlier(&file.source, stamp);
    *before = earlier.clone().map(|reached| (stamp, reached));
    let exists = match existing {
        Ok(existing) if is_special(&existing) => return Err(not_a_file(&file.target).into()),
        // Ein neuer Versuch: Was er vollständig geschickt hat und am Ziel noch so liegt – gleich groß und am Ende
        // gleich –, bleibt. Was dort nur zufällig so aussieht (die Fassung von davor), nicht.
        Ok(existing)
            if earlier == Some(Reached::Whole)
                && existing.size == Some(file.size)
                && same_on_both(source, &file.source, target, &file.target, file.size).await? =>
        {
            progress.skip(file.size);
            progress.note(&file.source, stamp, Reached::Whole);
            progress.file_done();
            return Ok(());
        }
        Ok(_) => true,
        Err(error) => {
            let failure = Failure::from(error);
            if failure.code != "not_found" {
                return Err(failure.into());
            }

            false
        }
    };
    let written = if exists {
        file.target.clone()
    } else {
        format!("{}{PARTIAL_SUFFIX}", file.target)
    };

    // In der Teil-Datei eines abgebrochenen Versuchs geht es weiter – wenn sie zu dieser Quelle gehört.
    let mut start = match earlier {
        Some(Reached::Sent(sent)) if !exists => relay_point(source, target, file, &written, sent).await?,
        _ => Continued::NOWHERE,
    };

    // Solange am Ziel kein Byte geschrieben ist, gilt, was der Versuch davor schaffte.
    let (mut sent, mut begun) = (0, false);
    let mut at_target = false;
    let copied = async {
        let mut from = match open {
            Some(open) => open,
            None => source.open(file.source.as_str()).await?,
        };
        if start.from > 0 && !stamp.still(source, &file.source, &from).await? {
            start = Continued::NOWHERE;
        }

        if start.from == 0 && exists {
            // Wie groß sie jetzt ist, nicht, wie die Liste es sagte – nach dem Namen gefragt: Über FTP kostete die offene Datei
            // einen Befehl mehr. Lehnt der Server das ab, ist nicht zu vergleichen.
            let path = file.source.as_str();
            let now = async {
                match source.metadata(path).await.map_err(Stop::from) {
                    Ok(now) => Ok(Some(crate::sftp::shown_size(now.size))),
                    Err(stop) if stop.lost() => Err(stop),
                    Err(_) => Ok(None),
                }
            };
            if same_content(
                &mut from,
                now,
                (target, &written),
                file.size,
                Some(source),
                remote_io,
                progress,
            )
            .await?
            {
                if !progress.preserve {
                    touch(target, &written).await;
                }

                return Ok(());
            }
        }

        // Eine Teil-Datei anzulegen kürzte, was unter ihrem Namen liegt. Die Quelle kann es nur sein, wenn sie so heißt.
        let named_like = same_name(base_name(&file.source), base_name(&written));
        if start.from == 0 && !exists && named_like {
            check_not_itself(target, written.as_str()).await?;
        }

        let start = start.from;
        let mut to = if start == 0 {
            let to = target.create(written.as_str()).await.map_err(Stop::from);
            at_target = to.is_err();
            if exists && to.as_ref().err().is_none_or(Stop::lost) {
                progress.overwriting(&file.spot);
            }
            to?
        } else {
            // Öffnen, ohne zu kürzen: Was der abgebrochene Versuch geschrieben hat, bleibt stehen.
            let to = target.open_with_flags(written.as_str(), OpenFlags::WRITE).await;
            at_target = to.is_err();
            let mut to = to?;
            from.seek(std::io::SeekFrom::Start(start)).await.map_err(remote_io)?;
            to.seek(std::io::SeekFrom::Start(start)).await.map_err(remote_io)?;
            progress.resume(start);
            sent = start;
            to
        };
        let mut buffer = vec![0; CHUNK];
        let mut left = file.size.saturating_sub(start);
        let mut noted_at = Instant::now();
        loop {
            let read = from.read(&mut buffer).await.map_err(remote_io)?;
            if read == 0 {
                break;
            }

            let put = to.write_all(&buffer[..read]).await;
            at_target = put.is_err();
            put.map_err(remote_io)?;
            sent += read as u64;
            begun = true;
            if !exists && noted_at.elapsed() >= SAVE_INTERVAL {
                progress.note(&file.source, stamp, Reached::Sent(sent));
                noted_at = Instant::now();
            }

            // Wächst die Quelle unterwegs, zählt für den Fortschritt nur, was angekündigt war.
            let counted = (read as u64).min(left);
            left -= counted;
            progress.advance(counted as usize)?;
            progress.throttle(counted as usize).await;
        }

        let closed = to.shutdown().await;
        at_target = closed.is_err();
        closed.map_err(remote_io)?;
        if sent < file.size {
            return Err(short_read(sent, file.size));
        }
        Ok::<(), Stop>(())
    }
    .await;

    let result = match (copied, exists) {
        (Ok(()), false) => settle(target, &written, &file.target).await,
        (result, _) => result,
    };
    match &result {
        Ok(()) => {
            if progress.preserve {
                let modified = crate::times::named(file.modified);
                keep_remote_stamp(target, &file.target, modified, file.mode).await;
            }

            progress.note(&file.source, stamp, Reached::Whole);
            progress.file_done();
        }
        // Wie beim Upload: Nur wenn der Benutzer abbricht, verschwindet die Teil-Datei.
        Err(stop) if !exists && stop.final_for(progress) => {
            let _ = target.remove_file(written).await;
            *before = None;
            progress.forget(&file.source);
        }
        Err(stop)
            if !exists
                && stop.of_the_target(progress)
                && refused(
                    target,
                    &written,
                    if at_target { &start } else { &Continued::NOWHERE },
                    !begun,
                )
                .await =>
        {
            progress.note_refused(&file.source, stamp, start.from);
        }
        Err(_) if !exists && begun => progress.note(&file.source, stamp, Reached::Sent(sent)),
        // Ehe ein Byte geschrieben ist, gilt, was der Versuch davor schaffte.
        Err(_) => {}
    }

    result
}

/// Legt eine fertige Teil-Datei unter ihren Namen. Den gab es beim Blick davor nicht – entsteht er unterwegs (über
/// FTP genügt dafür, dass die Liste des Servers ein paar Sekunden alt war), überschreiben manche Server beim
/// Umbenennen nicht (IIS, der Testserver). Dann scheitert der Transfer mit genau diesem Grund statt mit „Failure“;
/// still überschrieben wird nicht – was mit Vorhandenem geschieht, hat der Benutzer für eine Datei entschieden, die
/// es da noch nicht gab. Ein neuer Versuch sieht sie und fragt wie gewohnt.
async fn settle(sftp: &SftpSession, partial: &str, target: &str) -> Result<(), Stop> {
    match sftp.rename(partial, target).await {
        Ok(()) => Ok(()),
        Err(error) => match sftp.metadata(target).await {
            Ok(_) => Err(Failure {
                code: "exists",
                message: format!("{target} appeared on the server during the transfer"),
            }
            .into()),
            Err(_) => Err(Stop::from(error)),
        },
    }
}

/// Ab welchem Byte ein abgebrochener Transfer zwischen zwei Servern weitergehen kann – 0, wenn er von vorn beginnen
/// muss. Die Teil-Datei am Ziel darf nicht länger sein als die Quelle, und das Stück vor der Stelle (ein MiB,
/// [`RESUME_CHECK`]) muss dem entsprechen, was die Quelle dort hat. Mehr, als der Versuch davor geschickt hat, gilt nie.
async fn relay_point(
    source: &SftpSession,
    target: &SftpSession,
    file: &Passing,
    partial: &str,
    sent: u64,
) -> Result<Continued, Stop> {
    let left = match target.metadata(partial).await.map_err(Stop::from) {
        Ok(left) if !is_special(&left) => left,
        Err(stop) if stop.lost() => return Err(stop),
        _ => return Ok(Continued::NOWHERE),
    };
    let size = left.size.unwrap_or(0);
    let from = size.min(sent);
    let fits = from > 0 && size <= file.size && same_on_both(source, &file.source, target, partial, from).await?;
    Ok(Continued {
        from: if fits { from } else { 0 },
        size,
    })
}

/// Ob am Ziel schon genau das liegt, was die Quelle enthält: gleich groß (mehr als nichts), in den Proben und anschließend
/// Block für Block gleich. Dann kann es die Quelle selbst sein – unter einem anderen Konto, einem anderen Namen des Servers, einem
/// harten Link, einer Freigabe dieses Rechners –, und sie zum Schreiben zu öffnen, leerte sie, ehe ein Byte gelesen ist.
/// Danach steht `source` wieder am Anfang. `read_error` sagt, wo die Quelle liegt; `now` fragt, wie groß sie jetzt ist – nur,
/// wenn es das Ziel schon gibt.
async fn same_content<R: tokio::io::AsyncRead + tokio::io::AsyncSeek + Unpin>(
    source: &mut R,
    now: impl Future<Output = Result<Option<u64>, Stop>>,
    (target, path): (&SftpSession, &str),
    announced: u64,
    source_session: Option<&SftpSession>,
    read_error: fn(std::io::Error) -> Stop,
    progress: &Progress<'_>,
) -> Result<bool, Stop> {
    // FTP braucht je Sprung eine neue Datenverbindung und muss ohne funktionierendes REST vom Anfang lesen.
    let sample = std::iter::once(target)
        .chain(source_session)
        .all(|sftp| crate::metered::of(sftp).is_none_or(|meter| !meter.few()));
    // Was verglichen ist, zählt wie übertragen; war es verschieden, zählt es wieder nicht.
    let mut counted = 0;
    let same = compare(
        source,
        now,
        (target, path, sample),
        announced,
        read_error,
        progress,
        &mut counted,
    )
    .await;
    if !matches!(same, Ok(true)) {
        progress.bytes.fetch_sub(counted, Ordering::Relaxed);
    }

    same
}

async fn compare<R: tokio::io::AsyncRead + tokio::io::AsyncSeek + Unpin>(
    source: &mut R,
    now: impl Future<Output = Result<Option<u64>, Stop>>,
    (target, path, sample): (&SftpSession, &str, bool),
    announced: u64,
    read_error: fn(std::io::Error) -> Stop,
    progress: &Progress<'_>,
    counted: &mut u64,
) -> Result<bool, Stop> {
    // Was sich nicht ansehen oder öffnen lässt, wird auch nicht verglichen; nur ein Abriss ist ein Fehler.
    let usable = |result: Result<(), Stop>| match result {
        Err(stop) if stop.lost() => Err(stop),
        other => Ok(other.is_ok()),
    };
    let there = target.metadata(path).await.map_err(Stop::from);
    let size = match there {
        Ok(there) if !is_special(&there) => crate::sftp::shown_size(there.size),
        Ok(_) => 0,
        Err(stop) => return usable(Err(stop)).map(|_| false),
    };
    if size == 0 || now.await? != Some(size) {
        return Ok(false);
    }

    let mut other = match target.open(path).await.map_err(Stop::from) {
        Ok(other) => other,
        Err(stop) => return usable(Err(stop)).map(|_| false),
    };
    let (mut here, mut there) = (vec![0; CHUNK], vec![0; CHUNK]);
    // Bei kleinen Dateien kosten die zusätzlichen Leseanfragen mehr als der Vergleich in einem Zug.
    if sample && size >= 16 * CHUNK as u64 {
        const SAMPLE: usize = 16 * 1024;
        for offset in [0, size - SAMPLE as u64, size / 2, size / 4, size - size / 4] {
            progress.check()?;
            source
                .seek(std::io::SeekFrom::Start(offset))
                .await
                .map_err(read_error)?;
            other.seek(std::io::SeekFrom::Start(offset)).await.map_err(remote_io)?;
            let same = compare_block(
                source,
                &mut other,
                &mut here[..SAMPLE],
                &mut there[..SAMPLE],
                read_error,
            )
            .await?;
            progress.throttle(SAMPLE).await;
            if !same {
                source.seek(std::io::SeekFrom::Start(0)).await.map_err(read_error)?;
                return Ok(false);
            }
        }
        other.seek(std::io::SeekFrom::Start(0)).await.map_err(remote_io)?;
    }

    let (mut left, mut room, mut same) = (size, announced, true);
    source.seek(std::io::SeekFrom::Start(0)).await.map_err(read_error)?;
    while same && left > 0 {
        progress.check()?;
        let length = left.min(CHUNK as u64) as usize;
        same = compare_block(
            source,
            &mut other,
            &mut here[..length],
            &mut there[..length],
            read_error,
        )
        .await?;
        left -= length as u64;
        // Wächst die Datei vor dem Vergleich, zählt für den Fortschritt höchstens die angekündigte Größe.
        let added = (length as u64).min(room);
        room -= added;
        *counted += added;
        progress.bytes.fetch_add(added, Ordering::Relaxed);
        progress.report();
        progress.throttle(length).await;
    }

    source.seek(std::io::SeekFrom::Start(0)).await.map_err(read_error)?;
    Ok(same)
}

async fn compare_block(
    source: &mut (impl tokio::io::AsyncRead + Unpin),
    other: &mut russh_sftp::client::fs::File,
    here: &mut [u8],
    there: &mut [u8],
    read_error: fn(std::io::Error) -> Stop,
) -> Result<bool, Stop> {
    let present = match source.read_exact(here).await {
        Err(error) if error.kind() == std::io::ErrorKind::UnexpectedEof => false,
        read => {
            read.map_err(read_error)?;
            true
        }
    };
    // Lehnt der Server das Lesen ab (FTP ohne `RETR`), ist nicht zu vergleichen; nur ein Abriss ist ein Fehler.
    match other.read_exact(there).await.map_err(remote_io) {
        Err(stop) if stop.lost() => Err(stop),
        Err(_) => Ok(false),
        Ok(_) => Ok(present && here == there),
    }
}

/// Ob zwei Dateien auf zwei Servern vor der Stelle `end` dasselbe enthalten – verglichen wird das letzte MiB davor.
/// Lässt sich das Ziel nicht prüfen, gilt es als verschieden – nur ein Abriss sagt nichts.
async fn same_on_both(
    source: &SftpSession,
    path: &str,
    target: &SftpSession,
    other: &str,
    end: u64,
) -> Result<bool, Stop> {
    let start = end.saturating_sub(RESUME_CHECK);
    let length = (end - start) as usize;
    if length == 0 {
        return Ok(true);
    }

    // Lässt sich die Quelle nicht lesen, gibt es auch nichts zu übertragen: Am Ziel bleibt, was dort liegt.
    let here = read_at(source, path, start, length).await?;
    match read_at(target, other, start, length).await {
        Err(stop) if stop.lost() => Err(stop),
        there => Ok(there.is_ok_and(|there| here == there)),
    }
}

/// Liest `length` Bytes einer Datei des Servers ab `start`.
async fn read_at(sftp: &SftpSession, path: &str, start: u64, length: usize) -> Result<Vec<u8>, Stop> {
    let mut file = sftp.open(path).await?;
    file.seek(std::io::SeekFrom::Start(start)).await.map_err(remote_io)?;
    let mut bytes = vec![0; length];
    file.read_exact(&mut bytes).await.map_err(remote_io)?;
    Ok(bytes)
}

/// Was ein Download von `remote` anlegen würde: erst die Verzeichnisse, dann die Dateien, mit den Namen, die sie auf
/// diesem Rechner bekämen – ohne etwas zu laden. Mehr als [`TREE_LIMIT`] Einträge ergeben `too_many`.
/// Was auf `exclude` passt, fehlt darin und wird nicht betreten. Mit `excluded` kommt stattdessen genau das zurück,
/// was ausgelassen würde (jeweils der oberste Eintrag) – damit die App vor einem Transfer zeigen kann, was fehlt.
pub(crate) async fn tree(
    sftp: &Arc<SftpSession>,
    remote: &str,
    exclude: &Excludes,
    excluded: bool,
    exact_times: bool,
) -> Result<Vec<TreeEntry>, Failure> {
    let utc = match exact_times {
        true => Some(crate::shellfs::in_utc(sftp).await?),
        false => None,
    };
    let sftp = utc.as_ref().unwrap_or(sftp);
    let (times, now) = (crate::times::of(sftp), crate::times::now());
    if exact_times {
        times.ask();
    }

    // Das Wurzelverzeichnis hat keinen Namen, unter dem es hier ankäme – herunterladen lässt es sich deshalb nicht.
    // Aufzählen aber schon (ein Abgleich mit `/` braucht das): Dann steht ein Platzhalter für den Ordner selbst.
    let target = match download_target(Path::new(""), remote) {
        Some(target) => target,
        None if !remote.is_empty() && remote.chars().all(|c| c == '/') => PathBuf::from("_"),
        None => return Err(unsafe_name(remote)),
    };
    let mut count = 0;
    let plan = plan(sftp, remote, target, exclude, |_| {
        count += 1;
        if count > TREE_LIMIT {
            return Err(Stop::Failed(Failure {
                code: "too_many",
                message: format!("more than {TREE_LIMIT} entries"),
            }));
        }

        Ok(())
    })
    .await;
    let mut plan = match plan {
        Ok(plan) => plan,
        Err(Stop::Failed(failure)) => return Err(failure),
        Err(Stop::Cancelled | Stop::Taken | Stop::Foreign(_) | Stop::Itself(_)) => {
            return Err(Failure {
                code: "failed",
                message: "cancelled".to_owned(),
            });
        }
    };

    // Wie grob die Liste eine Zeit nennt, steht in der, die sie nennt; verglichen und gesetzt wird die in UTC.
    let grains: HashMap<String, u64> = plan
        .files
        .iter()
        .filter(|_| exact_times)
        .map(|file| (file.remote.clone(), times.grain(file.modified, now)))
        .filter(|(_, grain)| *grain > 0)
        .collect();
    if exact_times {
        // Eine Frage ohne Antwort dauert mit dem zweiten Versuch länger als die kurze Frist (`FtpFiles::time_of`).
        let _patient = times.needs_zone().then(|| crate::metered::patient(sftp));
        let files = plan
            .files
            .iter_mut()
            .map(|file| (file.remote.as_str(), &mut file.modified));
        crate::times::all_in_utc(sftp, files.collect(), || Ok::<_, Failure>(())).await?;
        for directory in &mut plan.directories {
            directory.modified = crate::times::folder_in_utc(&times, directory.modified);
        }
    }

    let entry = |planned: Planned, directory: bool| TreeEntry {
        unkept: exact_times && !directory && !times.kept_at(&planned.remote),
        grain: grains.get(&planned.remote).copied().filter(|_| !directory),
        zone_unknown: exact_times && times.lost_zone(),
        remote: planned.remote,
        // Immer mit `/`, egal welches Trennzeichen dieser Rechner benutzt.
        local: planned
            .local
            .iter()
            .map(|part| part.to_string_lossy())
            .collect::<Vec<_>>()
            .join("/"),
        directory,
        size: planned.size,
        modified: planned.modified,
        unkept_here: exact_times
            && !directory
            && !(times.kept_here() && crate::times::named(planned.modified).is_some()),
    };
    if excluded {
        return Ok(plan
            .skipped
            .into_iter()
            .map(|(planned, directory)| entry(planned, directory))
            .collect());
    }

    Ok(plan
        .directories
        .into_iter()
        .map(|planned| entry(planned, true))
        .chain(plan.files.into_iter().map(|planned| entry(planned, false)))
        .collect())
}

async fn download_file(sftp: &SftpSession, file: &Planned, progress: &Progress<'_>) -> Result<(), Stop> {
    let result = download_one(sftp, file, progress).await;
    progress.ended(&file.spot, &file.remote, result.is_ok());
    result
}

async fn download_one(sftp: &SftpSession, file: &Planned, progress: &Progress<'_>) -> Result<(), Stop> {
    // Erst in eine Nachbardatei: Ein abgebrochener Download hinterlässt nie eine halbe Datei unter dem
    // richtigen Namen und zerstört auch keine vorhandene.
    let (remote, local) = (file.remote.as_str(), file.local.as_path());
    let partial = partial_path(local);

    // Die Regel des Benutzers für das, was es hier schon gibt: Bleibt die Datei, zählt sie als erledigt.
    let times = crate::times::of(sftp);
    if let Some(keep) = progress.keep
        && let Ok(here) = tokio::fs::metadata(local).await
        && here.is_file()
        && keep.leaves(
            file.size,
            keep.judged(file.modified, file.listed),
            Some(here.len()),
            here.modified()
                .ok()
                .and_then(|modified| modified.duration_since(std::time::UNIX_EPOCH).ok())
                .map(|modified| modified.as_secs()),
            crate::times::download(progress.preserve, &times, file.modified),
        )
    {
        progress.skip(file.size);
        progress.note(remote, Stamp::listed(&times, file.size, file.modified), Reached::Whole);
        progress.file_done();
        return Ok(());
    }

    let shown = local.to_string_lossy();
    progress
        .begin(&file.spot, remote, &shown, something_here(local))
        .await?;

    // Was ein Versuch davor von dieser Datei geholt hat, gilt weiter, solange sie auf dem Server dieselbe ist.
    let (stamp, open) = Stamp::remote(sftp, remote, file.size, file.modified, progress).await?;
    let mut from = 0;
    match progress.earlier(remote, stamp) {
        Some(Reached::Whole) => {
            let here = tokio::fs::metadata(local).await;
            if here.is_ok_and(|here| here.is_file() && here.len() == file.size) {
                progress.skip(file.size);
                progress.note(remote, stamp, Reached::Whole);
                progress.file_done();
                return Ok(());
            }
        }
        Some(Reached::Kept(left)) if left == partial => match length_of(&partial).await {
            Ok(left) => from = left.min(file.size),
            // Nicht nachzusehen (das Laufwerk ist weg) heißt nicht, dass sie fehlt.
            Err(error) => {
                progress.note(remote, stamp, Reached::Kept(partial));
                return Err(error.into());
            }
        },
        // Der Kern davor ist mitten im Schreiben geendet: Was hinter `safe` steht, hat vielleicht nie die Platte
        // erreicht. Ist die Teil-Datei kürzer, stimmt etwas nicht – dann von vorn.
        Some(Reached::Writing { partial: left, safe }) if left == partial => match length_of(&partial).await {
            Ok(left) if left >= safe => from = safe.min(file.size),
            Ok(_) => {}
            Err(error) => {
                progress.note(remote, stamp, Reached::Writing { partial, safe });
                return Err(error.into());
            }
        },
        // Liegt die Teil-Datei von damals woanders, als dieser Versuch schreibt, wird sie nicht mehr gebraucht.
        Some(reached) => {
            if let Some(left) = reached.partial() {
                remove_partial(left);
            }
        }
        None => {}
    }

    // Liegt sie schon da und gehört nicht hierher, ist es die eines anderen Downloads. Weg damit, bevor etwas geschieht:
    // Reißt die Verbindung, ehe das erste Byte kommt, hielte sonst der nächste Versuch deren Inhalt für seinen.
    if from == 0 {
        clear(&partial, progress).await;
    }

    // Von jetzt an kennt die Spur die Teil-Datei: Endet der Kern mittendrin, räumt der nächste sie weg oder macht
    // in ihr weiter.
    progress.note(
        remote,
        stamp,
        Reached::Writing {
            partial: partial.clone(),
            safe: from,
        },
    );
    let safe = |safe| {
        progress.note(
            remote,
            stamp,
            Reached::Writing {
                partial: partial.clone(),
                safe,
            },
        );
    };
    let mut begun = false;
    let copied = async {
        let mut source = match open {
            Some(open) => open,
            None => sftp.open(remote).await?,
        };
        let from = match from {
            0 => 0,
            from if stamp.still(sftp, remote, &source).await? => from,
            _ => {
                clear(&partial, progress).await;
                safe(0);
                0
            }
        };
        copy_down(&mut source, &partial, from, file.size, &mut begun, progress, &safe).await?;
        tokio::fs::rename(&partial, local).await.map_err(Stop::from)
    };
    let result = copied.await;
    match &result {
        Ok(()) => {
            if progress.preserve
                && let Some(arrived) = keep_local_time(local, crate::times::named(file.modified)).await
            {
                times.measured_here(arrived);
            }

            progress.note(remote, stamp, Reached::Whole);
            progress.file_done();
        }
        // Mehr, als angekündigt war: Was da liegt, ist nicht die Datei.
        Err(Stop::Failed(failure)) if failure.code == "too_large" => {
            let _ = tokio::fs::remove_file(&partial).await;
            progress.forget(remote);
        }
        // Woran es auch scheiterte, was angekommen ist, stimmt: Ein neuer Versuch macht in der Teil-Datei weiter. Sie bleibt,
        // solange der Kern sich an sie erinnert ([`Trail`]) – nimmt der Benutzer den Transfer aus der Liste, verschwindet
        // sie (`transfer.retain`).
        Err(_) => match length_of(&partial).await {
            Ok(0) => {
                let _ = tokio::fs::remove_file(&partial).await;
                progress.forget(remote);
            }
            _ if begun => progress.note(remote, stamp, Reached::Kept(partial)),
            // Sonst ist in der Teil-Datei nichts geschehen: Es gilt weiter, was schon in der Spur steht.
            _ => {}
        },
    }

    result
}

/// Wie lang eine Teil-Datei ist; fehlt sie, 0. Alles andere ist keine Auskunft über sie – auch nicht, dass es ihren ganzen
/// Ordner gerade nicht gibt: So sieht ein Laufwerk aus, das nicht da ist.
async fn length_of(partial: &Path) -> std::io::Result<u64> {
    match tokio::fs::metadata(partial).await {
        Ok(left) => Ok(left.len()),
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => match partial.parent() {
            Some(folder) => tokio::fs::metadata(folder).await.map(|_| 0),
            None => Err(error),
        },
        Err(error) => Err(error),
    }
}

/// Eine Teil-Datei, in der von vorn begonnen wird: Niemand kennt sie mehr, und was dort liegt, verschwindet. Das Erste gilt
/// auch, wenn sie gerade fehlt – sonst machte später jemand, der sie noch kennt, in fremden Bytes weiter.
async fn clear(partial: &Path, progress: &Progress<'_>) {
    disown(partial, progress).await;
    if tokio::fs::try_exists(partial).await.unwrap_or(true) {
        let _ = tokio::fs::remove_file(partial).await;
    }
}

/// Wie [`Trails::disown`], auch wo eine Spur den Ordner unter einem anderen Namen kennt (ein Link, ein Laufwerk). Nur wo die
/// Datei gleich heißt, wird dafür nachgesehen – ohne etwas zu sperren, ein totes Netzlaufwerk antwortet lange nicht.
async fn disown(partial: &Path, progress: &Progress<'_>) {
    let trails = &progress.shared.trails;
    trails.disown(partial, progress.transfer);
    let others = trails.namesakes(partial, progress.transfer);
    let Some(folder) = partial.parent().filter(|_| !others.is_empty()) else {
        return;
    };
    if let Ok(folder) = tokio::fs::canonicalize(folder).await {
        for other in others {
            let theirs = other.parent().unwrap_or(Path::new(""));
            let theirs = tokio::fs::canonicalize(theirs).await;
            if theirs.is_ok_and(|theirs| theirs == folder) {
                trails.disown(&other, progress.transfer);
            }
        }
    }
}

/// Ob der letzte Block vor `from` am Server und hier derselbe ist. Danach steht `source` bei `from`.
async fn same_block(
    source: &mut russh_sftp::client::fs::File,
    target: &mut tokio::fs::File,
    from: u64,
) -> Result<bool, Stop> {
    let start = from.saturating_sub(CHUNK as u64);
    let (mut here, mut there) = (vec![0; (from - start) as usize], vec![0; (from - start) as usize]);
    target.seek(std::io::SeekFrom::Start(start)).await?;
    target.read_exact(&mut here).await?;
    source.seek(std::io::SeekFrom::Start(start)).await.map_err(remote_io)?;
    match source.read_exact(&mut there).await {
        Ok(_) => Ok(here == there),
        Err(error) if error.kind() == std::io::ErrorKind::UnexpectedEof => Ok(false),
        Err(error) => Err(remote_io(error)),
    }
}

/// Schreibt die Datei vom Server in die Teil-Datei – ab `from`; was davor liegt, hat ein Versuch davor geholt.
/// Unterwegs schreibt sie die Teil-Datei immer wieder fest auf die Platte und nennt `safe`, bis wohin sie stimmt.
/// `begun` sagt, ob schon ein Block geschrieben ist. Bevor sie mitten in der Datei weitermacht, vergleicht sie den letzten
/// Block davor mit dem Server – gelesen im selben Zug, er geht nur noch einmal über die Leitung: Daran fällt auf, wenn unter
/// einem anderen Namen desselben Ordners inzwischen etwas anderes hineingeschrieben wurde.
async fn copy_down(
    source: &mut russh_sftp::client::fs::File,
    partial: &Path,
    from: u64,
    expected: u64,
    begun: &mut bool,
    progress: &Progress<'_>,
    safe: &(dyn Fn(u64) + Sync),
) -> Result<(), Stop> {
    let mut from = from;
    let mut target = if from == 0 {
        tokio::fs::File::create(partial).await?
    } else {
        let mut target = tokio::fs::OpenOptions::new()
            .read(true)
            .write(true)
            .open(partial)
            .await?;
        if same_block(source, &mut target, from).await? {
            // Was hinter `from` steht, gilt nicht (nach einem Absturz) – es wird ohnehin neu geschrieben.
            target.set_len(from).await?;
            progress.resume(from);
        } else {
            disown(partial, progress).await;
            target.set_len(0).await?;
            source.seek(std::io::SeekFrom::Start(0)).await.map_err(remote_io)?;
            safe(0);
            from = 0;
        }

        target.seek(std::io::SeekFrom::Start(from)).await?;
        target
    };
    let mut buffer = vec![0; CHUNK];
    let (mut written, mut unsynced, mut synced_at) = (from, 0, Instant::now());
    let copied: Result<(), Stop> = async {
        loop {
            let read = source.read(&mut buffer).await.map_err(remote_io)?;
            if read == 0 {
                if written < expected {
                    return Err(short_read(written, expected));
                }
                return Ok(());
            }

            target.write_all(&buffer[..read]).await?;
            *begun = true;
            written += read as u64;
            unsynced += read as u64;
            if unsynced >= SYNC_BYTES || synced_at.elapsed() >= SYNC_INTERVAL {
                target.flush().await?;
                target.sync_data().await?;
                safe(written);
                (unsynced, synced_at) = (0, Instant::now());
            }

            progress.advance(read)?;
            progress.throttle(read).await;
        }
    }
    .await;

    // Auch nach einem Fehler: Was gezählt ist, steht dann in der Teil-Datei, bevor jemand nach ihrer Größe fragt.
    let flushed = target.flush().await;
    copied.and(flushed.map_err(Stop::from))
}

/// Fehler beim Lesen oder Schreiben einer Datei **auf dem Server**. `russh-sftp` reicht sie als `io::Error` durch –
/// ohne diese Unterscheidung sähen sie aus wie ein Fehler der lokalen Platte („Lesen oder Schreiben auf diesem
/// Rechner ist gescheitert“), auch wenn nur die Verbindung abgerissen ist.
fn remote_io(error: std::io::Error) -> Stop {
    let message = error.to_string();
    let lower = message.to_lowercase();
    let code = if error.kind() == std::io::ErrorKind::TimedOut {
        "timeout"
    } else if ["dropped", "closed", "connection", "session"]
        .iter()
        .any(|mark| lower.contains(mark))
    {
        "connection"
    } else if lower.contains("permission denied") {
        "permission_denied"
    } else {
        "failed"
    };
    Stop::Failed(Failure { code, message })
}

fn partial_path(target: &Path) -> PathBuf {
    let mut name = target.file_name().unwrap_or_default().to_owned();
    name.push(PARTIAL_SUFFIX);
    target.with_file_name(name)
}

fn unsafe_name(name: &str) -> Failure {
    Failure {
        code: "unsafe_name",
        message: format!("refusing the file name {name:?}"),
    }
}

/// Macht aus einem Dateinamen, den der **Server** geliefert hat, einen Namen für diesen Rechner – bevor er Teil
/// eines lokalen Pfads wird.
///
/// Ein böswilliger Server könnte beim Download eines Verzeichnisses Namen wie `..\..\Startup\x.bat` melden und so
/// außerhalb des Zielordners schreiben. Heraus kommt deshalb immer ein einzelner, gewöhnlicher Namensteil. Ein
/// `/`, `.` oder `..` kann kein Name sein und wird abgelehnt (`None`). Was auf einem Server ein alltäglicher Name
/// ist, unter Windows aber nicht geht, wird ersetzt statt abgelehnt – sonst ließe sich schon ein Maildir oder
/// `backup-12:00.tar` nicht holen: `\`, `:` (Laufwerk, Datenstrom), `* ? " < > |` und Steuerzeichen werden zu `_`,
/// ebenso Punkte und Leerzeichen am Ende (Windows schnitte sie ab); ein Gerätename wie `CON` bekommt `_` davor.
pub(crate) fn local_name(name: &str) -> Option<String> {
    const DEVICES: [&str; 22] = [
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1",
        "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    if name.is_empty() || name == "." || name == ".." || name.contains('/') {
        return None;
    }

    let mut local: String = name
        .chars()
        .map(|c| {
            // Auch Zeichen, die die Schreibrichtung umkehren oder eine Zeile vortäuschen: Der Explorer zeigte
            // `rechnung<U+202E>fdp.exe` sonst als `rechnungexe.pdf`.
            if matches!(c, '\\' | ':' | '*' | '?' | '"' | '<' | '>' | '|')
                || c.is_control()
                || matches!(c, '\u{061C}' | '\u{200E}' | '\u{200F}' | '\u{202A}'..='\u{202E}' | '\u{2066}'..='\u{2069}' | '\u{2028}' | '\u{2029}')
            {
                '_'
            } else {
                c
            }
        })
        .collect();

    let kept = local.trim_end_matches(['.', ' ']).len();
    let cut = local.len() - kept;
    local.truncate(kept);
    local.extend(std::iter::repeat_n('_', cut));

    let stem = local.split('.').next().unwrap_or_default().trim_end();
    if DEVICES.iter().any(|device| device.eq_ignore_ascii_case(stem)) {
        local.insert(0, '_');
    }

    Some(local)
}

/// Wohin ein Download von `remote` in `local_directory` schreibt: die Datei oder der Ordner, der dort entsteht.
/// `None`, wenn sich aus dem Namen keiner für diesen Rechner machen lässt ([`local_name`]).
pub(crate) fn download_target(local_directory: &Path, remote: &str) -> Option<PathBuf> {
    local_name(base_name(remote)).map(|name| local_directory.join(name))
}

/// Die lokalen Namen eines Verzeichnisses, das gerade heruntergeladen wird. Jeder wird nur einmal vergeben – ohne
/// Rücksicht auf Groß- und Kleinschreibung, wie es das Dateisystem von Windows hält: Liegen auf dem Server
/// `Makefile` und `makefile` nebeneinander (oder `a:b` und `a_b`), überschriebe sonst eine Datei die andere.
#[derive(Default)]
struct Taken(HashSet<String>);

impl Taken {
    /// Liefert den Namen, wenn er noch frei ist, sonst mit einer Nummer vor der Endung: `makefile (2)`.
    fn claim(&mut self, name: String) -> String {
        if self.0.insert(name.to_lowercase()) {
            return name;
        }

        let (stem, extension) = match name.rfind('.') {
            Some(dot) if dot > 0 => name.split_at(dot),
            _ => (name.as_str(), ""),
        };
        let mut number = 2;
        loop {
            let candidate = format!("{stem} ({number}){extension}");
            if self.0.insert(candidate.to_lowercase()) {
                return candidate;
            }

            number += 1;
        }
    }
}

#[cfg(test)]
mod tests {
    use tokio::time::timeout;

    use super::*;

    const SHORT: Duration = Duration::from_millis(50);
    const LONG: Duration = Duration::from_secs(5);

    #[tokio::test]
    async fn a_local_time_counts_as_arrived_only_when_the_file_has_it() {
        let path = std::env::temp_dir().join(format!("nexus-local-time-{}", std::process::id()));
        std::fs::write(&path, "x").unwrap();
        assert_eq!(keep_local_time(&path, Some(1_700_000_000)).await, Some(true));
        let there = std::fs::metadata(&path).unwrap().modified().unwrap();
        assert_eq!(there, std::time::UNIX_EPOCH + Duration::from_secs(1_700_000_000));
        // Nichts zu setzen, oder die Datei ist nicht da: Über das Laufwerk sagt das nichts.
        assert_eq!(keep_local_time(&path, None).await, None);
        // Auch nicht, wenn sie zwischen Setzen und Nachsehen verschwindet.
        let open = std::fs::File::options().write(true).open(&path).unwrap();
        let moved = path.with_extension("moved");
        assert_eq!(arrived_here(&open, &moved, std::time::UNIX_EPOCH), None);
        // Eine, die unter dem Namen mit einer anderen Zeit steht, hat sie dagegen nicht bekommen.
        std::fs::write(&moved, "y").unwrap();
        assert_eq!(arrived_here(&open, &moved, std::time::UNIX_EPOCH), Some(false));
        drop(open);
        std::fs::remove_file(&moved).unwrap();
        std::fs::remove_file(&path).unwrap();
        assert_eq!(keep_local_time(&path, Some(1_700_000_000)).await, None);
    }

    #[test]
    fn the_limit_books_every_block_on_one_clock_and_a_pause_earns_no_burst() {
        let limiter = Limiter::default();
        let now = Instant::now();

        // Ohne Grenze wartet niemand.
        assert_eq!(limiter.delay(1_000_000, now), Duration::ZERO);

        // 1000 Bytes je Sekunde: Der erste Block von 500 kostet eine halbe Sekunde, ein zweiter – auch von einem
        // anderen Transfer – steht dahinter an.
        limiter.set(1000);
        assert_eq!(limiter.delay(500, now), Duration::from_millis(500));
        assert_eq!(limiter.delay(250, now), Duration::from_millis(750));

        // Nach einer langen Pause beginnt die Rechnung neu, statt Guthaben auszuzahlen.
        let later = now + Duration::from_secs(60);
        assert_eq!(limiter.delay(1000, later), Duration::from_secs(1));

        // Die Grenze lässt sich jederzeit ändern oder aufheben.
        limiter.set(0);
        assert_eq!(limiter.delay(1_000_000, later), Duration::ZERO);
    }

    #[tokio::test]
    async fn slots_go_in_the_order_of_enqueueing_not_of_asking() {
        let slots = Slots::default();
        let tickets: Vec<u64> = (0..4).map(|_| slots.enqueue()).collect();

        // Der zuletzt Eingereihte fragt zuerst – und muss trotzdem warten, obwohl beide Plätze frei sind.
        let last = slots.acquire(tickets[3]);
        tokio::pin!(last);
        assert!(timeout(SHORT, &mut last).await.is_err());

        let first = slots.acquire(tickets[0]).await;
        let second = slots.acquire(tickets[1]).await;

        // Beide Plätze sind belegt: Der dritte wartet, bis einer frei wird.
        let third = slots.acquire(tickets[2]);
        tokio::pin!(third);
        assert!(timeout(SHORT, &mut third).await.is_err());
        drop(first);
        let third = timeout(LONG, &mut third).await.expect("der dritte rückt nach");

        assert!(timeout(SHORT, &mut last).await.is_err());
        drop(second);
        let fourth = timeout(LONG, &mut last).await.expect("der vierte rückt nach");
        drop((third, fourth));
    }

    #[tokio::test]
    async fn a_transfer_that_leaves_the_queue_does_not_block_those_behind_it() {
        let slots = Slots::default();
        let tickets: Vec<u64> = (0..4).map(|_| slots.enqueue()).collect();
        let first = slots.acquire(tickets[0]).await;
        let _second = slots.acquire(tickets[1]).await;

        let fourth = slots.acquire(tickets[3]);
        tokio::pin!(fourth);
        drop(first);
        assert!(
            timeout(SHORT, &mut fourth).await.is_err(),
            "der dritte steht noch davor"
        );

        // Der dritte wird abgebrochen, bevor er an der Reihe war.
        slots.leave(tickets[2]);
        let _fourth = timeout(LONG, &mut fourth).await.expect("der vierte rückt nach");
    }

    #[tokio::test]
    async fn a_waiting_transfer_can_be_moved_ahead_of_another_or_to_the_end() {
        let slots = Slots::default();
        let tickets: Vec<u64> = (0..5).map(|_| slots.enqueue()).collect();
        let first = slots.acquire(tickets[0]).await;
        let second = slots.acquire(tickets[1]).await;

        // Es warten 2, 3, 4. Der letzte kommt nach vorn, der erste ans Ende: 4, 3, 2.
        assert!(slots.move_before(tickets[4], Some(tickets[2])));
        assert!(slots.move_before(tickets[2], None));

        // Wer läuft, wartet nicht mehr – weder als der, der umzieht, noch als der, vor dem einer stehen soll.
        assert!(!slots.move_before(tickets[0], Some(tickets[3])));
        assert!(!slots.move_before(tickets[3], Some(tickets[0])));
        assert!(!slots.move_before(tickets[3], Some(tickets[3])));

        let third = slots.acquire(tickets[2]);
        tokio::pin!(third);
        drop(first);
        let _moved = timeout(LONG, slots.acquire(tickets[4]))
            .await
            .expect("der vorgezogene läuft zuerst");
        assert!(timeout(SHORT, &mut third).await.is_err(), "der zurückgestellte wartet");
        drop(second);
        let _next = timeout(LONG, slots.acquire(tickets[3]))
            .await
            .expect("dann der mittlere");
        assert!(timeout(SHORT, &mut third).await.is_err());
    }

    /// Wer an der Reihe ist, kommt gleich dran – sonst nie.
    async fn soon<T>(turn: impl Future<Output = T>) -> T {
        timeout(LONG, turn).await.expect("kommt nicht an die Reihe")
    }

    fn places<const N: usize>(numbers: [u64; N]) -> HashSet<u64> {
        HashSet::from(numbers)
    }

    /// Wer wartet, weil ihm etwas fehlt, hält nichts auf – und kommt doch vor denen an die Reihe, die nach ihm dasselbe wollen.
    #[tokio::test]
    async fn who_waits_for_a_place_lets_others_pass_but_not_to_that_place() {
        let slots = Slots::default();
        let tickets: Vec<u64> = (0..5).map(|_| slots.enqueue()).collect();
        let first = soon(slots.acquire(tickets[0])).await;
        assert!(slots.claim(tickets[0], places([1])));

        // Ein Ordner, in dem die Datei des ersten liegt, und noch eine.
        let folder = soon(slots.acquire(tickets[1])).await;
        assert!(!slots.claim(tickets[1], places([1, 2])));
        drop(folder);

        // Die zweite Datei des Ordners ist frei, aber der Ordner kam vorher.
        let late = soon(slots.acquire(tickets[2])).await;
        assert!(!slots.claim(tickets[2], places([2])));
        drop(late);

        // Etwas anderes kommt vorbei, so oft es will.
        for ticket in &tickets[3..] {
            let other = timeout(LONG, slots.acquire(*ticket)).await.expect("hält nichts auf");
            assert!(slots.claim(*ticket, places([3])));
            drop(other);
        }

        let (folder, late) = (slots.acquire(tickets[1]), slots.acquire(tickets[2]));
        tokio::pin!(folder, late);
        assert!(timeout(SHORT, &mut folder).await.is_err());
        assert!(timeout(SHORT, &mut late).await.is_err());
        drop(first);
        let folder = timeout(LONG, &mut folder).await.expect("der Ordner");
        assert!(
            timeout(SHORT, &mut late).await.is_err(),
            "die Datei kam nach dem Ordner"
        );
        // Was er will, gehört ihm jetzt – auch wenn er neu nachsieht.
        assert!(slots.claim(tickets[1], places([2])));
        drop(folder);
        let _late = timeout(LONG, &mut late).await.expect("dann die Datei");
        assert!(slots.claim(tickets[2], places([2])));
    }

    /// Will einer, der schon wartete, beim zweiten Blick mehr als vorher, gilt dafür dasselbe wie beim ersten.
    #[tokio::test]
    async fn who_wants_more_at_the_second_look_waits_again() {
        let slots = Slots::default();
        let tickets: Vec<u64> = (0..3).map(|_| slots.enqueue()).collect();
        let first = soon(slots.acquire(tickets[0])).await;
        assert!(slots.claim(tickets[0], places([1])));
        let second = soon(slots.acquire(tickets[1])).await;
        assert!(!slots.claim(tickets[1], places([1])));
        drop(second);
        let third = soon(slots.acquire(tickets[2])).await;
        assert!(slots.claim(tickets[2], places([2])));
        drop(first);
        let second = soon(slots.acquire(tickets[1])).await;
        assert!(!slots.claim(tickets[1], places([1, 2])));
        drop(second);
        drop(third);
        let _second = timeout(LONG, slots.acquire(tickets[1])).await.expect("jetzt");
        assert!(slots.claim(tickets[1], places([1, 2])));
    }

    /// Wer wartet, lässt sich nach hinten stellen und abbrechen; beides gibt frei, was nur seinetwegen wartete.
    #[tokio::test]
    async fn who_waits_for_a_place_can_be_moved_and_can_leave() {
        for leaves in [false, true] {
            let slots = Slots::default();
            let tickets: Vec<u64> = (0..3).map(|_| slots.enqueue()).collect();
            let _first = soon(slots.acquire(tickets[0])).await;
            assert!(slots.claim(tickets[0], places([1])));
            for (ticket, wanted) in [(tickets[1], places([1, 2])), (tickets[2], places([2]))] {
                let slot = soon(slots.acquire(ticket)).await;
                assert!(!slots.claim(ticket, wanted));
                drop(slot);
            }
            let last = slots.acquire(tickets[2]);
            tokio::pin!(last);
            assert!(timeout(SHORT, &mut last).await.is_err());
            if leaves {
                slots.leave(tickets[1]);
            } else {
                assert!(slots.move_before(tickets[1], None));
            }
            let _last = timeout(LONG, &mut last).await.expect("niemand steht davor");
            assert!(slots.claim(tickets[2], places([2])));
        }
    }

    /// Was einer hinterließ, gilt denen, die davor eingereiht wurden – und ist danach vergessen.
    #[tokio::test]
    async fn what_was_left_counts_for_those_who_were_already_in_line() {
        let slots = Slots::default();
        let tickets: Vec<u64> = (0..2).map(|_| slots.enqueue()).collect();
        for place in [POINT.file, POINT.partial] {
            slots.leave_behind(Left::from([(place, rest(7, true, false))]));
            assert!(slots.left_by_another(tickets[1], &POINT, 8));
            assert!(!slots.left_by_another(tickets[1], &POINT, 7), "dieselbe Quelle");
            slots.state().left.clear();
        }

        slots.leave_behind(Left::from([(POINT.file, rest(7, false, true))]));
        assert!(!slots.left_by_another(tickets[1], &POINT, 8), "aufgegeben");
        assert!(slots.left_half(tickets[1], &POINT));
        // Was danach dort ankam, ist das, was dort liegt.
        slots.leave_behind(Left::from([(POINT.file, rest(8, true, false))]));
        assert!(!slots.left_by_another(tickets[1], &POINT, 8));
        assert!(slots.left_by_another(tickets[1], &POINT, 7));
        assert!(!slots.left_half(tickets[1], &POINT));
        slots.state().left.clear();

        let first = soon(slots.acquire(tickets[0])).await;
        slots.leave_behind(Left::from([(POINT.file, rest(7, true, false))]));
        let later = slots.enqueue();
        drop(first);
        assert!(slots.left_by_another(tickets[1], &POINT, 8));
        assert!(!slots.left_by_another(later, &POINT, 8), "kam danach");
        slots.leave(tickets[1]);
        assert!(slots.state().left.is_empty(), "wer es wissen musste, ist weg");
    }

    const POINT: Point = Point {
        loose: 1,
        file: 10,
        partial: 11,
    };

    fn rest(origin: u64, done: bool, given_up: bool) -> Rest {
        Rest {
            until: 0,
            loose: POINT.loose,
            origin,
            done,
            half: true,
            given_up,
        }
    }

    /// Einer wartet oder läuft tagelang, und daneben kommen und gehen andere: Gemerkt wird nur, was ihn angeht.
    #[tokio::test]
    async fn nothing_grows_while_one_waits_for_days() {
        let slots = Slots::default();
        let long = slots.enqueue();
        let running = soon(slots.acquire(long)).await;
        assert!(slots.claim(long, places([POINT.loose])));
        let waiting = slots.enqueue();
        let second = soon(slots.acquire(waiting)).await;
        assert!(!slots.claim(waiting, places([POINT.loose])));
        drop(second);
        for number in 100..200u64 {
            let ticket = slots.enqueue();
            let slot = soon(slots.acquire(ticket)).await;
            assert!(slots.claim(ticket, places([number])));
            let loose = if number == 150 { POINT.loose } else { number };
            let rest = Rest {
                loose,
                ..rest(7, true, false)
            };
            slots.leave_behind(Left::from([(number, rest)]));
            drop(slot);
            assert!(slots.state().left.len() <= 1, "{number}");
        }

        assert_eq!(slots.state().left.keys().collect::<Vec<_>>(), [&150]);
        drop(running);
    }

    /// Wer weiß noch nicht, was er schreibt, den kann alles angehen – aber nie mehr als so viel.
    #[tokio::test]
    async fn what_is_remembered_has_a_limit() {
        let slots = Slots::default();
        let ticket = slots.enqueue();
        // Gesagt wird es einmal.
        for (start, said) in [(0u64, true), (600_000, false)] {
            let places = start..start + 600_000;
            let full = slots.leave_behind(places.map(|place| (place, rest(7, true, false))).collect());
            assert_eq!(full, said);
        }
        assert_eq!(slots.state().left.len(), LEFT_LIMIT);
        slots.leave(ticket);
        let state = slots.state();
        assert!(state.left.is_empty() && state.left.capacity() == 0);
    }

    /// Wen der Benutzer nach vorn stellt, der geht auch dem vor, der schon länger auf dieselbe Stelle wartet.
    #[tokio::test]
    async fn who_is_moved_ahead_goes_ahead() {
        for late in [false, true] {
            let slots = Slots::default();
            let tickets: Vec<u64> = (0..3).map(|_| slots.enqueue()).collect();
            let first = soon(slots.acquire(tickets[0])).await;
            assert!(slots.claim(tickets[0], places([1])));
            let folder = soon(slots.acquire(tickets[1])).await;
            assert!(!slots.claim(tickets[1], places([1, 2])));
            drop(folder);
            if late {
                // Auch, wenn der andere erst nach hinten rückt, als dieser schon seinen Platz hat.
                let slot = soon(slots.acquire(tickets[2])).await;
                assert!(slots.move_before(tickets[1], None));
                assert!(slots.claim(tickets[2], places([2])));
                drop(slot);
                continue;
            }

            assert!(slots.move_before(tickets[2], Some(tickets[1])));
            let slot = soon(slots.acquire(tickets[2])).await;
            assert!(slots.claim(tickets[2], places([2])));
            drop(slot);
            // Will er, was dem Laufenden gehört, wartet er vor dem anderen.
            let again = slots.enqueue();
            assert!(slots.move_before(again, Some(tickets[1])));
            let slot = soon(slots.acquire(again)).await;
            assert!(!slots.claim(again, places([1])));
            drop(slot);
            drop(first);
            let _again = soon(slots.acquire(again)).await;
            assert!(slots.claim(again, places([1])));
            let folder = slots.acquire(tickets[1]);
            tokio::pin!(folder);
            assert!(timeout(SHORT, &mut folder).await.is_err());
        }
    }

    /// Wer beim zweiten Blick weniger will, gibt den Rest gleich frei.
    #[tokio::test]
    async fn who_wants_less_wakes_who_waits_for_the_rest() {
        let slots = Slots::default();
        let tickets: Vec<u64> = (0..2).map(|_| slots.enqueue()).collect();
        let _first = soon(slots.acquire(tickets[0])).await;
        assert!(slots.claim(tickets[0], places([1, 2])));
        let second = soon(slots.acquire(tickets[1])).await;
        assert!(!slots.claim(tickets[1], places([2])));
        drop(second);
        let second = slots.acquire(tickets[1]);
        tokio::pin!(second);
        assert!(timeout(SHORT, &mut second).await.is_err());
        assert!(slots.claim(tickets[0], places([1])));
        let _second = soon(second).await;
    }

    /// Viele Transfers, die sich gegenseitig in die Quere kommen: Nie gehört eine Stelle zweien, und alle kommen zu Ende.
    #[tokio::test(flavor = "multi_thread", worker_threads = 4)]
    async fn nobody_shares_a_place_and_nobody_waits_for_ever() {
        let slots = Arc::new(Slots::default());
        let owned: Arc<Mutex<HashSet<u64>>> = Arc::default();
        let mut tasks = Vec::new();
        for number in 0..400u64 {
            let (slots, owned) = (Arc::clone(&slots), Arc::clone(&owned));
            let ticket = slots.enqueue();
            // Jeder will drei von sieben Stellen; jeder elfte gibt auf, während er wartet.
            let wanted = places([number % 7, number * 3 % 7, number / 5 % 7]);
            tasks.push(tokio::spawn(async move {
                loop {
                    let slot = slots.acquire(ticket).await;
                    if slots.claim(ticket, wanted.clone()) {
                        for place in &wanted {
                            assert!(lock(&owned).insert(*place), "zwei an einer Stelle");
                        }
                        tokio::task::yield_now().await;
                        for place in &wanted {
                            lock(&owned).remove(place);
                        }
                        return drop(slot);
                    }
                    drop(slot);
                    if number % 11 == 0 {
                        return slots.leave(ticket);
                    }
                }
            }));
        }
        for task in tasks {
            timeout(Duration::from_secs(20), task)
                .await
                .expect("kommt zu Ende")
                .unwrap();
        }
        let state = slots.state();
        assert!(state.running.is_empty() && state.waiting.is_empty() && state.left.is_empty());
    }

    #[test]
    fn a_local_name_cannot_pretend_to_be_another_kind_of_file() {
        // U+202E dreht die Schreibrichtung: Der Explorer zeigte „rechnungexe.pdf“ für eine .exe.
        assert_eq!(
            local_name("rechnung\u{202E}fdp.exe").as_deref(),
            Some("rechnung_fdp.exe")
        );
        for hidden in [
            '\u{061C}', '\u{200E}', '\u{200F}', '\u{202A}', '\u{202D}', '\u{2066}', '\u{2069}', '\u{2028}', '\u{2029}',
        ] {
            assert_eq!(
                local_name(&format!("a{hidden}b")).as_deref(),
                Some("a_b"),
                "{:04x}",
                hidden as u32
            );
        }

        // Gewöhnliche Schrift von rechts nach links bleibt, wie sie ist.
        assert_eq!(local_name("שלום.txt").as_deref(), Some("שלום.txt"));
    }

    #[test]
    fn ordinary_names_stay_as_they_are() {
        for name in [
            "notes.txt",
            ".bashrc",
            "my file (1).tar.gz",
            "ünïcödé",
            "console.log",
            "a..b",
            "$(reboot)",
            "-rf",
            "semi;colon&and",
        ] {
            assert_eq!(local_name(name).as_deref(), Some(name), "{name}");
        }
    }

    #[test]
    fn names_that_are_no_names_are_refused() {
        for name in ["", ".", "..", "../evil", "a/b", "/etc/passwd"] {
            assert_eq!(local_name(name), None, "{name:?}");
        }
    }

    #[test]
    fn names_windows_cannot_hold_are_replaced_by_a_single_harmless_one() {
        for (name, expected) in [
            ("backup-12:00.tar", "backup-12_00.tar"),
            ("1700000000.M1P2.host:2,S", "1700000000.M1P2.host_2,S"),
            ("..\\evil", ".._evil"),
            ("..\\..\\Startup\\x.bat", ".._.._Startup_x.bat"),
            ("C:evil", "C_evil"),
            ("file.txt:stream", "file.txt_stream"),
            ("nul", "_nul"),
            ("NUL.txt", "_NUL.txt"),
            ("com1", "_com1"),
            ("CON", "_CON"),
            ("con .txt", "_con .txt"),
            ("trailing.", "trailing_"),
            ("trailing ", "trailing_"),
            ("dots...", "dots___"),
            ("...", "___"),
            ("new\nline", "new_line"),
            ("tab\tname", "tab_name"),
            ("what?", "what_"),
            ("pipe|", "pipe_"),
            ("quote\"s", "quote_s"),
            ("<a>*", "_a__"),
        ] {
            let local = local_name(name).unwrap_or_else(|| panic!("{name:?} wird abgelehnt"));
            assert_eq!(local, expected, "{name:?}");

            // Was herauskommt, ist selbst ein Name, an dem nichts mehr zu ändern ist – also genau ein Teil.
            assert_eq!(local_name(&local).as_deref(), Some(expected), "{name:?}");
            assert_eq!(Path::new(&local).components().count(), 1, "{name:?}");
        }
    }

    #[test]
    fn the_target_of_a_download_is_the_local_name_inside_the_chosen_folder() {
        let downloads = Path::new("downloads");
        assert_eq!(
            download_target(downloads, "/var/log/app.log"),
            Some(downloads.join("app.log"))
        );
        assert_eq!(
            download_target(downloads, "/var/backup-12:00/"),
            Some(downloads.join("backup-12_00"))
        );
        assert_eq!(download_target(downloads, "/"), None);
        assert_eq!(download_target(downloads, "/var/.."), None);
    }

    #[test]
    fn names_that_fall_together_get_a_number() {
        let mut taken = Taken::default();
        assert_eq!(taken.claim("Makefile".to_owned()), "Makefile");
        assert_eq!(taken.claim("makefile".to_owned()), "makefile (2)");
        assert_eq!(taken.claim("MAKEFILE".to_owned()), "MAKEFILE (3)");
        assert_eq!(taken.claim("a_b.txt".to_owned()), "a_b.txt");
        assert_eq!(taken.claim("a_b.txt".to_owned()), "a_b (2).txt");
        assert_eq!(taken.claim(".profile".to_owned()), ".profile");
        assert_eq!(taken.claim(".profile".to_owned()), ".profile (2)");
        // Auch der Name mit Nummer kann schon vergeben sein.
        assert_eq!(taken.claim("a_b (2).txt".to_owned()), "a_b (2) (2).txt");
        assert_eq!(taken.claim("a_b.txt".to_owned()), "a_b (3).txt");
    }

    #[test]
    fn errors_of_the_remote_file_are_not_blamed_on_the_local_disk() {
        let code = |error: std::io::Error| match remote_io(error) {
            Stop::Failed(failure) => failure.code,
            Stop::Cancelled => "cancelled",
            Stop::Taken => "taken",
            Stop::Foreign(_) => "foreign",
            Stop::Itself(_) => "itself",
        };

        // So meldet sich eine abgerissene Verbindung, während eine Datei gelesen wird.
        assert_eq!(code(std::io::Error::other("sender dropped")), "connection");
        assert_eq!(code(std::io::Error::other("Channel closed")), "connection");
        assert_eq!(code(std::io::Error::from(std::io::ErrorKind::TimedOut)), "timeout");
        assert_eq!(code(std::io::Error::other("Permission denied")), "permission_denied");
        assert_eq!(code(std::io::Error::other("Failure")), "failed");
    }

    fn key(name: &str) -> Key {
        Key {
            direction: Direction::Download,
            local: PathBuf::from("downloads"),
            remote: format!("/srv/{name}"),
            name: None,
            profile: Some("p1".to_owned()),
            target: None,
        }
    }

    /// Eine Spur mit einer liegen gebliebenen Teil-Datei, die es wirklich gibt.
    fn trail_with_partial(directory: &Path, name: &str) -> (Trail, PathBuf) {
        let partial = directory.join(format!("{name}{PARTIAL_SUFFIX}"));
        std::fs::write(&partial, "halb").unwrap();
        let source = Stamp {
            size: 8,
            modified: Some(Duration::from_secs(1)),
            vague: false,
            asked: None,
        };
        let mut trail = Trail::default();
        trail.insert(
            format!("/srv/{name}"),
            Mark {
                refused: false,
                source,
                reached: Reached::Kept(partial.clone()),
            },
        );
        trail.insert(
            "/srv/fertig".to_owned(),
            Mark {
                refused: false,
                source,
                reached: Reached::Whole,
            },
        );
        (trail, partial)
    }

    fn scratch(name: &str) -> PathBuf {
        let directory = std::env::temp_dir().join(format!("nexus-core-trails-{}-{name}", std::process::id()));
        let _ = std::fs::remove_dir_all(&directory);
        std::fs::create_dir_all(&directory).unwrap();
        directory
    }

    #[test]
    fn a_trail_is_handed_out_once_and_only_for_its_own_transfer() {
        let directory = scratch("once");
        let trails = Trails::default();
        let (trail, partial) = trail_with_partial(&directory, "a.bin");
        trails.keep(key("a.bin"), trail);

        assert!(trails.take(&key("b.bin"), None).is_none());
        let taken = trails.take(&key("a.bin"), None).expect("die Spur des Transfers");
        assert_eq!(taken.files.len(), 2);
        assert!(trails.take(&key("a.bin"), None).is_none());

        // Solange jemand die Spur hält, bleibt die Teil-Datei; fällt sie ungenutzt, geht die Teil-Datei mit.
        assert!(partial.exists());
        drop(taken);
        assert!(!partial.exists());
        let _ = std::fs::remove_dir_all(directory);
    }

    #[test]
    fn partial_files_go_away_with_the_trail_that_kept_them() {
        let directory = scratch("gone");
        let other = directory.join("fremd.txt");
        std::fs::write(&other, "bleibt").unwrap();
        let trails = Trails::default();

        // Mehr, als sich der Kern merkt: Die ältesten fallen heraus, ihre Teil-Dateien verschwinden.
        let partials: Vec<PathBuf> = (0..TRAILS + 2)
            .map(|number| {
                let name = format!("f-{number}.bin");
                let (trail, partial) = trail_with_partial(&directory, &name);
                trails.keep(key(&name), trail);
                partial
            })
            .collect();
        assert!(!partials[0].exists() && !partials[1].exists());
        assert!(partials[2..].iter().all(|partial| partial.exists()));

        // Ein neuer Stand desselben Transfers ersetzt den alten, statt neben ihm zu stehen.
        let (again, _) = trail_with_partial(&directory, "f-5.bin");
        trails.keep(key("f-5.bin"), again);
        assert!(partials[2..].iter().all(|partial| partial.exists()));

        // Zeigt die App einen Transfer nicht mehr, bleibt nichts liegen, was nur er hätte fortsetzen können.
        trails.retain(&[key("f-5.bin"), key("f-7.bin"), key("nie-gesehen.bin")]);
        for (number, partial) in partials.iter().enumerate() {
            assert_eq!(partial.exists(), number == 5 || number == 7, "{number}");
        }

        trails.retain(&[]);
        assert!(partials.iter().all(|partial| !partial.exists()));
        assert!(other.exists());
        let _ = std::fs::remove_dir_all(directory);
    }

    #[test]
    fn trails_outlive_the_core_in_its_data_folder() {
        let directory = scratch("saved");
        let file = directory.join("trails.json");
        let (trail, partial) = trail_with_partial(&directory, "a.bin");
        let sent = Stamp {
            size: 5_000_000_000,
            modified: Some(Duration::new(1_700_000_000, 123_456_700)),
            vague: false,
            asked: None,
        };
        let mut upload = Trail::default();
        upload.insert(
            "C:\\Daten\\groß.iso".to_owned(),
            Mark {
                refused: false,
                source: sent,
                reached: Reached::Sent(4_294_967_297),
            },
        );
        let upload_key = Key {
            direction: Direction::Upload,
            local: PathBuf::from("C:\\Daten"),
            remote: "/srv".to_owned(),
            name: Some("anders".to_owned()),
            profile: Some("p1".to_owned()),
            target: Some("p2".to_owned()),
        };

        {
            let trails = Trails::load(file.clone());
            trails.keep(key("a.bin"), trail);
            trails.keep(upload_key.clone(), upload);
            trails.save();
        }

        // Der Kern ist zu Ende – die Teil-Datei bleibt liegen, denn der nächste kann sie fortsetzen.
        assert!(partial.exists());
        let trails = Trails::load(file.clone());
        let download = trails.take(&key("a.bin"), None).expect("die Spur des Downloads");
        assert_eq!(download.files["/srv/a.bin"].reached, Reached::Kept(partial.clone()));
        assert_eq!(download.files["/srv/fertig"].reached, Reached::Whole);
        assert_eq!(
            download.files["/srv/a.bin"].source.modified,
            Some(Duration::from_secs(1))
        );
        let upload = trails.take(&upload_key, None).expect("die Spur des Uploads");
        assert_eq!(
            upload.files["C:\\Daten\\groß.iso"].reached,
            Reached::Sent(4_294_967_297)
        );
        assert!(
            upload.files["C:\\Daten\\groß.iso"].source.same(sent),
            "auf die Nanosekunde"
        );

        // Herausgenommen und nicht zurückgelegt: Nach dem Ende des Transfers steht das auch in der Datei.
        drop((download, upload));
        trails.save();
        assert!(Trails::load(file).take(&key("a.bin"), None).is_none());
        let _ = std::fs::remove_dir_all(directory);
    }

    #[test]
    fn a_file_of_trails_that_cannot_be_read_means_there_are_none() {
        let directory = scratch("broken");
        for (name, content) in [
            ("kaputt.json", "{ das ist kein JSON"),
            ("neuer.json", r#"{"version":99,"trails":[]}"#),
            ("fehlt.json", ""),
        ] {
            let file = directory.join(name);
            if !content.is_empty() {
                std::fs::write(&file, content).unwrap();
            }

            let trails = Trails::load(file.clone());
            assert!(trails.take(&key("a.bin"), None).is_none(), "{name}");

            // Und der Kern arbeitet weiter: Die nächste Spur überschreibt die Datei.
            let (trail, _) = trail_with_partial(&directory, "a.bin");
            trails.keep(key("a.bin"), trail);
            trails.save();
            assert!(Trails::load(file).take(&key("a.bin"), None).is_some(), "{name}");
        }

        let _ = std::fs::remove_dir_all(directory);
    }

    #[test]
    fn only_partial_files_are_ever_removed_for_a_trail() {
        let directory = scratch("guard");
        let precious = directory.join("wichtig.txt");
        std::fs::write(&precious, "bleibt").unwrap();
        let file = directory.join("trails.json");

        // Jemand hat die Datei von Hand geändert: Als liegen gebliebene Teil-Datei steht dort etwas ganz anderes.
        let saved = serde_json::json!({ "version": 1, "trails": [{
            "direction": "download", "local": "downloads", "remote": "/srv/a.bin", "name": null, "profile": "p1",
            "files": { "/srv/a.bin": { "source": { "size": 1, "modified": { "secs": 1, "nanos": 0 } }, "reached": { "kept": precious } } },
        }] });
        std::fs::write(&file, saved.to_string()).unwrap();

        let trails = Trails::load(file);
        assert!(trails.take(&key("a.bin"), None).is_some());
        trails.retain(&[]);
        assert!(precious.exists());
        let _ = std::fs::remove_dir_all(directory);
    }

    #[test]
    fn a_running_transfer_is_written_down_and_outlives_a_core_that_ends_in_the_middle() {
        let directory = scratch("running");
        let file = directory.join("trails.json");
        let partial = directory.join("a.bin.nexus-part");
        std::fs::write(&partial, "angefangen").unwrap();
        let stamp = Stamp {
            size: 100,
            modified: Some(Duration::from_secs(1)),
            vague: false,
            asked: None,
        };
        let writing = Reached::Writing {
            partial: partial.clone(),
            safe: 4,
        };

        {
            let trails = Trails::load(file.clone());
            let running = Arc::new(Mutex::new(Trail::default()));
            trails.start(7, key("a.bin"), running.clone());
            lock(&running).insert(
                "/srv/a.bin".to_owned(),
                Mark {
                    refused: false,
                    source: stamp,
                    reached: Reached::Writing {
                        partial: partial.clone(),
                        safe: 4,
                    },
                },
            );
            trails.changed();

            // Der Kern endet, bevor der Transfer zu Ende kam – etwa, weil er nicht mehr rechtzeitig fertig wurde.
            drop(trails);
            drop(running);
        }

        assert!(partial.exists(), "die Teil-Datei gehört dem nächsten Kern");
        let trails = Trails::load(file);
        let found = trails
            .take(&key("a.bin"), None)
            .expect("die Spur des laufenden Transfers");
        assert_eq!(found.files["/srv/a.bin"].reached, writing);

        // Wer sie nicht fortsetzt, lässt sie fallen – und mit ihr die Teil-Datei.
        drop(found);
        assert!(!partial.exists());
        let _ = std::fs::remove_dir_all(directory);
    }

    #[test]
    fn a_transfer_that_ends_takes_its_running_trail_out_of_the_file() {
        let directory = scratch("finished");
        let file = directory.join("trails.json");
        let trails = Trails::load(file.clone());
        let running = Arc::new(Mutex::new(Trail::default()));
        trails.start(7, key("a.bin"), running.clone());
        lock(&running).insert(
            "/srv/a.bin".to_owned(),
            Mark {
                refused: false,
                source: Stamp {
                    size: 1,
                    modified: None,
                    vague: false,
                    asked: None,
                },
                reached: Reached::Whole,
            },
        );
        trails.changed();
        assert!(std::fs::read_to_string(&file).unwrap().contains("/srv/a.bin"));

        trails.finish(7);
        trails.save();
        assert!(Trails::load(file).take(&key("a.bin"), None).is_none());
        let _ = std::fs::remove_dir_all(directory);
    }

    #[test]
    fn a_file_counts_as_the_same_only_with_the_same_size_and_time() {
        let stamp = |size, seconds: Option<u64>| Stamp {
            size,
            modified: seconds.map(Duration::from_secs),
            vague: false,
            asked: None,
        };
        assert!(stamp(5, Some(100)).same(stamp(5, Some(100))));
        assert!(!stamp(5, Some(100)).same(stamp(6, Some(100))));
        assert!(!stamp(5, Some(100)).same(stamp(5, Some(101))));
        // Nennt der Server keine Zeit, lässt sich nicht sagen, ob die Datei noch dieselbe ist.
        assert!(!stamp(5, None).same(stamp(5, None)));
    }

    /// Viele Spuren, die nur Ausgelassenes kennen, drängen keine hinaus, mit der eine Teil-Datei fortgesetzt werden kann.
    #[test]
    fn trails_that_only_know_what_was_left_out_go_first() {
        let directory = scratch("foreign");
        let trails = Trails::default();
        let (with_partial, partial) = trail_with_partial(&directory, "a.bin");
        trails.keep(key("a.bin"), with_partial);
        for number in 0..2 * TRAILS {
            let mut only_foreign = Trail::default();
            only_foreign.foreign.insert(format!("/srv/{number}"));
            trails.keep(key(&format!("left-{number}")), only_foreign);
        }

        assert_eq!(trails.all().len(), TRAILS);
        assert!(partial.exists());
        let kept = trails.take(&key("a.bin"), None);
        assert!(kept.is_some_and(|trail| trail.partials.len() == 1));
        let _ = std::fs::remove_dir_all(directory);
    }

    /// Wer eine Teil-Datei neu beginnt, nimmt sie jeder anderen Spur – unter Windows auch der, die sie anders schreibt.
    #[test]
    fn a_partial_file_that_starts_over_belongs_to_nobody_else() {
        let directory = scratch("disown");
        let trails = Trails::default();
        for name in ["a.bin", "b.bin"] {
            let (trail, _) = trail_with_partial(&directory, name);
            trails.keep(key(name), trail);
        }
        let files = |name: &str| {
            let trail = trails.take(&key(name), None).unwrap();
            let count = trail.files.len();
            trails.keep(key(name), trail);
            count
        };
        let (a, b) = (files("a.bin"), files("b.bin"));

        trails.disown(&directory.join("a.bin.nexus-part"), 0);
        assert_eq!((files("a.bin"), files("b.bin")), (a - 1, b));

        trails.disown(&directory.join("B.BIN.nexus-part"), 0);
        assert_eq!(files("b.bin"), if cfg!(windows) { b - 1 } else { b });
        assert!(place(Path::new("a")) != place(Path::new("b")));
        // Unter Windows zählen die Teile, nicht, wie sie getrennt sind.
        for (one, other) in [("a/B.part", "A\\b.part"), ("a/b.part", "a//b.part")] {
            assert_eq!(
                place(Path::new(one)) == place(Path::new(other)),
                cfg!(windows) || !one.contains('B'),
                "{one}, {other}"
            );
        }

        // Auch die eines Transfers, der wartet – nur nicht die eigene.
        let partial = directory.join("c.bin.nexus-part");
        let held = |name: &str| Arc::new(Mutex::new(trail_with_partial(&directory, name).0));
        let (own, waiting) = (held("c.bin"), held("c.bin"));
        trails.start(7, key("own"), own.clone());
        trails.start(8, key("waiting"), waiting.clone());
        trails.disown(&partial, 7);
        assert_eq!((lock(&own).files.len(), lock(&waiting).files.len()), (2, 1));
        let _ = std::fs::remove_dir_all(directory);
    }

    /// Mitten in einer Datei geht es nur weiter, wenn Größe und Zeit genau dieselben sind.
    #[test]
    fn a_file_is_continued_only_where_the_times_can_tell() {
        let exact = |seconds| Stamp {
            size: 5,
            modified: Some(Duration::from_secs(seconds)),
            vague: false,
            asked: None,
        };
        let rough = |asked| Stamp {
            vague: true,
            asked,
            ..exact(120)
        };
        assert!(exact(120).exactly_same(exact(120)));
        assert!(!exact(120).exactly_same(exact(121)));
        // 1970 ist keine Zeit.
        assert!(exact(0).same(exact(0)) && !exact(0).exactly_same(exact(0)));
        // Eine Liste ohne Sekunden sagt es nicht, die Datei selbst schon – auch wenn die Liste sie anders nennt, weil sie
        // inzwischen nur noch den Tag zeigt.
        assert!(rough(None).same(rough(None)) && !rough(None).exactly_same(rough(None)));
        assert!(rough(Some(125)).exactly_same(rough(Some(125))));
        assert!(!rough(Some(125)).exactly_same(rough(Some(126))) && !rough(Some(125)).same(rough(Some(126))));
        let by_day = Stamp {
            modified: Some(Duration::ZERO),
            ..rough(Some(125))
        };
        assert!(by_day.exactly_same(rough(Some(125))));
        assert!(
            !Stamp {
                size: 6,
                ..rough(Some(125))
            }
            .exactly_same(rough(Some(125)))
        );
        // Was nicht auf dieselbe Weise gefragt wurde, lässt sich nicht vergleichen: die Spur von 0.7.0 und die Liste eines
        // Servers, der inzwischen anders auflistet.
        let old: Stamp = serde_json::from_str(r#"{"size":5,"modified":{"secs":120,"nanos":0}}"#).unwrap();
        assert!(old.exactly_same(exact(120)));
        assert!(!old.exactly_same(rough(Some(120))) && !rough(Some(120)).exactly_same(old));
        assert!(!old.exactly_same(rough(None)) && !rough(None).exactly_same(exact(120)));
        // Und eine genaue Spur steht da wie bisher – eine ältere Fassung liest sie.
        assert_eq!(
            serde_json::to_string(&exact(120)).unwrap(),
            r#"{"size":5,"modified":{"secs":120,"nanos":0}}"#
        );
    }

    #[test]
    fn a_newly_kept_trail_is_not_dropped_immediately_and_sent_counts_as_started() {
        let directory = scratch("kept");
        let trails = Trails::default();
        // 32 Spuren mit Teil-Dateien: Eine neue Spur ohne Teil-Datei darf nicht sofort selbst wieder fallen.
        for number in 0..TRAILS {
            let name = format!("p-{number}.bin");
            let (trail, _) = trail_with_partial(&directory, &name);
            trails.keep(key(&name), trail);
        }
        let mut fresh = Trail::default();
        fresh.foreign.insert("/srv/neu".to_owned());
        trails.keep(key("fresh"), fresh);
        assert_eq!(trails.all().len(), TRAILS);
        assert!(trails.take(&key("fresh"), None).is_some(), "neue Spur bleibt");

        // Eine Upload-/Relay-Spur mit `Sent(n)` zählt als angefangen und wird von Spuren ohne Stück nicht verdrängt.
        let trails = Trails::default();
        let mut upload = Trail::default();
        upload.insert(
            "/srv/up.bin".to_owned(),
            Mark {
                source: Stamp {
                    size: 100,
                    modified: Some(Duration::from_secs(1)),
                    vague: false,
                    asked: None,
                },
                reached: Reached::Sent(50),
                refused: false,
            },
        );
        trails.keep(key("up.bin"), upload);
        for number in 0..2 * TRAILS {
            let mut only_foreign = Trail::default();
            only_foreign.foreign.insert(format!("/srv/{number}"));
            trails.keep(key(&format!("left-{number}")), only_foreign);
        }
        assert_eq!(trails.all().len(), TRAILS);
        assert!(trails.take(&key("up.bin"), None).is_some(), "Upload-Spur bleibt");
        let _ = std::fs::remove_dir_all(directory);
    }

    #[test]
    fn same_name_ignores_case() {
        assert!(same_name("Y.bin.nexus-part", "y.bin.nexus-part"));
        assert!(same_name("Ü.BIN.nexus-part", "ü.bin.nexus-part"));
        assert!(!same_name("a.bin", "a.bin.nexus-part"));
    }

    #[test]
    fn the_partial_file_sits_next_to_its_target() {
        assert_eq!(
            partial_path(Path::new("downloads").join("backup.tar.gz").as_path()),
            Path::new("downloads").join("backup.tar.gz.nexus-part")
        );
    }
}
