//! X11-Forwarding: Grafische Programme des Servers zeichnen auf dem X-Server dieses Rechners (VcXsrv, Xming,
//! unter Linux der eigene).
//!
//! Wie Agent Forwarding gilt es nur dem Ziel und nur mit Erlaubnis im Profil – wer auf dem Server Root ist,
//! erreicht über den Kanal den lokalen X-Server und könnte dort Tasten mitlesen. Dagegen hilft, was OpenSSH auch
//! tut: Der Server bekommt ein erfundenes Geheimnis (Cookie), das nur für diese Verbindung gilt. Jede Verbindung
//! eines Programms muss es vorzeigen ([`setup`]); erst dann wird sie zum lokalen X-Server durchgereicht – ohne das
//! Cookie, denn das kennt der X-Server nicht. Er muss Verbindungen von diesem Rechner selbst zulassen, was VcXsrv
//! und Xming von Haus aus tun.
//!
//! Unter Linux lauscht ein X-Server auf Unix-Sockets, auf TCP meist nicht ([`local_targets`]). Den abstrakten Namen kann
//! dort jeder Benutzer belegen: Bevor das Geheimnis des X-Servers hinübergeht, muss die Gegenstelle root oder dem
//! eigenen Benutzer gehören. Über TCP geht es dort nie, und TCP gibt es nur, wo gar kein Unix-Socket ist ([`reach`]).

use std::net::SocketAddr;
use std::time::Duration;

use rand::RngExt;
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt};
use tokio::net::TcpStream;

/// Der Name des Verfahrens, wie X11 ihn nennt.
pub(crate) const PROTOCOL: &str = "MIT-MAGIC-COOKIE-1";

/// Höhere Displays gibt es bei den X-Servern für Windows nicht; darüber begännen fremde Ports.
pub(crate) const MAX_DISPLAY: u16 = 63;

/// Wo der X-Server dieses Rechners zu finden ist.
#[derive(Clone, Debug, PartialEq, Eq)]
pub(crate) enum Server {
    /// Ein Display dieses Rechners (`:0`).
    Display(u16),
    /// Genau diese Adresse (`host:port`).
    Address(String),
}

impl std::fmt::Display for Server {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Display(display) => write!(formatter, "{}", tcp_address(*display)),
            Self::Address(address) => formatter.write_str(address),
        }
    }
}

/// Wo ein X-Server für ein Display lauschen kann.
#[derive(Clone, Debug, PartialEq, Eq)]
pub(crate) enum X11Target {
    /// Ein abstrakter Unix-Socket, ohne das führende Nullbyte.
    #[cfg(target_os = "linux")]
    Abstract(String),
    /// Ein Unix-Socket als Datei.
    #[cfg(target_os = "linux")]
    Path(std::path::PathBuf),
    /// Eine Adresse dieses Rechners.
    Tcp(SocketAddr),
}

/// Display `n` lauscht über TCP auf Port 6000 + `n`.
fn tcp_address(display: u16) -> SocketAddr {
    SocketAddr::from(([127, 0, 0, 1], 6000 + display))
}

/// Wo der X-Server dieses Rechners für ein Display gesucht wird, in dieser Reihenfolge: unter Linux der abstrakte
/// Unix-Socket, dann der als Datei; zuletzt (sonst allein) TCP.
pub(crate) fn local_targets(display: u16) -> Vec<X11Target> {
    #[cfg(target_os = "linux")]
    let sockets = {
        let path = format!("/tmp/.X11-unix/X{display}");
        vec![X11Target::Abstract(path.clone()), X11Target::Path(path.into())]
    };
    #[cfg(not(target_os = "linux"))]
    let sockets = Vec::new();

    sockets
        .into_iter()
        .chain([X11Target::Tcp(tcp_address(display))])
        .collect()
}

/// Eine Verbindung zum X-Server dieses Rechners, samt dem Geheimnis, das er von dessen Programmen verlangt.
struct Local {
    stream: Box<dyn Stream>,
    cookie: Option<Vec<u8>>,
}

trait Stream: AsyncRead + AsyncWrite + Unpin + Send {}

impl<T: AsyncRead + AsyncWrite + Unpin + Send> Stream for T {}

/// Was beim Verbinden mit einer Stelle herauskam.
enum Reached {
    Server(Local),
    /// Dort ist nichts.
    Absent,
    /// Dort ist etwas, aber kein X-Server, dem man trauen oder den man erreichen kann.
    #[cfg(target_os = "linux")]
    Blocked,
}

/// Wem die Gegenstelle eines Unix-Sockets gehören darf – im Betrieb [`own_or_root`].
type Trusted = fn(u32) -> bool;

/// Länger wird auf den X-Server nicht gewartet.
const CONNECT: Duration = Duration::from_secs(2);

/// Verbindet mit dem X-Server dieses Rechners. Unter Linux mit Frist: Was [`available`] zusagt und was die Verbindung
/// danach findet, entscheidet so dieselbe Stelle auf dieselbe Art.
async fn connect(server: &Server) -> Option<Local> {
    let connecting = async {
        match server {
            Server::Address(address) => connect_tcp(address).await,
            Server::Display(display) => reach(&local_targets(*display), *display, own_or_root).await,
        }
    };
    if cfg!(target_os = "linux") {
        tokio::time::timeout(CONNECT, connecting).await.ok().flatten()
    } else {
        connecting.await
    }
}

