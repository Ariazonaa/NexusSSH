//! Hält Dateien mitten im Inhalt an, damit ein Test zwei Transfers genau dort nebeneinander stellen kann, wo er will.

use std::path::Path;
use std::sync::{Arc, Mutex, MutexGuard};

use tokio::sync::Notify;

#[derive(Default)]
struct State {
    /// Ende des Pfads und die Stelle, ab der nichts mehr durchgeht.
    closed: Vec<(String, u64)>,
    /// Wer gerade davor steht.
    held: Vec<(String, u64)>,
}

/// Siehe [`crate::Options::gate`]. Angehalten wird nur der Kanal, über den die Datei geht.
#[derive(Clone, Default)]
pub struct Gate {
    state: Arc<Mutex<State>>,
    changed: Arc<Notify>,
}

impl Gate {
    fn state(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
    }

    /// Dateien, deren Pfad so endet (mit `/` getrennt), werden ab dieser Stelle nicht mehr gelesen und beschrieben – ab 0 nicht
    /// einmal geöffnet.
    pub fn close(&self, path: &str, at: u64) {
        self.state().closed.push((path.to_owned(), at));
    }

    /// Hebt die Sperre auf.
    pub fn open(&self, path: &str) {
        self.state().closed.retain(|(closed, _)| closed != path);
        self.changed.notify_waiters();
    }

    /// Ob jemand davor steht.
    pub fn holds(&self, path: &str) -> bool {
        self.held_at(path).is_some()
    }

    /// Bei welchem Offset jemand vor der Sperre steht.
    pub fn held_at(&self, path: &str) -> Option<u64> {
        self.state()
            .held
            .iter()
            .find_map(|(held, offset)| (held == path).then_some(*offset))
    }

    pub(crate) async fn pass(&self, path: &Path, offset: u64) {
        let path = path.to_string_lossy().replace(std::path::MAIN_SEPARATOR, "/");
        let mut holding: Option<String> = None;
        loop {
            let notified = self.changed.notified();
            tokio::pin!(notified);
            notified.as_mut().enable();
            {
                let mut state = self.state();
                if let Some(held) = holding.take()
                    && let Some(index) = state.held.iter().position(|(name, at)| *name == held && *at == offset)
                {
                    state.held.remove(index);
                }

                let closed = state
                    .closed
                    .iter()
                    .find(|(closed, at)| path.ends_with(closed.as_str()) && offset >= *at)
                    .map(|(closed, _)| closed.clone());
                let Some(closed) = closed else {
                    return;
                };
                state.held.push((closed.clone(), offset));
                holding = Some(closed);
            }

            notified.await;
        }
    }
}
