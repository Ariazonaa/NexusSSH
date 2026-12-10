//! Der Datenstrom unter einer SSH-Verbindung, dem sich ansehen lässt, dass er zu Ende ist – auch solange ihn niemand liest.
//!
//! Solange der Benutzer über einen Host-Schlüssel entscheidet oder Fragen des Servers beantwortet, liest russh nicht: Es wartet
//! auf die Antwort. Legt der Server derweil auf, merkte es niemand, und die Frage stünde weiter da. [`Wire`] liest in dieser Zeit voraus, und
//! was dabei kommt, bekommt russh danach.

use std::collections::VecDeque;
use std::io;
use std::pin::Pin;
use std::sync::{Arc, Mutex, MutexGuard, PoisonError};
use std::task::{Context, Poll};

use tokio::io::{AsyncRead, AsyncWrite, ReadBuf};

/// So viel wird vorausgelesen. Mehr schickt vor der Antwort kein Server, der es ernst meint; tut es einer, bleibt sein Ende
/// unbemerkt, bis der Benutzer antwortet.
const MOST_AHEAD: usize = 64 * 1024;

struct Inner<S> {
    stream: S,
    ahead: VecDeque<u8>,
    ended: bool,
    /// Riss der Strom beim Vorauslesen ab, bekommt russh das einmal zu hören – nicht als sauberes Ende.
    torn: Option<io::ErrorKind>,
    /// russh wartet gerade auf Daten. Dann darf niemand sonst lesen: Er nähme ihm den Wecker weg.
    reading: bool,
}

pub(crate) struct Wire<S>(Arc<Mutex<Inner<S>>>);

/// Ob der Strom zu Ende ist. Nur für die Zeit, in der ihn niemand liest.
pub(crate) trait Ending: Send + Sync {
    fn poll_ended(&self, context: &mut Context<'_>) -> Poll<()>;
}

/// Wartet auf das Ende des Stroms.
pub(crate) async fn ended(wire: &dyn Ending) {
    std::future::poll_fn(|context| wire.poll_ended(context)).await;
}

impl<S> Wire<S> {
    pub(crate) fn new(stream: S) -> Self {
        Self(Arc::new(Mutex::new(Inner {
            stream,
            ahead: VecDeque::new(),
            ended: false,
            torn: None,
            reading: false,
        })))
    }

    fn inner(&self) -> MutexGuard<'_, Inner<S>> {
        self.0.lock().unwrap_or_else(PoisonError::into_inner)
    }
}

impl<S> Wire<S>
where
    S: AsyncRead + Unpin + Send + 'static,
{
    pub(crate) fn watch(&self) -> Arc<dyn Ending> {
        Arc::new(Self(Arc::clone(&self.0)))
    }
}

impl<S> Ending for Wire<S>
where
    S: AsyncRead + Unpin + Send,
{
    fn poll_ended(&self, context: &mut Context<'_>) -> Poll<()> {
        let inner = &mut *self.inner();
        debug_assert!(!inner.reading, "the wire was asked while russh reads");
        let mut bytes = [0; 4096];
        while !inner.ended {
            if inner.ahead.len() >= MOST_AHEAD {
                return Poll::Pending;
            }

            let mut buffer = ReadBuf::new(&mut bytes);
            match Pin::new(&mut inner.stream).poll_read(context, &mut buffer) {
                Poll::Pending => return Poll::Pending,
                Poll::Ready(Ok(())) if !buffer.filled().is_empty() => inner.ahead.extend(buffer.filled()),
                Poll::Ready(Ok(())) => inner.ended = true,
                Poll::Ready(Err(error)) => (inner.ended, inner.torn) = (true, Some(error.kind())),
            }
        }

        Poll::Ready(())
    }
}

impl<S> AsyncRead for Wire<S>
where
    S: AsyncRead + Unpin,
{
    fn poll_read(self: Pin<&mut Self>, context: &mut Context<'_>, buffer: &mut ReadBuf<'_>) -> Poll<io::Result<()>> {
        let inner = &mut *self.inner();
        if !inner.ahead.is_empty() {
            let (first, _) = inner.ahead.as_slices();
            let taken = first.len().min(buffer.remaining());
            buffer.put_slice(&first[..taken]);
            inner.ahead.drain(..taken);
            return Poll::Ready(Ok(()));
        }

        if inner.ended {
            return Poll::Ready(inner.torn.take().map_or(Ok(()), |kind| Err(kind.into())));
        }

        let read = Pin::new(&mut inner.stream).poll_read(context, buffer);
        inner.reading = read.is_pending();
        read
    }
}