/// Verbindet mit der ersten dieser Stellen, an der ein X-Server zu erreichen ist. Zu TCP kommt es unter Linux nur, wenn es
/// gar keinen Unix-Socket gibt: Dort sieht niemand nach, wem die Gegenstelle gehört. Ein fremder, voller oder verwaister
/// Socket führte sonst um die Prüfung herum, und auch ohne Geheimnis sähe ein falscher X-Server Fenster und Tasten.
async fn reach(targets: &[X11Target], display: u16, trusted: Trusted) -> Option<Local> {
    #[cfg(not(target_os = "linux"))]
    let _ = (display, trusted);
    #[cfg_attr(not(target_os = "linux"), allow(unused_mut))]
    let mut blocked = false;
    for target in targets {
        let reached = match target {
            #[cfg(target_os = "linux")]
            X11Target::Abstract(_) | X11Target::Path(_) => unix::connect(target, display, trusted).await,
            X11Target::Tcp(_) if blocked => Reached::Absent,
            X11Target::Tcp(address) => match connect_tcp(&address.to_string()).await {
                Some(local) => Reached::Server(local),
                None => Reached::Absent,
            },
        };
        match reached {
            Reached::Server(local) => return Some(local),
            Reached::Absent => {}
            #[cfg(target_os = "linux")]
            Reached::Blocked => blocked = true,
        }
    }

    None
}

/// Root oder der eigene Benutzer.
fn own_or_root(owner: u32) -> bool {
    #[cfg(target_os = "linux")]
    {
        // SAFETY: liest nur die Kennung des Prozesses.
        unix::may_own(owner, unsafe { libc::geteuid() })
    }
    #[cfg(not(target_os = "linux"))]
    {
        let _ = owner;
        false
    }
}

async fn connect_tcp(address: &str) -> Option<Local> {
    let stream = TcpStream::connect(address).await.ok()?;
    let _ = stream.set_nodelay(true);
    Some(Local {
        stream: Box::new(stream),
        // Unter Linux geht das eigene Geheimnis nie über TCP: Den Port kann jeder Benutzer dieses Rechners belegen.
        cookie: if cfg!(target_os = "linux") {
            None
        } else {
            own_cookie(address)
        },
    })
}

#[cfg(target_os = "linux")]
mod unix {
    use std::ffi::OsString;
    use std::io::ErrorKind;
    use std::os::unix::ffi::OsStringExt;
    use std::path::PathBuf;
    use std::time::{Duration, Instant};

    use tokio::net::UnixStream;

    use super::{Local, Reached, Trusted, X11Target, authority, local_cookie_in};

    /// So lange darf ein überlasteter X-Server brauchen, bis er wieder eine Verbindung annimmt.
    const BUSY: Duration = Duration::from_millis(500);

    /// Verbindet mit einem Unix-Socket. Nur wenn er jemandem gehört, der es darf, ist dort ein X-Server.
    pub(super) async fn connect(target: &X11Target, display: u16, trusted: Trusted) -> Reached {
        let path = match target {
            // Ein Nullbyte vorn macht den Namen für tokio zu einem abstrakten.
            X11Target::Abstract(name) => PathBuf::from(OsString::from_vec([b"\0", name.as_bytes()].concat())),
            X11Target::Path(path) => path.clone(),
            X11Target::Tcp(_) => return Reached::Absent,
        };
        let deadline = Instant::now() + BUSY;
        let stream = loop {
            match UnixStream::connect(&path).await {
                Ok(stream) => break stream,
                Err(error) if error.kind() == ErrorKind::WouldBlock && Instant::now() < deadline => {
                    tokio::time::sleep(Duration::from_millis(50)).await;
                }
                Err(_) if absent(target) => return Reached::Absent,
                Err(_) => return Reached::Blocked,
            }
        };

        // Gefragt wird die Verbindung selbst, nicht die Datei: Über sie geht gleich das Geheimnis.
        match stream.peer_cred() {
            Ok(peer) if trusted(peer.uid()) => Reached::Server(Local {
                stream: Box::new(stream),
                cookie: authority().and_then(|bytes| local_cookie_in(&bytes, display, &host_name()?)),
            }),
            _ => Reached::Blocked,
        }
    }

    /// Ob es diesen Socket gar nicht gibt. Im Zweifel gibt es ihn. Was das Verbinden meldet, reicht dafür nicht: Ein Name,
    /// der belegt ist, an dem aber niemand lauscht, wird genauso abgelehnt wie einer, den es nicht gibt, und ein Link
    /// ins Leere ist ebenso „nicht gefunden“.
    fn absent(target: &X11Target) -> bool {
        match target {
            X11Target::Abstract(name) => std::fs::read("/proc/net/unix").is_ok_and(|table| !names(&table, name)),
            X11Target::Path(path) => {
                std::fs::symlink_metadata(path).is_err_and(|error| error.kind() == ErrorKind::NotFound)
            }
            X11Target::Tcp(_) => false,
        }
    }

    /// Ob die Liste der Unix-Sockets einen abstrakten Namen nennt: am Ende der Zeile, mit `@` davor. Namen fremder
    /// Programme stehen ungefiltert darin; sie können höchstens einen Socket vortäuschen.
    pub(super) fn names(table: &[u8], name: &str) -> bool {
        let entry = format!(" @{name}");
        table
            .split(|byte| *byte == b'\n')
            .any(|line| line.ends_with(entry.as_bytes()))
    }

