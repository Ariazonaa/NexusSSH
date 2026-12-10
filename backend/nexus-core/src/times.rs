//! Wie genau sich die Änderungszeiten zweier Dateien vergleichen lassen, wenn Transfers die Zeit der Quelle behalten
//! (`preserve`): „gleich alt“ gilt nur, wo die Zeit nachweislich ankommt und sekundengenau zurückkommt – sonst „nicht
//! älter“, wie ohne den Schalter. Sonst wäre ein Ziel, das die Zeit nicht annimmt (FTP ohne `MFMT`) oder nur grob nennt
//! (`LIST`, `ls -l`), nie „gleich alt“, und jede Datei ginge bei jedem Lauf noch einmal.
//!
//! Beides wird in dieser Verbindung festgestellt, nie am Namen des Servers: ob er das Setzen der Zeit überhaupt
//! anbietet (bei FTP `FEAT`), was aus jeder gesetzten Zeit wurde (Antwort des Servers und Blick zurück auf die Datei),
//! und ob die Liste, mit der verglichen wird, Sekunden nennt. [`Times`] gehört zu einer Sitzung
//! ([`crate::metered::Meter`]).

use std::collections::HashSet;
use std::sync::atomic::{AtomicBool, AtomicU8, AtomicU32, Ordering};
use std::sync::{Arc, Mutex, MutexGuard};

use russh_sftp::client::SftpSession;

use crate::sftp::Failure;

/// So viele Sekunden dürfen zwei Zeiten auseinanderliegen und doch dieselbe sein (manche Dateisysteme merken sich nur
/// gerade Sekunden).
pub(crate) const SLACK: u64 = 2;

/// Was [`crate::protocol::Keep`] von der Zeit verlangt; für „nur Neueres“ zählt daran nur, wie grob die Liste ist.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Age {
    /// Das Ziel ist nicht älter als die Quelle – die Zeit der Quelle zählt dabei nur so genau (in Sekunden), wie die
    /// Liste des Ziels die erhaltene nennt; 0 = wie sie ist.
    NotOlder(u64),
    /// Das Ziel ist so alt wie die Quelle.
    Same,
}

/// Ob Zeiten ankommen, die der Kern setzt.
#[derive(Default)]
struct Arrival(AtomicU8);

/// Noch nicht gemessen, aber zugesagt (SFTP gehört es zum Protokoll, FTP nennt `MFMT`).
const PROMISED: u8 = 0;
/// Nicht zugesagt und noch nicht gemessen.
const ABSENT: u8 = 1;
/// Gemessen: Die Zeit kam an.
const KEPT: u8 = 2;
/// Gemessen: Eine Zeit kam nicht an. Dabei bleibt es in dieser Verbindung.
const LOST: u8 = 3;

impl Arrival {
    fn now(&self) -> u8 {
        self.0.load(Ordering::Relaxed)
    }

    fn expected(&self) -> bool {
        matches!(self.now(), PROMISED | KEPT)
    }

    fn measured(&self, arrived: bool) {
        self.0.fetch_max(if arrived { KEPT } else { LOST }, Ordering::Relaxed);
    }
}

