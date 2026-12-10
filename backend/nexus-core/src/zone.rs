//! In welcher Zeitzone ein FTP-Server auflistet (`LIST`). FTP sagt es nicht; `MDTM` nennt die Zeit einer einzelnen Datei in
//! UTC, und der Unterschied ist die Zone. Wer Zeiten erhält oder mit erhaltenen vergleicht, liest die Liste damit in UTC –
//! wie [`crate::shellfs::in_utc`] über Befehle, nur dass sich der Server hier nicht bitten lässt, sondern gefragt wird.
//!
//! Gefragt wird nicht je Datei: Eine Zone stellt die Uhr nur an wenigen Tagen im Jahr um. Liegt eine Datei zwischen zweien,
//! die nicht weiter als [`SPAN`] auseinanderliegen und um gleich viel neben UTC stehen, gilt das auch für sie. Ein Ordner
//! kostet so eine Handvoll Fragen, gleich wie viele Dateien er hat; mehr als eine je Datei nie.

use std::collections::{BTreeMap, VecDeque};
use std::sync::{Mutex, MutexGuard};

/// Zwischen zwei Dateien, die höchstens so weit auseinanderliegen, stellt keine Zone die Uhr um und wieder zurück
/// (Marokko liegt mit gut vier Wochen um den Ramadan am nächsten daran).
const SPAN: u64 = 28 * 86_400;

/// Jede Zone steht um ein Vielfaches davon neben UTC.
const STEP: i64 = 15 * 60;

/// Weiter als das liegt keine Zone neben UTC (es sind −12 bis +14 Stunden).
const FAR: i64 = 15 * 3_600;

/// Was eine Verbindung über die Zone der Listen weiß: zu einer Zeit aus der Liste, welche Dateien (als Prüfsumme ihres Pfads)
/// um wie viele Sekunden neben UTC lagen. Mehr als zwei je Zeit braucht es nie.
///
/// Eine einzelne Datei sagt nur etwas über sich selbst: Ändert sie sich zwischen der Liste und der Frage, kann der Unterschied
/// aussehen wie eine Zone. Für andere gilt erst, worin zwei übereinstimmen.
#[derive(Default)]
pub(crate) struct Zone(Mutex<BTreeMap<u64, Vec<(u64, i64)>>>);

impl Zone {
    fn known(&self) -> MutexGuard<'_, BTreeMap<u64, Vec<(u64, i64)>>> {
        self.0.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
    }

    /// Wie weit die Zeit `listed` neben UTC liegt, soweit es sich sagen lässt.
    fn offset(&self, path: &str, listed: u64) -> Option<i64> {
        let (known, file) = (self.known(), name_of(path));
        let agreed = |files: &[(u64, i64)]| {
            let first = files.first()?.1;
            files.iter().all(|(_, offset)| *offset == first).then_some(first)
        };
        let here = known.get(&listed);
        if let Some(files) = here {
            if let Some((_, offset)) = files.iter().find(|(other, _)| *other == file) {
                return Some(*offset);
            }

            let offset = agreed(files)?;
            if files.len() > 1 {
                return Some(offset);
            }
        }

        let (before, earlier) = known.range(..listed).next_back()?;
        let (after, later) = known.range(listed + 1..).next()?;
        let offset = agreed(earlier)?;
        let fits = agreed(later) == Some(offset) && here.is_none_or(|files| agreed(files) == Some(offset));
        (fits && after - before <= SPAN).then_some(offset)
    }

    /// Eine Datei, deren Zeit die Liste auf die Minute und der Server auf die Sekunde nannte. Liefert ihre Zeit in UTC – auf
    /// die Minute, wie die Liste sie nennt, damit Vergleiche mit ihr überall dasselbe ergeben.
    pub(crate) fn learn(&self, path: &str, listed: u64, exact: u64) -> u64 {
        let Some(offset) = apart(listed, exact) else {
            return exact;
        };
        let (mut known, file) = (self.known(), name_of(path));
        let files = known.entry(listed).or_default();
        files.retain(|(other, _)| *other != file);
        if files.len() < 2 {
            files.push((file, offset));
        }

        listed.saturating_add_signed(-offset)
    }

    /// Die Zeit `listed` in UTC, wenn es dafür keine Frage braucht.
    pub(crate) fn settled(&self, path: &str, listed: u64) -> Option<u64> {
        self.offset(path, listed)
            .map(|offset| listed.saturating_add_signed(-offset))
    }
}