    /// Wem die Gegenstelle gehören darf.
    pub(super) fn may_own(peer: u32, own: u32) -> bool {
        peer == 0 || peer == own
    }

    /// Der Name dieses Rechners, wie er in der Xauthority-Datei steht.
    fn host_name() -> Option<Vec<u8>> {
        let mut buffer = [0_u8; 256];
        // SAFETY: Der Puffer ist länger als angegeben, sein letztes Byte bleibt als Ende stehen.
        if unsafe { libc::gethostname(buffer.as_mut_ptr().cast(), buffer.len() - 1) } != 0 {
            return None;
        }

        let end = buffer.iter().position(|byte| *byte == 0)?;
        Some(buffer[..end].to_vec())
    }
}

const HEADER: usize = 12;

/// Länger als das ist der Anfang einer X11-Verbindung nie; mehr wird nicht abgewartet.
const MAX_SETUP: usize = 4096;

/// Das Geheimnis einer Verbindung: 16 zufällige Bytes.
pub(crate) type Cookie = [u8; 16];

pub(crate) fn new_cookie() -> Cookie {
    rand::rng().random()
}

/// Das Cookie, wie es in der Anfrage an den Server steht: als Hexadezimalzahl.
pub(crate) fn hex(cookie: &Cookie) -> String {
    cookie.iter().map(|byte| format!("{byte:02x}")).collect()
}

/// Was sich aus dem Anfang einer X11-Verbindung ergibt.
#[derive(Debug, PartialEq, Eq)]
pub(crate) enum Setup {
    /// Es fehlen noch Bytes.
    Incomplete,
    /// Kein gültiger Anfang, oder das Cookie stimmt nicht: Die Verbindung wird nicht durchgereicht.
    Refused,
    /// Das Cookie stimmt. `header` ist der Anfang, wie er an den lokalen X-Server geht (ohne Cookie), `consumed`
    /// die Zahl der Bytes, die er ersetzt.
    Accepted { header: [u8; HEADER], consumed: usize },
}

/// Prüft den Anfang einer X11-Verbindung: Reihenfolge der Bytes, Version, dann Name und Daten der Anmeldung,
/// beide auf vier Bytes aufgefüllt.
pub(crate) fn setup(bytes: &[u8], cookie: &Cookie) -> Setup {
    let Some(&order) = bytes.first() else {
        return Setup::Incomplete;
    };
    if !matches!(order, b'B' | b'l') {
        return Setup::Refused;
    }

    if bytes.len() < HEADER {
        return Setup::Incomplete;
    }

    let number = |at: usize| {
        let pair = [bytes[at], bytes[at + 1]];
        usize::from(if order == b'B' {
            u16::from_be_bytes(pair)
        } else {
            u16::from_le_bytes(pair)
        })
    };
    let padded = |length: usize| length.div_ceil(4) * 4;
    let (name, data) = (number(6), number(8));
    let consumed = HEADER + padded(name) + padded(data);
    if consumed > MAX_SETUP {
        return Setup::Refused;
    }

    if bytes.len() < consumed {
        return Setup::Incomplete;
    }

    let name_at = HEADER;
    let data_at = HEADER + padded(name);
    if &bytes[name_at..name_at + name] != PROTOCOL.as_bytes() || &bytes[data_at..data_at + data] != cookie {
        return Setup::Refused;
    }

    // Derselbe Anfang ohne Anmeldung: Längen null, nichts dahinter.
    let mut header = [0_u8; HEADER];
    header[..6].copy_from_slice(&bytes[..6]);
    Setup::Accepted { header, consumed }
}

/// Reicht eine X11-Verbindung des Servers an den lokalen X-Server durch – wenn sie das Cookie vorzeigt. Sonst
/// endet sie, ohne dass der X-Server von ihr erfährt.
pub(crate) async fn forward<S>(mut remote: S, server: &Server, cookie: Cookie)
where
    S: AsyncRead + AsyncWrite + Unpin,
{
    let mut begin = Vec::new();
    let mut buffer = [0_u8; 1024];
    let (header, consumed) = loop {
        match setup(&begin, &cookie) {
            Setup::Accepted { header, consumed } => break (header, consumed),
            Setup::Refused => return,
            Setup::Incomplete => match remote.read(&mut buffer).await {
                Ok(count) if count > 0 && begin.len() + count <= MAX_SETUP + buffer.len() => {
                    begin.extend_from_slice(&buffer[..count]);
                }
                _ => return,
            },
        }
    };

    let Some(Local {
        stream: mut local,
        cookie: own,
    }) = connect(server).await
    else {
        return;
    };
    // Verlangt der X-Server dieses Rechners selbst eine Anmeldung, bekommt er sein eigenes Geheimnis vorgelegt –
    // wie von jedem Programm, das hier läuft. Das des Servers hat er nie gesehen.
    let header = with_local_cookie(header, own.as_deref());
    if local.write_all(&header).await.is_err() || local.write_all(&begin[consumed..]).await.is_err() {
        return;
    }

    let _ = tokio::io::copy_bidirectional(&mut remote, &mut local).await;
}