/// Was eine Sitzung über die Zeiten ihrer Dateien weiß.
#[derive(Default)]
pub(crate) struct Times {
    /// Auf dem Server.
    there: Arrival,
    /// Auf diesem Rechner: Nicht jedes Laufwerk nimmt eine Zeit an (WebDAV, FUSE).
    here: Arrival,
    /// Die Listen nennen keine Sekunden.
    rough: AtomicBool,
    /// Nach der Zeit einer einzelnen Datei lässt sich genau fragen ([`exact`]).
    askable: AtomicBool,
    /// In dieser Verbindung wurde schon einmal eine Zeit genannt, nach der jemand fragte.
    answered: AtomicBool,
    /// Auf eine Frage kam nichts, und beantwortet wurde noch keine: Der Server verstummt daran oder trennt.
    mute: AtomicBool,
    /// Wie oft hintereinander [`utc`] fragte und keine Zeit bekam.
    unanswered: AtomicU32,
    /// Grobe Listen dieser Sitzung stehen in einer Zeitzone, die niemand nennt (FTP); was davon herausgefunden ist.
    zone: Option<crate::zone::Zone>,
    /// Ob in dieser Verbindung schon jemand Zeiten erhalten oder mit erhaltenen verglichen hat.
    asked: AtomicBool,
    /// Dateien, die seither geschrieben wurden, ohne dass danach ihre Zeit gesetzt wurde: Dort nennt die Liste den Moment
    /// der Übertragung. Nur wo sie grob ist, sonst sagt die Zeit es selbst – und nur, wenn jemand danach fragt.
    unset: Mutex<HashSet<String>>,
    /// Wer als Erster misst, hält das; die anderen warten, statt dieselbe Frage mit je einer Datei zu beantworten.
    measuring: tokio::sync::Mutex<()>,
}

impl Times {
    /// Der Server sagt selbst, dass er keine Zeiten setzt.
    pub(crate) fn mark_absent(&self) {
        self.there.0.fetch_max(ABSENT, Ordering::Relaxed);
    }

    /// Die Listen dieser Sitzung nennen keine Sekunden.
    pub(crate) fn mark_rough(&self) {
        self.rough.store(true, Ordering::Relaxed);
    }

    pub(crate) fn rough(&self) -> bool {
        self.rough.load(Ordering::Relaxed)
    }

    /// Für eine Sitzung, deren Listen in einer unbekannten Zeitzone stehen können.
    pub(crate) fn zoned() -> Self {
        Self {
            zone: Some(crate::zone::Zone::default()),
            ..Self::default()
        }
    }

    /// Die Zone, in der `listed` steht, wenn sie erst herausgefunden werden muss: nicht, wo die Liste Sekunden nennt (`MLSD`
    /// ist in UTC), nicht ohne `MDTM`, und nicht bei einer Zeit, die nur den Tag nennt.
    fn zone(&self, listed: u64) -> Option<&crate::zone::Zone> {
        let minutes = || grain_of(Some(listed), now()) < 86_400;
        self.zone.as_ref().filter(|_| self.needs_zone() && minutes())
    }

    /// Ob hier Listen stehen, deren Zeitzone erst herauszufinden ist ([`utc`]).
    pub(crate) fn needs_zone(&self) -> bool {
        self.in_unknown_zone() && self.askable()
    }

    /// Ob hier Listen stehen, deren Zeitzone sich nicht herausfinden lässt.
    pub(crate) fn lost_zone(&self) -> bool {
        self.in_unknown_zone() && !self.askable()
    }

    fn in_unknown_zone(&self) -> bool {
        self.zone.is_some() && self.rough()
    }

    /// Der Server hat die Zeit einer Datei genannt.
    pub(crate) fn mark_answered(&self) {
        self.answered.store(true, Ordering::Relaxed);
    }

    pub(crate) fn answered(&self) -> bool {
        self.answered.load(Ordering::Relaxed)
    }

    /// Wer eine Datei öffnet und danach fragt, erfährt ihre Zeit auf die Sekunde, auch wo die Liste es nicht tut.
    pub(crate) fn mark_askable(&self, askable: bool) {
        self.askable.store(askable, Ordering::Relaxed);
    }

    /// Ob der Server die Frage kennt, soweit er selbst es sagt.
    pub(crate) fn offers_answers(&self) -> bool {
        self.askable.load(Ordering::Relaxed)
    }

    /// Ob eine Frage eine Antwort verspricht.
    pub(crate) fn askable(&self) -> bool {
        self.worth_asking(false)
    }

    /// Ob es sich lohnt zu fragen: An einem Server, der daran verstummt, nur, wenn etwas an der Antwort hängt (`matters`).
    pub(crate) fn worth_asking(&self, matters: bool) -> bool {
        self.offers_answers() && (matters || !self.mute.load(Ordering::Relaxed))
    }