impl<S> AsyncWrite for Wire<S>
where
    S: AsyncWrite + Unpin,
{
    fn poll_write(self: Pin<&mut Self>, context: &mut Context<'_>, bytes: &[u8]) -> Poll<io::Result<usize>> {
        Pin::new(&mut self.inner().stream).poll_write(context, bytes)
    }

    fn poll_flush(self: Pin<&mut Self>, context: &mut Context<'_>) -> Poll<io::Result<()>> {
        Pin::new(&mut self.inner().stream).poll_flush(context)
    }

    fn poll_shutdown(self: Pin<&mut Self>, context: &mut Context<'_>) -> Poll<io::Result<()>> {
        Pin::new(&mut self.inner().stream).poll_shutdown(context)
    }

    fn poll_write_vectored(
        self: Pin<&mut Self>,
        context: &mut Context<'_>,
        parts: &[io::IoSlice<'_>],
    ) -> Poll<io::Result<usize>> {
        Pin::new(&mut self.inner().stream).poll_write_vectored(context, parts)
    }

    fn is_write_vectored(&self) -> bool {
        self.inner().stream.is_write_vectored()
    }
}

#[cfg(test)]
mod tests {
    use std::time::Duration;

    use tokio::io::{AsyncReadExt, AsyncWriteExt, duplex};
    use tokio::time::timeout;

    use super::*;

    const MOMENT: Duration = Duration::from_millis(50);
    const LONG: Duration = Duration::from_secs(10);

    #[tokio::test]
    async fn what_comes_meanwhile_is_read_afterwards_in_order() {
        let (near, mut far) = duplex(1024 * 1024);
        let mut wire = Wire::new(near);
        let watch = wire.watch();
        far.write_all(b"one ").await.unwrap();
        assert!(timeout(MOMENT, ended(&*watch)).await.is_err());
        far.write_all(b"two ").await.unwrap();
        assert!(timeout(MOMENT, ended(&*watch)).await.is_err());
        far.write_all(b"three").await.unwrap();

        let mut read = [0; 13];
        timeout(LONG, wire.read_exact(&mut read)).await.unwrap().unwrap();
        assert_eq!(&read, b"one two three");
        wire.write_all(b"back").await.unwrap();
        let mut read = [0; 4];
        timeout(LONG, far.read_exact(&mut read)).await.unwrap().unwrap();
        assert_eq!(&read, b"back");
    }

    #[tokio::test]
    async fn the_end_is_noticed_while_nobody_reads_and_comes_after_what_came_before() {
        let (near, mut far) = duplex(1024);
        let mut wire = Wire::new(near);
        let watch = wire.watch();
        far.write_all(b"last words").await.unwrap();
        drop(far);
        timeout(MOMENT, ended(&*watch)).await.unwrap();
        timeout(MOMENT, ended(&*watch)).await.unwrap();

        let mut read = Vec::new();
        timeout(LONG, wire.read_to_end(&mut read)).await.unwrap().unwrap();
        assert_eq!(read, b"last words");
    }

    /// Ein Strom, der zuerst etwas schickt und dann abreißt.
    struct Torn(Option<&'static [u8]>);

    impl AsyncRead for Torn {
        fn poll_read(mut self: Pin<&mut Self>, _: &mut Context<'_>, buffer: &mut ReadBuf<'_>) -> Poll<io::Result<()>> {
            Poll::Ready(match self.0.take() {
                Some(bytes) => {
                    buffer.put_slice(bytes);
                    Ok(())
                }
                None => Err(io::ErrorKind::ConnectionReset.into()),
            })
        }
    }

    #[tokio::test]
    async fn a_connection_torn_meanwhile_is_torn_and_not_ended_cleanly() {
        let mut wire = Wire::new(Torn(Some(b"last")));
        let watch = wire.watch();
        timeout(MOMENT, ended(&*watch)).await.unwrap();

        let mut read = [0; 4];
        wire.read_exact(&mut read).await.unwrap();
        assert_eq!(&read, b"last");
        let mut more = [0; 1];
        assert_eq!(
            wire.read(&mut more).await.unwrap_err().kind(),
            io::ErrorKind::ConnectionReset
        );
        assert_eq!(wire.read(&mut more).await.unwrap(), 0);
    }

    /// Wer den Strom befragt, während russh liest, nähme ihm den Wecker weg.
    #[cfg(debug_assertions)]
    #[tokio::test]
    #[should_panic(expected = "while russh reads")]
    async fn asking_while_russh_reads_is_a_mistake() {
        let (near, _far) = duplex(1024);
        let mut wire = Wire::new(near);
        let watch = wire.watch();
        let mut read = [0; 1];
        assert!(timeout(MOMENT, wire.read(&mut read)).await.is_err());
        let _ = timeout(MOMENT, ended(&*watch)).await;
    }

    #[tokio::test]
    async fn a_server_that_floods_is_not_read_without_end() {
        let (near, mut far) = duplex(1024 * 1024);
        let mut wire = Wire::new(near);
        let watch = wire.watch();
        let sent: Vec<u8> = (0..300_000u32).map(|index| index as u8).collect();
        far.write_all(&sent).await.unwrap();
        assert!(timeout(MOMENT, ended(&*watch)).await.is_err());
        assert!(wire.inner().ahead.len() < MOST_AHEAD + 4096);

        drop(far);
        let mut read = Vec::new();
        timeout(LONG, wire.read_to_end(&mut read)).await.unwrap().unwrap();
        assert_eq!(read, sent);
    }
}