// Der Anfang einer Verbindung für den lokalen X-Server: ohne Anmeldung, oder mit dessen eigenem Geheimnis.
fn with_local_cookie(header: [u8; HEADER], cookie: Option<&[u8]>) -> Vec<u8> {
    let mut bytes = header.to_vec();
    let Some(cookie) = cookie else {
        return bytes;
    };
    let pair = |value: usize| {
        let value = u16::try_from(value).unwrap_or(0);
        if header[0] == b'B' {
            value.to_be_bytes()
        } else {
            value.to_le_bytes()
        }
    };
    bytes[6..8].copy_from_slice(&pair(PROTOCOL.len()));
    bytes[8..10].copy_from_slice(&pair(cookie.len()));
    for part in [PROTOCOL.as_bytes(), cookie] {
        bytes.extend_from_slice(part);
        bytes.resize(bytes.len().div_ceil(4) * 4, 0);
    }

    bytes
}

/// Eine Xauthority-Datei ist klein; mehr wird nicht gelesen.
const MAX_AUTHORITY: u64 = 64 * 1024;

/// Länger ist ein Geheimnis nie; was mehr nennt, ist keine Xauthority-Datei.
const MAX_COOKIE: usize = 256;

/// Das Geheimnis, mit dem sich Programme dieses Rechners am X-Server unter `server` anmelden: aus der Datei, die
/// `XAUTHORITY` nennt, sonst `.Xauthority` im Ordner des Benutzers. `None`, wenn es keine gibt, sie das Display
/// nicht kennt oder `server` kein Display dieses Rechners ist – dann geht die Verbindung ohne Anmeldung hinüber,
/// wie bisher (VcXsrv und Xming lassen das von Haus aus zu). Das Geheimnis verlässt den Rechner nie: Es geht
/// allein an 127.0.0.1 (unter Linux auch dorthin nicht, nur an Unix-Sockets), und es steht in keinem Protokoll.
fn own_cookie(server: &str) -> Option<Vec<u8>> {
    let port: u16 = server.strip_prefix("127.0.0.1:")?.parse().ok()?;
    let display = port.checked_sub(6000).filter(|display| *display <= MAX_DISPLAY)?;
    cookie_in(&authority()?, display)
}

/// Die Xauthority-Datei des Benutzers: die, die `XAUTHORITY` nennt, sonst `.Xauthority` in seinem Ordner.
fn authority() -> Option<Vec<u8>> {
    use std::io::Read;

    let path = std::env::var_os("XAUTHORITY")
        .filter(|path| !path.is_empty())
        .map(std::path::PathBuf::from)
        .or_else(|| {
            let home = std::env::var_os(if cfg!(windows) { "USERPROFILE" } else { "HOME" })?;
            Some(std::path::PathBuf::from(home).join(".Xauthority"))
        })?;
    let file = std::fs::File::open(path).ok()?;
    if !file.metadata().ok()?.is_file() {
        return None;
    }

    let mut bytes = Vec::new();
    file.take(MAX_AUTHORITY).read_to_end(&mut bytes).ok()?;
    Some(bytes)
}

/// Arten von Adressen in einer Xauthority-Datei, die einen Rechner im Netz nennen (IPv4, IPv6).
const FAMILY_INTERNET: u16 = 0;
const FAMILY_INTERNET6: u16 = 6;

/// Ein Rechner, den der Eintrag mit seinem Namen nennt; gilt für dessen Unix-Sockets.
const FAMILY_LOCAL: u16 = 256;

/// Jeder Rechner: So schreibt es der X-Server eines Wayland-Desktops, damit ein neuer Name des Rechners nichts ändert.
const FAMILY_WILD: u16 = u16::MAX;

/// Sucht in einer Xauthority-Datei das Geheimnis für ein Display. Je Eintrag: Art der Adresse (zwei Bytes), dann
/// vier Felder mit je zwei Bytes Länge (höchstes zuerst) – Adresse, Nummer des Displays als Text, Name des
/// Verfahrens, Daten. Ein Eintrag mit der Nummer des Displays geht einem ohne Nummer (gilt für alle) vor. Von
/// der Adresse zählt nur, ob sie ein anderer Rechner im Netz ist – der Name dieses Rechners kann sich geändert
/// haben, gefragt wird ohnehin nur für ihn. Die Datei ist fremde Eingabe.
pub(crate) fn cookie_in(bytes: &[u8], display: u16) -> Option<Vec<u8>> {
    entry_for(bytes, display, |family, address| match (family, address) {
        // Ein Eintrag für eine Adresse im Netz gehört einem anderen Rechner (Hinweis von Codex).
        (FAMILY_INTERNET, [first, ..]) => address.len() == 4 && *first == 127,
        (FAMILY_INTERNET6, _) => address == std::net::Ipv6Addr::LOCALHOST.octets(),
        _ => true,
    })
}

/// Wie [`cookie_in`], für einen Unix-Socket dieses Rechners: Es gilt nur ein Eintrag mit der Familie „Local“ und
/// seinem Namen (`host`) – oder einer, der für jeden Rechner gilt. Ein Unix-Socket ist so genau zuzuordnen; der eines
/// anderen Rechners (ein Ordner im Netz als Zuhause) hat hier ein anderes Geheimnis.
#[cfg_attr(not(target_os = "linux"), allow(dead_code))]
pub(crate) fn local_cookie_in(bytes: &[u8], display: u16, host: &[u8]) -> Option<Vec<u8>> {
    entry_for(bytes, display, |family, address| match family {
        FAMILY_LOCAL => address == host,
        FAMILY_WILD => true,
        _ => false,
    })
}