    /// Auf eine Frage kam nichts, obwohl die Verbindung steht oder sich wieder aufbauen ließ.
    pub(crate) fn mark_unheard(&self) {
        if !self.answered() {
            self.mute.store(true, Ordering::Relaxed);
        }
    }

    /// Ob die Zeit aus einer Liste sagt, ob eine Datei noch dieselbe ist.
    pub(crate) fn tells(&self, listed: Option<u64>) -> bool {
        !self.rough() && named(listed).is_some()
    }

    fn unset(&self) -> MutexGuard<'_, HashSet<String>> {
        self.unset.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
    }

    /// Ein Transfer soll Zeiten erhalten, oder jemand vergleicht mit erhaltenen.
    pub(crate) fn ask(&self) {
        self.asked.store(true, Ordering::Relaxed);
    }

    /// In die Datei wurde geschrieben: Ihre Zeit ist die dieses Moments.
    pub(crate) fn wrote(&self, path: &str) {
        if self.rough() && self.asked.load(Ordering::Relaxed) {
            self.unset().insert(path.to_owned());
        }
    }

    /// Die Zeit der Datei wurde gesetzt, oder es gibt sie nicht mehr.
    pub(crate) fn set_or_gone(&self, path: &str) {
        self.unset().remove(path);
    }

    /// Die Datei heißt jetzt anders.
    pub(crate) fn renamed(&self, from: &str, to: &str) {
        let mut unset = self.unset();
        if unset.remove(from) {
            unset.insert(to.to_owned());
        } else {
            unset.remove(to);
        }
    }

    /// Ob die Zeit dieser Datei eine gesetzte sein kann, soweit es bekannt ist.
    pub(crate) fn kept_at(&self, path: &str) -> bool {
        self.kept_there() && !self.unset().contains(path)
    }

    /// Ob der Server überhaupt anbietet, Zeiten zu setzen – gleich, was bisher daraus wurde.
    pub(crate) fn offered(&self) -> bool {
        self.there.now() != ABSENT
    }

    /// Ob schon gemessen ist, was aus einer am Server gesetzten Zeit wird.
    pub(crate) fn known_there(&self) -> bool {
        matches!(self.there.now(), KEPT | LOST)
    }

    /// Eine Zeit wurde am Server gesetzt: Kam sie an?
    pub(crate) fn measured_there(&self, arrived: bool) {
        self.there.measured(arrived);
    }

    /// Eine Zeit wurde auf diesem Rechner gesetzt: Kam sie an?
    pub(crate) fn measured_here(&self, arrived: bool) {
        self.here.measured(arrived);
    }

    /// Ob Zeiten am Server ankommen, soweit es bekannt ist.
    pub(crate) fn kept_there(&self) -> bool {
        self.there.expected()
    }

    /// Ob Zeiten auf diesem Rechner ankommen, soweit es bekannt ist.
    pub(crate) fn kept_here(&self) -> bool {
        self.here.expected()
    }

    /// Wie viel eine Zeit aus der Liste dieser Sitzung weglässt, in Sekunden; 0 = nichts.
    pub(crate) fn grain(&self, listed: Option<u64>, now: u64) -> u64 {
        if self.rough() { grain_of(listed, now) } else { 0 }
    }

    /// Für eine Datei, die nur bei genauem Vergleich geht, solange noch nichts gemessen ist: wartet, bis sie als
    /// Einzige misst oder eine andere gemessen hat. `None`: Es ist gemessen – neu entscheiden.
    pub(crate) async fn first(&self) -> Option<tokio::sync::MutexGuard<'_, ()>> {
        let guard = self.measuring.lock().await;
        (self.there.now() == PROMISED).then_some(guard)
    }
}

