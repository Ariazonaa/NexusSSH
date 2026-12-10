//! X11-Forwarding: Der Testserver spielt ein grafisches Programm (Befehl `x11` seiner Shell), der Test den
//! X-Server dieses Rechners.

mod common;

use std::io::{Read, Write};
use std::net::TcpListener;
use std::sync::mpsc;
use std::time::Duration;

use common::{Fixture, with_password};
use serde_json::json;

fn connect(fixture: &Fixture, profile: &str) {
    fixture.open(1, profile);
    fixture.trust_host_key();
    let secret = fixture.recorder.event("prompt.secret");
    fixture.answer(&secret, json!({ "values": ["geheim"] }));
    fixture
        .recorder
        .find("verbunden", |event| event["state"] == "connected");
    fixture.recorder.output(1, "$ ");
}

/// Der X-Server des Tests: nimmt Verbindungen an und meldet, was jede zuerst schickt. Wer etwas schickt, bekommt
/// eine Begrüßung zurück. (Ob dort jemand lauscht, prüft der Kern mit einer Verbindung, die nichts schickt.)
fn serve(listener: &TcpListener) -> mpsc::Receiver<Vec<u8>> {
    let listener = listener.try_clone().unwrap();
    let (seen, received) = mpsc::channel();
    std::thread::spawn(move || {
        for stream in listener.incoming() {
            let Ok(mut stream) = stream else { break };
            let _ = stream.set_read_timeout(Some(Duration::from_secs(5)));
            // Der Anfang (12 Bytes) und der Gruß des Programms können in zwei Stücken kommen. Erst alles lesen,
            // dann antworten: Wer mit ungelesenen Daten schließt, reißt die Verbindung ab, statt sie zu beenden.
            let mut bytes = Vec::new();
            let mut buffer = [0_u8; 256];
            while bytes.len() < 12 + b"hello from the server".len() {
                match stream.read(&mut buffer) {
                    Ok(count) if count > 0 => bytes.extend_from_slice(&buffer[..count]),
                    _ => break,
                }
            }

            if !bytes.is_empty() {
                let _ = stream.write_all(b"welcome to display 0");
                let _ = stream.shutdown(std::net::Shutdown::Write);
            }

            if seen.send(bytes).is_err() {
                break;
            }
        }
    });
    received
}

/// Die erste Verbindung, die etwas geschickt hat – oder `None`, wenn innerhalb der Frist keine kam.
fn first_with_data(received: &mpsc::Receiver<Vec<u8>>, within: Duration) -> Option<Vec<u8>> {
    loop {
        match received.recv_timeout(within) {
            Ok(bytes) if bytes.is_empty() => {}
            Ok(bytes) => return Some(bytes),
            Err(_) => return None,
        }
    }
}