// Der erste Eintrag für das Display, dessen Rechner `here` gelten lässt (Art der Adresse und Adresse).
fn entry_for(bytes: &[u8], display: u16, here: impl Fn(u16, &[u8]) -> bool) -> Option<Vec<u8>> {
    fn field<'a>(rest: &mut &'a [u8]) -> Option<&'a [u8]> {
        let length = usize::from(u16::from_be_bytes([*rest.first()?, *rest.get(1)?]));
        let field = rest.get(2..2 + length)?;
        *rest = &rest[2 + length..];
        Some(field)
    }

    let wanted = display.to_string();
    let mut any = None;
    let mut rest = bytes;
    while rest.len() >= 2 {
        let family = u16::from_be_bytes([rest[0], rest[1]]);
        rest = &rest[2..];
        // Ein abgeschnittener Eintrag am Ende: Was davor stand, gilt.
        let (Some(address), Some(number), Some(name), Some(data)) =
            (field(&mut rest), field(&mut rest), field(&mut rest), field(&mut rest))
        else {
            break;
        };
        if name != PROTOCOL.as_bytes() || data.is_empty() || data.len() > MAX_COOKIE {
            continue;
        }

        if !here(family, address) {
            continue;
        }

        if number == wanted.as_bytes() {
            return Some(data.to_vec());
        }

        if number.is_empty() && any.is_none() {
            any = Some(data.to_vec());
        }
    }

    any
}

/// Ob auf diesem Rechner ein X-Server lauscht – sonst wäre das Forwarding eine Zusage ohne Gegenstück.
pub(crate) async fn available(server: &Server) -> bool {
    matches!(tokio::time::timeout(CONNECT, connect(server)).await, Ok(Some(_)))
}

#[cfg(test)]
mod tests {
    use super::*;

    const COOKIE: Cookie = [0xA5; 16];

    fn begin(order: u8, name: &[u8], data: &[u8]) -> Vec<u8> {
        let pair = |value: usize| {
            let value = u16::try_from(value).unwrap();
            if order == b'B' {
                value.to_be_bytes()
            } else {
                value.to_le_bytes()
            }
        };
        let mut bytes = vec![order, 0];
        bytes.extend(pair(11));
        bytes.extend(pair(0));
        bytes.extend(pair(name.len()));
        bytes.extend(pair(data.len()));
        bytes.extend([0, 0]);
        for part in [name, data] {
            bytes.extend(part);
            bytes.resize(bytes.len().div_ceil(4) * 4, 0);
        }

        bytes
    }

    // Ein Eintrag einer Xauthority-Datei, wie `xauth` ihn schreibt.
    fn entry(address: &[u8], number: &str, name: &str, data: &[u8]) -> Vec<u8> {
        let mut bytes = vec![0x01, 0x00];
        for part in [address, number.as_bytes(), name.as_bytes(), data] {
            bytes.extend(u16::try_from(part.len()).unwrap().to_be_bytes());
            bytes.extend(part);
        }

        bytes
    }

    #[test]
    fn the_local_servers_own_cookie_comes_from_its_entry_in_the_authority_file() {
        let mut file = entry(b"pc", "1", PROTOCOL, &[1; 16]);
        file.extend(entry(b"pc", "0", "XDM-AUTHORIZATION-1", &[9; 16]));
        file.extend(entry(b"pc", "", PROTOCOL, &[7; 16]));
        file.extend(entry(b"pc", "0", PROTOCOL, &[2; 16]));

        assert_eq!(cookie_in(&file, 0), Some(vec![2; 16]));
        assert_eq!(cookie_in(&file, 1), Some(vec![1; 16]));
        // Kein eigener Eintrag: der ohne Nummer gilt für jedes Display.
        assert_eq!(cookie_in(&file, 5), Some(vec![7; 16]));
        assert_eq!(cookie_in(&file[..file.len() - 40], 5), Some(vec![7; 16]));

        // Ein Eintrag für einen anderen Rechner im Netz zählt nicht, einer für 127.0.0.1 schon.
        let mut net = vec![0, 0];
        net.extend(&entry(&[192, 0, 2, 1], "0", PROTOCOL, &[4; 16])[2..]);
        assert_eq!(cookie_in(&net, 0), None);
        let mut own = vec![0, 0];
        own.extend(&entry(&[127, 0, 0, 1], "0", PROTOCOL, &[5; 16])[2..]);
        assert_eq!(cookie_in(&own, 0), Some(vec![5; 16]));

        // Was keine solche Datei ist, nennt kein Geheimnis – und hält niemanden auf.
        assert_eq!(cookie_in(b"", 0), None);
        assert_eq!(cookie_in(&[0xFF; 300], 0), None);
        assert_eq!(cookie_in(&entry(b"pc", "0", PROTOCOL, &[]), 0), None);
        assert_eq!(cookie_in(&entry(b"pc", "0", PROTOCOL, &[3; MAX_COOKIE + 1]), 0), None);

        // Nur für ein Display dieses Rechners wird überhaupt nachgesehen.
        assert_eq!(own_cookie("192.0.2.1:6000"), None);
        assert_eq!(own_cookie("127.0.0.1:5999"), None);
        assert_eq!(own_cookie("127.0.0.1:7000"), None);
    }