/// `ls -l` und `LIST` nennen Jüngeres auf die Minute und alles, was älter als ein halbes Jahr ist (oder in der Zukunft
/// liegt), auf den Tag. Die Grenze liegt hier etwas früher: Ein Tag ist an der Uhrzeit null zu erkennen.
fn grain_of(listed: Option<u64>, now: u64) -> u64 {
    const DAY: u64 = 86_400;
    match listed {
        Some(listed) if listed % DAY == 0 && (listed > now || now - listed > 150 * DAY) => DAY,
        _ => 60,
    }
}

pub(crate) fn now() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_or(0, |since| since.as_secs())
}

/// Die Zeit aus einer Liste, wenn der Server eine nennt. 1970 steht dort, wo er keine nennt (`MLSD` ohne `modify`, manche
/// SFTP-Server): Als Zeit wird das nie gesetzt, und genau verglichen wird damit nicht.
pub(crate) fn named(listed: Option<u64>) -> Option<u64> {
    listed.filter(|listed| *listed > 0)
}

/// Die Zeit einer offenen Datei auf die Sekunde, wo die Liste sie nicht nennt ([`Times::askable`]): Die beiden SFTP-Server
/// im eigenen Prozess fragen dafür die Datei selbst (`MDTM`, `stat`) und nennen keine Zeit, wenn es keine genaue gibt. Das
/// kostet einen Befehl. Verglichen werden darf sie nur mit ihresgleichen. Ein Fehler heißt, dass die Frage nicht ankam –
/// nicht, dass der Server es nicht weiß.
pub(crate) async fn exact(file: &russh_sftp::client::fs::File) -> Result<Option<u64>, Failure> {
    Ok(named(file.metadata().await?.mtime.map(u64::from)))
}

/// Nach so vielen Fragen hintereinander ohne Antwort fragt [`utc`] nicht mehr: Sonst kostete ein Server, der sie nie nennt,
/// je Datei einen Befehl.
const UNANSWERED: u32 = 8;

/// Die Zeit `listed` der Datei `path` in UTC, für den, der Zeiten erhält oder mit erhaltenen vergleicht. Nur wo eine FTP-Liste
/// in einer unbekannten Zone steht, ist das eine andere – und mitunter eine Frage an den Server ([`crate::zone`]). Weiß er es
/// nicht, ist die Zeit unbekannt: Dann wird keine gesetzt, und verglichen mit ihr bleibt nichts stehen. Die Zeit der Liste
/// gilt nur, wo er nie eine andere genannt hat – sonst stünden in einem Ordner zwei Uhren nebeneinander.
pub(crate) async fn utc(sftp: &SftpSession, path: &str, listed: Option<u64>) -> Result<Option<u64>, Failure> {
    let times = of(sftp);
    let Some((at, zone)) = named(listed).and_then(|at| Some((at, times.zone(at)?))) else {
        return Ok(listed);
    };
    if let Some(settled) = zone.settled(path, at) {
        return Ok(Some(settled));
    }

    let raw = |times: &Times| listed.filter(|_| !times.answered());
    if times.unanswered.load(Ordering::Relaxed) >= UNANSWERED {
        return Ok(raw(&times));
    }

    let file = match sftp.open(path).await.map_err(Failure::from) {
        Ok(file) => file,
        // Sie ist inzwischen weg oder nicht zu lesen: Über die Zone sagt das nichts, und scheitern darf daran nur, wer
        // sie haben will.
        Err(failure) if matches!(failure.code, "not_found" | "permission_denied") => return Ok(None),
        Err(failure) => return Err(failure),
    };
    let exact = match exact(&file).await {
        Err(failure) if matches!(failure.code, "not_found" | "permission_denied") => None,
        // Verstummt der Server daran und hat noch nie geantwortet, gilt die Liste wie überall, wo es `MDTM` nicht gibt.
        Err(failure) if !failure.lost() && !times.askable() => None,
        exact => exact?,
    };
    match exact {
        Some(exact) => {
            times.unanswered.store(0, Ordering::Relaxed);
            Ok(Some(zone.learn(path, at, exact)))
        }
        None => {
            times.unanswered.fetch_add(1, Ordering::Relaxed);
            // Stand `MDTM` nur in `FEAT`, gilt die Liste wie überall, wo es `MDTM` nicht gibt.
            Ok(raw(&times).filter(|_| !times.askable()))
        }
    }
}