#[test]
fn a_program_on_the_server_reaches_the_local_x_server_without_the_secret() {
    let fixture = Fixture::new(with_password());
    let display = serve(&fixture.x_server);
    let profile = fixture.profile(json!({ "forward_x11": true }));
    connect(&fixture, &profile);

    assert!(fixture.core.write(1, b"x11\r"));
    let answer = fixture.recorder.output(1, "\r\n$ ");
    assert!(
        answer.contains("x11: welcome to display 0"),
        "{answer:?} {:?}",
        fixture.recorder.all("core.warning")
    );

    // Der X-Server sieht den Anfang ohne Anmeldung – das Geheimnis galt nur der Strecke zum Server – und danach,
    // was das Programm geschickt hat.
    let bytes = first_with_data(&display, Duration::from_secs(5)).expect("the X server saw a connection");
    assert_eq!(bytes[..12], [b'l', 0, 11, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
    assert_eq!(&bytes[12..], b"hello from the server");
    assert!(!fixture.recorder.saw("core.warning"));
}

#[test]
fn a_connection_with_the_wrong_secret_never_reaches_the_x_server() {
    let fixture = Fixture::new(with_password());
    let display = serve(&fixture.x_server);
    let profile = fixture.profile(json!({ "forward_x11": true }));
    connect(&fixture, &profile);

    assert!(fixture.core.write(1, b"x11 wrong\r"));
    assert!(fixture.recorder.output(1, "\r\n$ ").contains("x11: closed"));

    assert_eq!(first_with_data(&display, Duration::from_millis(500)), None);
}

#[test]
fn without_permission_in_the_profile_the_server_cannot_open_x11_connections() {
    // Der Server versucht es ungefragt – das Profil erlaubt es nicht, also lehnt der Kern den Kanal ab.
    let fixture = Fixture::new(with_password());
    let display = serve(&fixture.x_server);
    let profile = fixture.profile(json!({}));
    connect(&fixture, &profile);

    assert!(fixture.core.write(1, b"x11\r"));
    assert!(fixture.recorder.output(1, "\r\n$ ").contains("x11: refused"));

    assert_eq!(first_with_data(&display, Duration::from_millis(500)), None);
}

#[test]
fn forwarding_without_an_x_server_warns_and_still_connects() {
    let mut fixture = Fixture::new(with_password());

    // Dort, wo der Kern den X-Server sucht, lauscht niemand mehr.
    drop(std::mem::replace(
        &mut fixture.x_server,
        TcpListener::bind(("127.0.0.1", 0)).unwrap(),
    ));
    let profile = fixture.profile(json!({ "forward_x11": true }));
    connect(&fixture, &profile);

    let warning = fixture
        .recorder
        .find("Warnung", |event| event["event"] == "core.warning");
    assert_eq!(warning["code"], "x11_unavailable", "{warning}");
    assert!(fixture.core.write(1, b"echo still here\r"));
    fixture.recorder.output(1, "still here");
}

fn variable(name: &str) -> Option<String> {
    std::env::var(name).ok().filter(|value| !value.is_empty())
}

/// X11-Forwarding mit echten Gegenstellen: ein OpenSSH-Server mit `xauth`, echte Programme dort (`xdpyinfo`,
/// `xclock`) und ein echter X-Server, zu dem der Kern ihre Verbindungen durchreicht. Läuft nur, wenn die Umgebung
/// beides nennt: `NEXUS_REAL_HOST`, `NEXUS_REAL_USER`, `NEXUS_REAL_KEY`, `NEXUS_REAL_FINGERPRINT` (wie in
/// `tests/sftp.rs`) und `NEXUS_REAL_XSERVER` – die Adresse des X-Servers (`127.0.0.1:6000` für VcXsrv oder Xming
/// mit Display 0). Er muss Verbindungen von diesem Rechner ohne Anmeldung annehmen.
#[test]
fn real_programs_draw_on_a_real_x_server_through_a_real_sshd() {
    let (Some(host), Some(user), Some(key), Some(fingerprint), Some(x_server)) = (
        variable("NEXUS_REAL_HOST"),
        variable("NEXUS_REAL_USER"),
        variable("NEXUS_REAL_KEY"),
        variable("NEXUS_REAL_FINGERPRINT"),
        variable("NEXUS_REAL_XSERVER"),
    ) else {
        return;
    };

    // Der Kern sucht den X-Server an der Adresse des Gerüsts; von dort geht jede Verbindung weiter zum echten.
    let fixture = Fixture::new(with_password());
    let listener = fixture.x_server.try_clone().unwrap();
    std::thread::spawn(move || {
        for incoming in listener.incoming() {
            let (Ok(near), Ok(far)) = (incoming, std::net::TcpStream::connect(&x_server)) else {
                continue;
            };
            let (mut near_in, mut far_out) = (near.try_clone().unwrap(), far.try_clone().unwrap());
            let (mut far_in, mut near_out) = (far, near);
            std::thread::spawn(move || {
                let _ = std::io::copy(&mut near_in, &mut far_out);
                let _ = far_out.shutdown(std::net::Shutdown::Write);
            });
            std::thread::spawn(move || {
                let _ = std::io::copy(&mut far_in, &mut near_out);
                let _ = near_out.shutdown(std::net::Shutdown::Write);
            });
        }
    });

    let profile = fixture.profile(json!({
        "host": host, "port": 22, "user": user, "key_path": key, "use_agent": false, "forward_x11": true,
    }));
    fixture.open(1, &profile);
    let prompt = fixture.recorder.event("prompt.host_key");
    assert_eq!(prompt["fingerprint"], fingerprint.as_str(), "{prompt}");
    fixture.answer(&prompt, json!({ "accept": true }));
    fixture
        .recorder
        .find("verbunden", |event| event["state"] == "connected");
    assert!(
        !fixture.recorder.saw("core.warning"),
        "{:?}",
        fixture.recorder.all("core.warning")
    );

    // Die Rechnung im Befehl steht so nicht in seinem Echo: Was auf „-42“ endet, ist die Antwort.
    let typed = b"echo \"display=[$DISPLAY]\"; xdpyinfo >/dev/null 2>&1 && echo X11-OK-$((40+2)) || echo X11-FAILED-$((40+2))\r";
    assert!(fixture.core.write(1, typed));
    let answer = fixture.recorder.output(1, "-42");
    assert!(answer.contains("X11-OK-42"), "{answer}");
    // sshd legt das Display hinter seinem eigenen Versatz an (X11DisplayOffset, üblich 10).
    assert!(answer.contains("display=[localhost:1"), "{answer}");

    // Ein Programm mit Fenster: Es steht danach im Baum des X-Servers – gefragt wird wieder über das Forwarding.
    let typed =
        b"xclock & sleep 2; echo WINDOWS-$(xwininfo -root -tree 2>/dev/null | grep -c xclock)-$((40+3)); kill %1\r";
    assert!(fixture.core.write(1, typed));
    let answer = fixture.recorder.output(1, "-43");
    assert!(
        !answer.contains("WINDOWS-0-43") && answer.contains("WINDOWS-"),
        "{answer}"
    );
}

#[test]
fn a_jump_host_never_gets_x11() {
    // Wie beim Agenten: Sprung-Server und Ziel sind derselbe Testserver, der ungefragt eine X11-Verbindung öffnet.
    // Erlaubt ist das Forwarding nur im Profil des Sprung-Servers – für die Verbindung dorthin gilt es trotzdem
    // nicht, weil sie hier nur als Sprung dient; das Ziel hat keine Erlaubnis.
    let fixture = Fixture::new(nexus_testserver::Options {
        authorized_keys: common::authorized(),
        forwarding: true,
        ..nexus_testserver::Options::default()
    });
    fixture.start_agent(&[common::user_key()]);
    let display = serve(&fixture.x_server);
    let bastion = fixture.profile(json!({ "name": "bastion", "use_agent": true, "forward_x11": true }));
    let target = fixture.profile(json!({ "name": "target", "use_agent": true, "jump": bastion }));

    fixture.ok(json!({ "op": "session.open", "session": 1, "profile_id": target, "cols": 80, "rows": 24 }));
    fixture.trust_host_key();
    fixture
        .recorder
        .find("verbunden", |event| event["state"] == "connected");
    fixture.recorder.output(1, "$ ");

    assert!(fixture.core.write(1, b"x11\r"));
    assert!(fixture.recorder.output(1, "\r\n$ ").contains("x11: refused"));
    assert_eq!(first_with_data(&display, Duration::from_millis(500)), None);
}

#[test]
fn the_display_of_the_local_x_server_can_be_set() {
    // Wo niemand lauscht, gibt es kein Forwarding – und die Warnung nennt die Adresse, die aus dem Display wird.
    let fixture = Fixture::new(with_password());
    fixture.ok(json!({ "op": "x11.display", "display": 57 }));
    let profile = fixture.profile(json!({ "forward_x11": true }));
    fixture.open(1, &profile);
    fixture.trust_host_key();
    let secret = fixture.recorder.event("prompt.secret");
    fixture.answer(&secret, json!({ "values": ["geheim"] }));
    let warning = fixture
        .recorder
        .find("Warnung", |event| event["event"] == "core.warning");
    assert_eq!(warning["code"], "x11_unavailable", "{warning}");
    assert!(
        warning["message"].as_str().unwrap().ends_with("127.0.0.1:6057"),
        "{warning}"
    );

    // Mehr als 63 Displays gibt es nicht.
    let refused = fixture.request(json!({ "op": "x11.display", "display": 64 }));
    assert_eq!(refused["ok"], false, "{refused}");
}

/// Unter Linux lauscht ein X-Server auf Unix-Sockets – abstrakt (`@/tmp/.X11-unix/X0`) und als Datei –, auf TCP
/// meist gar nicht.
#[cfg(target_os = "linux")]
mod unix_sockets {
    use std::os::linux::net::SocketAddrExt;
    use std::os::unix::net::{SocketAddr, UnixListener};
    use std::path::{Path, PathBuf};

    use super::*;

    const OWN: [u8; 16] = [0x3C; 16];
    const GREETING: &[u8] = b"hello from the server";

    /// Was ein Programm dieses Rechners schickte: der Anfang mit dem Geheimnis des X-Servers hier, dann der Gruß.
    fn sent_with(cookie: Option<&[u8; 16]>) -> Vec<u8> {
        let mut bytes = vec![b'l', 0, 11, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        if let Some(cookie) = cookie {
            (bytes[6], bytes[8]) = (18, 16);
            bytes.extend(b"MIT-MAGIC-COOKIE-1\0\0");
            bytes.extend(cookie);
        }

        bytes.extend(GREETING);
        bytes
    }

    fn listen_abstract(display: u16) -> std::io::Result<UnixListener> {
        let name = format!("/tmp/.X11-unix/X{display}");
        UnixListener::bind_addr(&SocketAddr::from_abstract_name(name).unwrap())
    }

    /// Ein X-Server an einem Unix-Socket: meldet, was jede Verbindung schickt, die etwas schickt.
    fn serve(listener: UnixListener) -> mpsc::Receiver<Vec<u8>> {
        let (seen, received) = mpsc::channel();
        std::thread::spawn(move || {
            for stream in listener.incoming() {
                let Ok(mut stream) = stream else { break };
                let _ = stream.set_read_timeout(Some(Duration::from_secs(5)));
                let mut bytes = Vec::new();
                let mut buffer = [0_u8; 256];
                while !bytes.ends_with(GREETING) {
                    match stream.read(&mut buffer) {
                        Ok(count) if count > 0 => bytes.extend_from_slice(&buffer[..count]),
                        _ => break,
                    }
                }

                if !bytes.is_empty() {
                    let _ = stream.write_all(b"welcome to the socket");
                    let _ = stream.shutdown(std::net::Shutdown::Write);
                    let _ = seen.send(bytes);
                }
            }
        });
        received
    }

    /// Ein Eintrag einer Xauthority-Datei mit der Familie „Local“ (256).
    fn entry(host: &[u8], display: u16, cookie: &[u8; 16]) -> Vec<u8> {
        let mut bytes = vec![0x01, 0x00];
        for part in [host, display.to_string().as_bytes(), b"MIT-MAGIC-COOKIE-1", cookie] {
            bytes.extend(u16::try_from(part.len()).unwrap().to_be_bytes());
            bytes.extend(part);
        }

        bytes
    }

    /// Die Umgebung (`XAUTHORITY`) gilt für den ganzen Prozess: Der Test läuft deshalb in einem eigenen. Liefert
    /// dort die Datei, im Elternprozess `None` – dann ist er schon gelaufen.
    fn in_its_own_process(test: &str) -> Option<PathBuf> {
        if let Some(file) = variable("NEXUS_X11_CHILD") {
            return Some(PathBuf::from(file));
        }

        let file = std::env::temp_dir().join(format!("nexus-x11-{}-{test}", std::process::id()));
        let output = std::process::Command::new(std::env::current_exe().unwrap())
            .args(["--exact", &format!("unix_sockets::{test}"), "--nocapture"])
            .env("NEXUS_X11_CHILD", &file)
            .env("XAUTHORITY", &file)
            .output()
            .unwrap();
        let _ = std::fs::remove_file(&file);
        let said = format!(
            "{}{}",
            String::from_utf8_lossy(&output.stdout),
            String::from_utf8_lossy(&output.stderr)
        );
        assert!(output.status.success() && said.contains("1 passed"), "{said}");
        None
    }

    fn write_authority(file: &Path, display: u16) {
        // Ein Eintrag eines anderen Rechners mit demselben Display steht davor und zählt nicht.
        let host = std::fs::read_to_string("/proc/sys/kernel/hostname").unwrap();
        let mut bytes = entry(b"some-other-host", display, &[0xEE; 16]);
        bytes.extend(entry(host.trim().as_bytes(), display, &OWN));
        std::fs::write(file, bytes).unwrap();
    }

    /// Verbindet und lässt den Server eine X11-Verbindung öffnen; zurück kommt, was dessen Programm davon sah.
    fn draw_on(display: u16) -> (Fixture, String) {
        let fixture = Fixture::new(with_password());
        fixture.ok(json!({ "op": "x11.display", "display": display }));
        let profile = fixture.profile(json!({ "forward_x11": true }));
        connect(&fixture, &profile);
        assert!(fixture.core.write(1, b"x11\r"));
        let answer = fixture.recorder.output(1, "\r\n$ ");
        (fixture, answer)
    }

    /// Ein Display, dessen abstrakter Name frei ist. Jeder Test hat seinen eigenen Bereich – sie laufen nebeneinander.
    fn free_display(range: std::ops::Range<u16>) -> (u16, UnixListener) {
        let mut range = range;
        range
            .find_map(|display| Some((display, listen_abstract(display).ok()?)))
            .expect("a free display")
    }

    #[test]
    fn x11_reaches_a_local_server_over_its_unix_socket_with_the_local_cookie() {
        let Some(file) = in_its_own_process("x11_reaches_a_local_server_over_its_unix_socket_with_the_local_cookie")
        else {
            return;
        };
        let (display, listener) = free_display(30..40);
        write_authority(&file, display);
        let received = serve(listener);

        let (fixture, answer) = draw_on(display);
        assert!(answer.contains("x11: welcome to the socket"), "{answer:?}");
        assert!(!fixture.recorder.saw("core.warning"));
        assert_eq!(
            first_with_data(&received, Duration::from_secs(5)),
            Some(sent_with(Some(&OWN)))
        );
    }

    #[test]
    fn a_socket_without_an_entry_for_this_computer_gets_no_cookie() {
        let Some(file) = in_its_own_process("a_socket_without_an_entry_for_this_computer_gets_no_cookie") else {
            return;
        };
        let (display, listener) = free_display(40..48);
        std::fs::write(&file, entry(b"some-other-host", display, &[0xEE; 16])).unwrap();
        let received = serve(listener);

        let (_fixture, answer) = draw_on(display);
        assert!(answer.contains("x11: welcome to the socket"), "{answer:?}");
        assert_eq!(
            first_with_data(&received, Duration::from_secs(5)),
            Some(sent_with(None))
        );
    }

    #[test]
    fn a_socket_of_another_user_never_gets_the_cookie() {
        // Den abstrakten Namen kann jeder Benutzer dieses Rechners belegen. Nachstellen kann das nur root.
        // SAFETY: liest nur die Kennung des Prozesses.
        if unsafe { libc::geteuid() } != 0 {
            eprintln!("skipped: needs root");
            return;
        }

        let Some(file) = in_its_own_process("a_socket_of_another_user_never_gets_the_cookie") else {
            return;
        };
        let directory = PathBuf::from("/tmp/.X11-unix");
        let _ = std::fs::create_dir(&directory);
        let (display, socket) = (48..57)
            .map(|display| (display, directory.join(format!("X{display}"))))
            .find(|(display, socket)| !socket.exists() && listen_abstract(*display).is_ok())
            .expect("a free display");
        write_authority(&file, display);
        let tcp = TcpListener::bind(("127.0.0.1", 6000 + display)).unwrap();
        tcp.set_nonblocking(true).unwrap();

        // Der Besitzer einer Gegenstelle ist, wer `listen` gerufen hat. Der Aufruf gilt nur diesem Thread (anders
        // als die Funktion der C-Bibliothek).
        let foreign = std::thread::spawn(move || {
            // SAFETY: ändert nur die Kennung dieses Threads, der danach nichts anderes tut als zu lauschen.
            assert_eq!(unsafe { libc::syscall(libc::SYS_setresuid, 65534, 65534, 65534) }, 0);
            serve(listen_abstract(display).unwrap())
        })
        .join()
        .unwrap();

        // Nur die fremde Gegenstelle: Für den Kern ist dort kein X-Server.
        let (fixture, answer) = draw_on(display);
        assert!(!answer.contains("welcome"), "{answer:?}");
        let warning = fixture
            .recorder
            .find("Warnung", |event| event["event"] == "core.warning");
        assert_eq!(warning["code"], "x11_unavailable", "{warning}");
        assert!(tcp.accept().is_err(), "and it does not lead to TCP either");
        drop(fixture);

        // Daneben der eigene X-Server an der Datei: Der ist es.
        let own = serve(UnixListener::bind(&socket).unwrap());
        let (fixture, answer) = draw_on(display);
        let _ = std::fs::remove_file(&socket);
        assert!(answer.contains("x11: welcome to the socket"), "{answer:?}");
        assert!(!fixture.recorder.saw("core.warning"));
        assert_eq!(
            first_with_data(&own, Duration::from_secs(5)),
            Some(sent_with(Some(&OWN)))
        );
        assert_eq!(first_with_data(&foreign, Duration::from_millis(300)), None);
    }

    /// Der Anfang, den der X-Server über TCP bekommt, trägt nie das eigene Geheimnis – auch wenn die Datei eines nennt,
    /// das dort gälte.
    #[test]
    fn without_any_socket_the_server_is_reached_over_tcp_without_the_local_cookie() {
        let Some(file) =
            in_its_own_process("without_any_socket_the_server_is_reached_over_tcp_without_the_local_cookie")
        else {
            return;
        };
        let (display, listener) = (20..30)
            .find_map(|display| Some((display, TcpListener::bind(("127.0.0.1", 6000 + display)).ok()?)))
            .expect("a free display");
        write_authority(&file, display);
        // Dazu ein Eintrag für 127.0.0.1 (Familie 0).
        let mut bytes = std::fs::read(&file).unwrap();
        let mut internet = entry(&[127, 0, 0, 1], display, &OWN);
        internet[0] = 0;
        bytes.extend(internet);
        std::fs::write(&file, bytes).unwrap();
        let received = super::serve(&listener);

        let (fixture, answer) = draw_on(display);
        assert!(answer.contains("x11: welcome to display 0"), "{answer:?}");
        assert!(!fixture.recorder.saw("core.warning"));
        assert_eq!(
            first_with_data(&received, Duration::from_secs(5)),
            Some(sent_with(None))
        );
    }

    /// Wie eben, nur hat der X-Server seine Datei hinterlassen: Dann ist dort keiner, und niemand bekommt die Verbindung.
    #[test]
    fn a_stale_socket_file_is_not_an_x_server_and_does_not_lead_to_tcp() {
        let Some(file) = in_its_own_process("a_stale_socket_file_is_not_an_x_server_and_does_not_lead_to_tcp") else {
            return;
        };
        let directory = PathBuf::from("/tmp/.X11-unix");
        let _ = std::fs::create_dir(&directory);
        let (display, socket, stale) = (10..20)
            .map(|display| (display, directory.join(format!("X{display}"))))
            .find_map(|(display, socket)| Some((display, UnixListener::bind(&socket).ok()?, socket)))
            .map(|(display, listener, socket)| (display, socket, listener))
            .expect("a free display");
        drop(stale);
        write_authority(&file, display);
        let tcp = TcpListener::bind(("127.0.0.1", 6000 + display)).unwrap();
        tcp.set_nonblocking(true).unwrap();

        let (fixture, answer) = draw_on(display);
        let _ = std::fs::remove_file(&socket);
        assert!(!answer.contains("welcome"), "{answer:?}");
        let warning = fixture
            .recorder
            .find("Warnung", |event| event["event"] == "core.warning");
        assert_eq!(warning["code"], "x11_unavailable", "{warning}");
        assert!(tcp.accept().is_err(), "nobody connected over TCP");
    }
}