    #[test]
    fn an_xauthority_entry_for_another_host_is_not_taken() {
        let of = |family: u16, address: &[u8], number: &str, data: &[u8]| {
            let mut bytes = family.to_be_bytes().to_vec();
            bytes.extend(&entry(address, number, PROTOCOL, data)[2..]);
            bytes
        };
        let cookie = |file: &[u8]| local_cookie_in(file, 0, b"pc");

        // Der Name entscheidet, nicht die Stelle in der Datei – ganz gleich, ob der andere das Display nennt.
        let mut file = of(FAMILY_LOCAL, b"other", "0", &[1; 16]);
        file.extend(of(FAMILY_LOCAL, b"pc.example", "0", &[2; 16]));
        file.extend(of(FAMILY_LOCAL, b"other", "", &[3; 16]));
        assert_eq!(cookie(&file), None);
        file.extend(of(FAMILY_LOCAL, b"pc", "1", &[4; 16]));
        assert_eq!(cookie(&file), None);
        file.extend(of(FAMILY_LOCAL, b"pc", "", &[5; 16]));
        assert_eq!(cookie(&file), Some(vec![5; 16]));
        file.extend(of(FAMILY_LOCAL, b"pc", "0", &[6; 16]));
        assert_eq!(cookie(&file), Some(vec![6; 16]));

        // Eine Adresse im Netz ist kein Unix-Socket, auch die eigene nicht.
        assert_eq!(cookie(&of(FAMILY_INTERNET, &[127, 0, 0, 1], "0", &[7; 16])), None);
        assert_eq!(cookie(&of(FAMILY_INTERNET6, &[0; 16], "0", &[7; 16])), None);
        // „Jeder Rechner“ ist kein anderer.
        assert_eq!(cookie(&of(FAMILY_WILD, b"", "0", &[8; 16])), Some(vec![8; 16]));

        // Ohne eigenen Namen gehört ihm kein Eintrag mit Namen, und was keine solche Datei ist, nennt nichts.
        assert_eq!(local_cookie_in(&file, 0, b""), None);
        assert_eq!(cookie(b""), None);
        assert_eq!(cookie(&[0xFF; 300]), None);
    }

    #[test]
    fn a_display_is_looked_for_at_its_unix_sockets_before_tcp() {
        let tcp = X11Target::Tcp(SocketAddr::from(([127, 0, 0, 1], 6003)));
        #[cfg(target_os = "linux")]
        assert_eq!(
            local_targets(3),
            [
                X11Target::Abstract("/tmp/.X11-unix/X3".to_owned()),
                X11Target::Path("/tmp/.X11-unix/X3".into()),
                tcp
            ]
        );
        #[cfg(not(target_os = "linux"))]
        assert_eq!(local_targets(3), [tcp]);

        assert_eq!(Server::Display(3).to_string(), "127.0.0.1:6003");
    }

    #[cfg(target_os = "linux")]
    #[test]
    fn the_list_of_sockets_names_an_abstract_one_only_by_its_whole_name() {
        let table = b"Num       RefCount Protocol Flags    Type St Inode Path\n\
            ffff0: 00000002 00000000 00010000 0001 01 1 @/tmp/.X11-unix/X1\n\
            ffff1: 00000002 00000000 00010000 0001 01 2 /tmp/.X11-unix/X2\n\
            ffff2: 00000003 00000000 00000000 0001 03 3\n\
            ffff3: 00000002 00000000 00010000 0001 01 4 @x@/tmp/.X11-unix/X3\n";
        let names = |display: u16| unix::names(table, &format!("/tmp/.X11-unix/X{display}"));
        assert!(names(1));
        // Eine Datei, ein anderer Name mit diesem Ende, der Anfang eines längeren: Das ist er alles nicht.
        assert!(!names(2) && !names(3) && !names(11) && !unix::names(table, "/tmp/.X11-unix/X"));
        assert!(!unix::names(b"", "/tmp/.X11-unix/X1"));
    }

    #[cfg(target_os = "linux")]
    #[test]
    fn only_root_and_the_own_user_may_own_the_other_end() {
        assert!(unix::may_own(1000, 1000));
        assert!(unix::may_own(0, 1000));
        assert!(!unix::may_own(1001, 1000));
        // Was der Kernel einer Gegenstelle aus einem fremden Namensraum gibt.
        assert!(!unix::may_own(65534, 1000));
        assert!(!unix::may_own(1000, 0));
    }

    /// Was zu TCP führt und was nicht: an Stellen, die nur der Test kennt, und mit einem TCP-Port, an dem er lauscht wie
    /// jemand, der auf die Verbindung wartet.
    #[cfg(target_os = "linux")]
    mod sockets_before_tcp {
        use std::os::fd::{AsRawFd, FromRawFd, OwnedFd};
        use std::os::linux::net::SocketAddrExt;
        use std::os::unix::net::{SocketAddr as UnixAddr, UnixDatagram, UnixListener};
        use std::path::PathBuf;
        use std::sync::atomic::{AtomicU32, Ordering};

        use super::super::*;

        const EVERYONE: Trusted = |_| true;
        const NOBODY: Trusted = |_| false;

        struct Place {
            name: String,
            directory: PathBuf,
            tcp: std::net::TcpListener,
        }

        impl Place {
            fn new() -> Self {
                static COUNTER: AtomicU32 = AtomicU32::new(0);
                let name = format!(
                    "{}/nexus-x11-{}-{}",
                    std::env::temp_dir().display(),
                    std::process::id(),
                    COUNTER.fetch_add(1, Ordering::Relaxed)
                );
                let directory = PathBuf::from(&name);
                std::fs::create_dir(&directory).unwrap();
                let tcp = std::net::TcpListener::bind(("127.0.0.1", 0)).unwrap();
                tcp.set_nonblocking(true).unwrap();
                Self { name, directory, tcp }
            }