/// Wie [`utc`] für viele Dateien, mit möglichst wenigen Fragen. `check` sagt, ob es weitergehen soll.
pub(crate) async fn all_in_utc<E: From<Failure>>(
    sftp: &SftpSession,
    mut files: Vec<(&str, &mut Option<u64>)>,
    check: impl Fn() -> Result<(), E>,
) -> Result<(), E> {
    if !of(sftp).needs_zone() {
        return Ok(());
    }

    files.sort_by_key(|(_, listed)| **listed);
    for (count, index) in crate::zone::order(files.len()).into_iter().enumerate() {
        check()?;
        // Wo nichts zu fragen ist, kommt sonst niemand anders zum Zug.
        if count % 1_024 == 0 {
            tokio::task::yield_now().await;
        }

        let (path, listed) = &mut files[index];
        **listed = utc(sftp, path, **listed).await?;
    }

    Ok(())
}

/// Wie [`utc`] für einen Ordner: Nach ihm lässt sich nicht fragen.
pub(crate) fn folder_in_utc(times: &Times, listed: Option<u64>) -> Option<u64> {
    match listed.and_then(|at| Some((at, times.zone(at)?))) {
        Some((at, zone)) => zone.settled("", at),
        None => listed,
    }
}

/// Was eine Sitzung über Zeiten weiß. Eine ohne Zähler weiß nichts – wie eine neue.
pub(crate) fn of(sftp: &SftpSession) -> Arc<Times> {
    crate::metered::of(sftp).map_or_else(Arc::default, |meter| Arc::clone(meter.times()))
}

/// Wie beim Hochladen nach `target` verglichen wird, wo das Ziel `listed` als Zeit nennt.
pub(crate) fn upload(preserve: bool, target: &Times, path: &str, listed: Option<u64>) -> Age {
    if !preserve || !target.kept_at(path) {
        return Age::NotOlder(0);
    }

    match target.grain(listed, now()) {
        0 => Age::Same,
        grain => Age::NotOlder(grain),
    }
}

/// Wie beim Herunterladen von `source` verglichen wird, wo die Quelle `modified` als Zeit nennt.
pub(crate) fn download(preserve: bool, source: &Times, modified: Option<u64>) -> Age {
    if preserve && source.kept_here() && !source.rough() && named(modified).is_some() {
        Age::Same
    } else {
        Age::NotOlder(0)
    }
}