fn name_of(path: &str) -> u64 {
    use std::hash::{DefaultHasher, Hash, Hasher};

    let mut hasher = DefaultHasher::new();
    path.hash(&mut hasher);
    hasher.finish()
}

/// Wie weit eine Liste neben UTC liegt, die `exact` auf die Minute als `listed` nennt. `None`: Das ist keine Zone – die Datei
/// hat sich dazwischen geändert, oder die Liste meint ein anderes Jahr.
fn apart(listed: u64, exact: u64) -> Option<i64> {
    // Die Liste lässt die Sekunden weg: Der Unterschied ist die Zone, weniger bis zu 59 Sekunden.
    let apart = i64::try_from(listed).ok()? - i64::try_from(exact).ok()? + 59;
    let offset = apart.div_euclid(STEP) * STEP;
    (apart - offset <= 59 && offset.abs() <= FAR).then_some(offset)
}

/// In welcher Reihenfolge `count` nach der Zeit geordnete Dateien am wenigsten Fragen kosten: erst die beiden äußeren, dann
/// immer die in der Mitte.
pub(crate) fn order(count: usize) -> Vec<usize> {
    let mut order: Vec<usize> = match count {
        0 => return Vec::new(),
        1 => return vec![0],
        _ => vec![0, count - 1],
    };
    let mut ranges = VecDeque::from([(0, count - 1)]);
    while let Some((from, to)) = ranges.pop_front() {
        if to - from < 2 {
            continue;
        }

        let middle = from + (to - from) / 2;
        order.push(middle);
        ranges.push_back((from, middle));
        ranges.push_back((middle, to));
    }

    order
}

#[cfg(test)]
mod tests {
    use super::*;

    const DAY: u64 = 86_400;
    /// 2026-10-25 01:00 UTC: Deutschland stellt die Uhr von +2 auf +1 Stunden.
    const SWITCH: u64 = 1_792_890_000;

    /// Wie ein deutscher Server `exact` auflistet.
    fn listed(exact: u64) -> u64 {
        (exact + if exact < SWITCH { 7_200 } else { 3_600 }) / 60 * 60
    }

    /// Liest diese Dateien in UTC; liefert sie und wie viele Fragen es kostete.
    fn read(files: &[u64], name: impl Fn(u64) -> u64) -> (Vec<u64>, usize) {
        let mut sorted: Vec<u64> = files.to_vec();
        sorted.sort_unstable();
        let (zone, mut asked) = (Zone::default(), 0);
        let mut read = vec![0; sorted.len()];
        for index in order(sorted.len()) {
            let (exact, path) = (sorted[index], index.to_string());
            read[index] = zone.settled(&path, name(exact)).unwrap_or_else(|| {
                asked += 1;
                zone.learn(&path, name(exact), exact)
            });
        }

        (read, asked)
    }

    #[test]
    fn every_file_is_taken_once_the_outer_ones_first() {
        assert_eq!(order(0), Vec::<usize>::new());
        assert_eq!(order(1), [0]);
        assert_eq!(order(5), [0, 4, 2, 1, 3]);
        for count in 0..40 {
            let mut all = order(count);
            all.sort_unstable();
            assert_eq!(all, (0..count).collect::<Vec<_>>());
        }
    }

    #[test]
    fn a_folder_costs_a_handful_of_questions_however_many_files_it_has() {
        // 500 Dateien aus einem halben Jahr, auf einem Server in UTC und einem in Indien (+5:30).
        let files: Vec<u64> = (0..500).map(|index| SWITCH + index * 31_103 + index % 60).collect();
        for offset in [0, 19_800] {
            let (read, asked) = read(&files, |exact| (exact + offset) / 60 * 60);
            for (exact, read) in files.iter().zip(read) {
                assert_eq!(read, exact / 60 * 60);
            }
            assert!((2..=17).contains(&asked), "{asked}");
        }

        // Alle aus derselben Viertelstunde: die beiden äußeren und je eine zweite aus deren Minute.
        let (_, asked) = read(&(0..500).map(|index| SWITCH + index).collect::<Vec<_>>(), |exact| {
            (exact + 3_600) / 60 * 60
        });
        assert_eq!(asked, 4);
    }