            fn file(&self) -> PathBuf {
                self.directory.join("X0")
            }

            fn address(&self) -> UnixAddr {
                UnixAddr::from_abstract_name(&self.name).unwrap()
            }

            async fn reach(&self, trusted: Trusted) -> Option<Local> {
                let targets = [
                    X11Target::Abstract(self.name.clone()),
                    X11Target::Path(self.file()),
                    X11Target::Tcp(self.tcp.local_addr().unwrap()),
                ];
                reach(&targets, 0, trusted).await
            }

            async fn assert_dead_end(&self, what: &str, trusted: Trusted) {
                assert!(self.reach(trusted).await.is_none(), "{what}");
                assert!(self.tcp.accept().is_err(), "{what}: connected over TCP");
            }
        }

        impl Drop for Place {
            fn drop(&mut self) {
                let _ = std::fs::remove_dir_all(&self.directory);
            }
        }

        async fn fill(socket: &UnixListener, path: &str) -> Vec<tokio::net::UnixStream> {
            // SAFETY: ein lauschender Socket des Tests; ändert nur, wie viele Verbindungen auf ihn warten dürfen.
            assert_eq!(unsafe { libc::listen(socket.as_raw_fd(), 0) }, 0);
            let mut waiting = Vec::new();
            while let Ok(stream) = tokio::net::UnixStream::connect(path).await {
                waiting.push(stream);
                assert!(waiting.len() < 100, "the socket never fills up");
            }

            waiting
        }

        #[tokio::test]
        async fn a_socket_of_someone_else_does_not_lead_to_tcp() {
            let place = Place::new();
            let socket = UnixListener::bind_addr(&place.address()).unwrap();
            place.assert_dead_end("abstract", NOBODY).await;
            // Gehört sie jemandem, der es darf, ist es dieselbe Stelle, an der der X-Server ist.
            assert!(place.reach(EVERYONE).await.is_some());
            drop(socket);

            let place = Place::new();
            let _socket = UnixListener::bind(place.file()).unwrap();
            place.assert_dead_end("file", NOBODY).await;
            assert!(place.reach(EVERYONE).await.is_some());
            assert!(place.tcp.accept().is_err());
        }

        #[tokio::test]
        async fn a_full_socket_does_not_lead_to_tcp() {
            let place = Place::new();
            let socket = UnixListener::bind_addr(&place.address()).unwrap();
            let waiting = fill(&socket, &format!("\0{}", place.name)).await;
            place.assert_dead_end("abstract", EVERYONE).await;
            // Ist wieder Platz, ist der X-Server zu erreichen.
            let _first = socket.accept().unwrap();
            assert!(place.reach(EVERYONE).await.is_some());
            drop(waiting);

            let place = Place::new();
            let socket = UnixListener::bind(place.file()).unwrap();
            let _waiting = fill(&socket, place.file().to_str().unwrap()).await;
            place.assert_dead_end("file", EVERYONE).await;
        }

        #[tokio::test]
        async fn a_stale_file_does_not_lead_to_tcp() {
            // Der X-Server ist fort, seine Datei nicht.
            let place = Place::new();
            drop(UnixListener::bind(place.file()).unwrap());
            place.assert_dead_end("stale socket", EVERYONE).await;

            let place = Place::new();
            std::fs::write(place.file(), b"").unwrap();
            place.assert_dead_end("no socket", EVERYONE).await;

            let place = Place::new();
            std::os::unix::fs::symlink("nowhere", place.file()).unwrap();
            place.assert_dead_end("dangling link", EVERYONE).await;
        }

        #[tokio::test]
        async fn an_abstract_name_nobody_listens_on_does_not_lead_to_tcp() {
            // Eine andere Art Socket.
            let place = Place::new();
            let socket = UnixDatagram::bind_addr(&place.address()).unwrap();
            place.assert_dead_end("datagram", EVERYONE).await;
            drop(socket);

            // Belegt, ohne zu lauschen: Für das Verbinden sieht das aus wie ein Name, den es nicht gibt.
            let place = Place::new();
            // SAFETY: legt einen Socket an und belegt einen Namen, beides gehört nur dem Test; Längen wie übergeben.
            let _socket = unsafe {
                let socket =
                    OwnedFd::from_raw_fd(libc::socket(libc::AF_UNIX, libc::SOCK_STREAM | libc::SOCK_CLOEXEC, 0));
                let mut address: libc::sockaddr_un = std::mem::zeroed();
                address.sun_family = libc::AF_UNIX as libc::sa_family_t;
                for (to, from) in address.sun_path[1..].iter_mut().zip(place.name.bytes()) {
                    *to = from as libc::c_char;
                }
                let length = std::mem::offset_of!(libc::sockaddr_un, sun_path) + 1 + place.name.len();
                assert_eq!(
                    libc::bind(
                        socket.as_raw_fd(),
                        (&raw const address).cast(),
                        length as libc::socklen_t
                    ),
                    0
                );
                socket
            };
            place.assert_dead_end("bound only", EVERYONE).await;
        }