/// Wie von Server zu Server verglichen wird: wie beim Hochladen, und auch die Quelle muss Sekunden nennen.
pub(crate) fn relay(
    preserve: bool,
    (source, modified): (&Times, Option<u64>),
    target: &Times,
    path: &str,
    listed: Option<u64>,
) -> Age {
    match upload(preserve && named(modified).is_some(), target, path, listed) {
        Age::Same if source.rough() => Age::NotOlder(0),
        age => age,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_time_counts_as_kept_only_where_it_is_promised_or_was_measured() {
        let times = Times::default();
        assert!(times.kept_there() && !times.known_there());
        times.measured_there(true);
        assert!(times.kept_there() && times.known_there());
        // Eine, die nicht ankam, wiegt mehr als jede, die ankam – bis zur nächsten Verbindung.
        times.measured_there(false);
        assert!(!times.kept_there() && times.known_there());
        times.measured_there(true);
        assert!(!times.kept_there() && times.known_there());
        assert!(times.kept_here());

        let absent = Times::default();
        absent.mark_absent();
        assert!(!absent.kept_there());
        // Nicht zugesagt, aber es geht: Gemessen zählt mehr als gesagt.
        absent.measured_there(true);
        assert!(absent.kept_there());
        absent.mark_absent();
        assert!(absent.kept_there());
    }

    #[test]
    fn what_is_not_known_exactly_is_not_compared_exactly() {
        let (exact, rough, lost) = (Times::default(), Times::default(), Times::default());
        rough.mark_rough();
        lost.measured_there(false);
        let (old, young) = (Some(now() / 86_400 * 86_400 - 400 * 86_400), Some(now() - 3_600));

        assert_eq!(upload(true, &exact, "a", young), Age::Same);
        assert_eq!(upload(false, &exact, "a", young), Age::NotOlder(0));
        assert_eq!(upload(true, &lost, "a", young), Age::NotOlder(0));
        assert_eq!(upload(true, &rough, "a", young), Age::NotOlder(60));
        assert_eq!(upload(true, &rough, "a", old), Age::NotOlder(86_400));
        // Eine Datei, deren Zeit hier niemand gesetzt hat, bekommt keinen Spielraum.
        // Gemerkt wird sie erst, wenn jemand Zeiten erhält oder vergleicht.
        rough.wrote("a");
        assert_eq!(upload(true, &rough, "a", old), Age::NotOlder(86_400));
        rough.ask();
        rough.wrote("a.part");
        rough.renamed("a.part", "a");
        assert_eq!(upload(true, &rough, "a", old), Age::NotOlder(0));
        assert_eq!(upload(true, &rough, "a.part", old), Age::NotOlder(86_400));
        rough.set_or_gone("a");
        assert_eq!(upload(true, &rough, "a", old), Age::NotOlder(86_400));
        rough.wrote("b");
        rough.renamed("a", "b");
        assert_eq!(upload(true, &rough, "b", old), Age::NotOlder(86_400));
        rough.measured_there(false);
        assert_eq!(upload(true, &rough, "a", old), Age::NotOlder(0));

        // Keine Zeit ist keine, auch wenn 1970 dasteht.
        assert_eq!(download(true, &lost, Some(0)), Age::NotOlder(0));
        assert_eq!(
            relay(true, (&exact, Some(0)), &Times::default(), "a", young),
            Age::NotOlder(0)
        );
        assert_eq!((named(Some(0)), named(None), named(Some(1))), (None, None, Some(1)));

        // Herunter zählt der Server nur als Quelle – ob er Zeiten annimmt, ist gleich.
        assert_eq!(download(true, &lost, young), Age::Same);
        assert_eq!(download(false, &exact, young), Age::NotOlder(0));
        assert_eq!(download(true, &rough, young), Age::NotOlder(0));
        exact.measured_here(false);
        assert_eq!(download(true, &exact, young), Age::NotOlder(0));

        assert_eq!(relay(true, (&exact, young), &Times::default(), "a", young), Age::Same);
        assert_eq!(
            relay(true, (&rough, young), &Times::default(), "a", young),
            Age::NotOlder(0)
        );
        assert_eq!(relay(true, (&exact, young), &lost, "a", young), Age::NotOlder(0));
    }

    #[test]
    fn a_rough_listing_names_minutes_or_days() {
        const NOW: u64 = 1_800_000_000;
        let midnight = NOW / 86_400 * 86_400;
        assert_eq!(grain_of(Some(midnight - 400 * 86_400), NOW), 86_400);
        assert_eq!(grain_of(Some(midnight + 10 * 86_400), NOW), 86_400);
        // Eine junge Datei von Mitternacht steht auf die Minute da; ein Tag Spielraum übersähe eine Änderung.
        assert_eq!(grain_of(Some(midnight), NOW), 60);
        assert_eq!(grain_of(Some(NOW - 400 * 86_400 - 60), NOW), 60);
        assert_eq!(grain_of(None, NOW), 60);
        assert_eq!(Times::default().grain(Some(midnight), NOW), 0);
    }

    #[tokio::test]
    async fn only_one_file_at_a_time_finds_out() {
        let times = Times::default();
        let first = times.first().await;
        assert!(first.is_some());
        assert!(
            tokio::time::timeout(std::time::Duration::from_millis(50), times.first())
                .await
                .is_err()
        );
        times.measured_there(false);
        drop(first);
        assert!(times.first().await.is_none());
    }
}