    #[test]
    fn the_day_the_clock_changes_is_found() {
        // Jede Stunde eine Datei, vier Monate um die Umstellung: Keine Zeit ist um eine Stunde daneben. Die doppelte
        // Stunde nennt die Liste zweimal gleich – deshalb steht keine Datei in ihr.
        let files: Vec<u64> = (0..2_880)
            .map(|hour| SWITCH - 60 * DAY + hour * 3_600 + 7)
            .filter(|exact| !(SWITCH - 3_600..SWITCH + 3_600).contains(exact))
            .collect();
        let (read, asked) = read(&files, listed);
        for (exact, read) in files.iter().zip(read) {
            assert_eq!(read, exact / 60 * 60);
        }
        assert!(asked <= 24, "{asked}");
    }

    #[test]
    fn what_is_no_zone_is_never_taken_for_one() {
        // Sekunden dazwischen: Die Datei ist inzwischen neuer.
        assert_eq!(apart(SWITCH, SWITCH + 61), None);
        assert_eq!(apart(SWITCH, SWITCH - 1), None);
        assert_eq!(apart(SWITCH, SWITCH + 365 * DAY), None);
        assert_eq!(apart(SWITCH, SWITCH + 16 * 3_600), None);
        assert_eq!(apart(SWITCH, SWITCH + 59), Some(0));
        assert_eq!(apart(SWITCH, SWITCH - 14 * 3_600), Some(14 * 3_600));
        assert_eq!(apart(SWITCH, SWITCH + 12 * 3_600), Some(-12 * 3_600));
        // Dann gilt für diese eine Datei, was der Server sagt, und gelernt ist nichts.
        let zone = Zone::default();
        assert_eq!(zone.learn("a", SWITCH, SWITCH + 61), SWITCH + 61);
        assert_eq!(zone.settled("a", SWITCH), None);
    }

    /// Eine Datei, die sich zwischen Liste und Frage geändert hat, kann aussehen wie eine Zone: Für eine andere gilt erst,
    /// worin zwei übereinstimmen.
    #[test]
    fn one_file_alone_says_nothing_about_another() {
        const EAST: u64 = 3_600;
        let zone = Zone::default();
        assert_eq!(zone.learn("a", SWITCH, SWITCH - EAST), SWITCH - EAST);
        assert_eq!(zone.settled("a", SWITCH), Some(SWITCH - EAST));
        // Nicht einmal in derselben Minute – und für die Minuten daneben reicht auch eine zweite von dort nicht.
        assert_eq!(zone.settled("b", SWITCH), None);
        zone.learn("a", SWITCH, SWITCH - EAST);
        assert_eq!(zone.settled("b", SWITCH), None);
        zone.learn("c", SWITCH, SWITCH - EAST + 10);
        assert_eq!(zone.settled("b", SWITCH), Some(SWITCH - EAST));
        assert_eq!(zone.settled("b", SWITCH + 60), None);
        assert_eq!(zone.settled("b", SWITCH - 60), None);

        // Zwei, die dazwischen liegen lassen: nur, wenn sie nah genug beieinander und gleich sind.
        zone.learn("d", SWITCH + SPAN + 60, SWITCH + SPAN + 60 - EAST);
        assert_eq!(zone.settled("b", SWITCH + 60), None);
        zone.learn("e", SWITCH + SPAN, SWITCH + SPAN - EAST);
        assert_eq!(zone.settled("b", SWITCH + 60), Some(SWITCH + 60 - EAST));
        // Widerspricht eine in der Mitte, gilt es um sie herum nicht mehr.
        zone.learn("f", SWITCH + 600, SWITCH + 600);
        assert_eq!(zone.settled("b", SWITCH + 60), None);
        assert_eq!(zone.settled("b", SWITCH + 600), None);
        assert_eq!(zone.settled("f", SWITCH + 600), Some(SWITCH + 600));

        // In der doppelten Stunde steht dieselbe Minute für zwei Zeiten.
        let zone = Zone::default();
        zone.learn("a", SWITCH, SWITCH - 3_600);
        zone.learn("b", SWITCH, SWITCH - 7_200);
        assert_eq!(zone.settled("c", SWITCH), None);
    }
}