        #[tokio::test]
        async fn without_any_socket_the_server_is_reached_over_tcp_and_gets_no_cookie() {
            let place = Place::new();
            let local = place.reach(NOBODY).await.expect("reached over TCP");
            assert_eq!(local.cookie, None);
            assert!(place.tcp.accept().is_ok());
        }

        /// Die Zusage an den Server (`available`) und die Verbindung danach urteilen gleich.
        #[tokio::test]
        async fn available_says_what_the_connection_finds() {
            async fn both(server: &Server) -> bool {
                let available = available(server).await;
                assert_eq!(connect(server).await.is_some(), available, "{server}");
                available
            }

            let (display, tcp) = (58..=MAX_DISPLAY)
                .find_map(|display| Some((display, std::net::TcpListener::bind(tcp_address(display)).ok()?)))
                .expect("a free display");
            let server = Server::Display(display);
            let name = format!("/tmp/.X11-unix/X{display}");
            assert!(both(&server).await, "no socket, TCP answers");

            let socket = UnixListener::bind_addr(&UnixAddr::from_abstract_name(&name).unwrap()).unwrap();
            assert!(both(&server).await, "the socket answers");
            let waiting = fill(&socket, &format!("\0{name}")).await;
            assert!(!both(&server).await, "the socket is full");
            drop((socket, waiting));

            // Wer über TCP nicht antwortet, hält auch die Verbindung nicht länger auf als die Zusage.
            // SAFETY: ein lauschender Socket des Tests; ändert nur, wie viele Verbindungen auf ihn warten dürfen.
            assert_eq!(unsafe { libc::listen(tcp.as_raw_fd(), 0) }, 0);
            let mut waiting = Vec::new();
            let patience = Duration::from_millis(300);
            while let Ok(Ok(stream)) = tokio::time::timeout(patience, TcpStream::connect(tcp_address(display))).await {
                waiting.push(stream);
                assert!(waiting.len() < 100, "the port never fills up");
            }

            let silent = tokio::time::timeout(Duration::from_secs(8), both(&server)).await;
            assert_eq!(silent, Ok(false), "TCP is silent");
            drop((tcp, waiting));
            assert!(!both(&server).await, "nothing answers");
        }
    }

    #[test]
    fn the_local_server_gets_its_own_cookie_in_the_byte_order_of_the_program() {
        for order in *b"Bl" {
            let Setup::Accepted { header, .. } = setup(&begin(order, PROTOCOL.as_bytes(), &COOKIE), &COOKIE) else {
                panic!("not accepted");
            };

            // Ohne eigenes Geheimnis bleibt der Anfang, wie er war: ohne Anmeldung.
            assert_eq!(with_local_cookie(header, None), header.to_vec());

            // Mit ihm ist er, was ein Programm dieses Rechners schickte – das Geheimnis des Servers steht nicht darin.
            let own = [0x3C; 16];
            let sent = with_local_cookie(header, Some(&own));
            assert_eq!(sent, begin(order, PROTOCOL.as_bytes(), &own));
            assert!(!sent.windows(COOKIE.len()).any(|window| window == COOKIE));
        }
    }

    #[test]
    fn a_connection_with_the_cookie_is_passed_on_without_it() {
        for order in *b"Bl" {
            let mut bytes = begin(order, PROTOCOL.as_bytes(), &COOKIE);
            let consumed = bytes.len();
            bytes.extend(b"first request");

            let Setup::Accepted {
                header,
                consumed: taken,
            } = setup(&bytes, &COOKIE)
            else {
                panic!("not accepted");
            };

            // Reihenfolge und Version bleiben, die Längen der Anmeldung sind null.
            assert_eq!(taken, consumed);
            assert_eq!(header[..6], bytes[..6]);
            assert_eq!(header[6..], [0; 6]);
            assert_eq!(&bytes[taken..], b"first request");
        }
    }

    #[test]
    fn anything_else_is_refused_and_a_partial_beginning_waits() {
        let good = begin(b'l', PROTOCOL.as_bytes(), &COOKIE);
        for cut in 0..good.len() {
            assert_eq!(setup(&good[..cut], &COOKIE), Setup::Incomplete, "{cut}");
        }

        assert_eq!(
            setup(&begin(b'l', PROTOCOL.as_bytes(), &[0x5A; 16]), &COOKIE),
            Setup::Refused
        );
        assert_eq!(
            setup(&begin(b'l', PROTOCOL.as_bytes(), &COOKIE[..15]), &COOKIE),
            Setup::Refused
        );
        assert_eq!(setup(&begin(b'l', b"", b""), &COOKIE), Setup::Refused);
        assert_eq!(
            setup(&begin(b'B', b"XDM-AUTHORIZATION-1", &COOKIE), &COOKIE),
            Setup::Refused
        );
        assert_eq!(setup(b"GET / HTTP/1.1\r\n", &COOKIE), Setup::Refused);

        // Eine Länge, die niemand braucht, wird nicht erst abgewartet.
        let mut huge = begin(b'l', PROTOCOL.as_bytes(), &COOKIE);
        huge[8..10].copy_from_slice(&u16::MAX.to_le_bytes());
        assert_eq!(setup(&huge, &COOKIE), Setup::Refused);
    }

    #[test]
    fn every_connection_gets_its_own_cookie() {
        let (first, second) = (new_cookie(), new_cookie());

        assert_ne!(first, second);
        assert_eq!(hex(&[0x0f; 16]), "0f".repeat(16));
        assert_eq!(hex(&first).len(), 32);
    }
}
