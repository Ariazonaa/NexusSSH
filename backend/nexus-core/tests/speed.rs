//! Tempo über eine Leitung mit Laufzeit: Downloads, Uploads und viel Ausgabe im Terminal. Läuft nur auf Wunsch und
//! optimiert – zum Vergleich vor und nach einem Update von `russh` (seit 0.67 wächst das Empfangsfenster erst nach,
//! wenn der Kern liest): `cargo test --release -p nexus-core --test speed -- --ignored --nocapture`
//!
//! Der Testserver ist selbst `russh` und bremst Uploads mit. Gegen einen echten Server auf diesem Rechner (sein
//! Dateisystem muss dasselbe sein): `NEXUS_SPEED_SSH=<port>,<benutzer>,<schlüsseldatei>`.

mod common;

use std::io::{Read, Write};
use std::net::{Shutdown, TcpListener, TcpStream};
use std::time::{Duration, Instant};

use common::{Fixture, with_password};
use nexus_core::secrets::{SecretStore, password_key};
use nexus_testserver::Options;
use serde_json::json;

const FILES: usize = 4;
const SIZE: usize = 24 * 1024 * 1024;

/// Reicht Bytes weiter, jedes um `delay` verspätet, ohne den Durchsatz zu begrenzen.
fn relay(mut from: TcpStream, mut to: TcpStream, delay: Duration) {
    let (sender, receiver) = std::sync::mpsc::channel::<(Instant, Vec<u8>)>();
    std::thread::spawn(move || {
        for (due, bytes) in receiver {
            std::thread::sleep(due.saturating_duration_since(Instant::now()));
            if to.write_all(&bytes).is_err() {
                break;
            }
        }
        let _ = to.shutdown(Shutdown::Write);
    });
    std::thread::spawn(move || {
        let mut buffer = vec![0; 256 * 1024];
        while let Ok(count @ 1..) = from.read(&mut buffer) {
            if sender.send((Instant::now() + delay, buffer[..count].to_vec())).is_err() {
                break;
            }
        }
    });
}

/// Ein Port, hinter dem `target` liegt – `delay` weit weg, je Richtung.
fn far_away(target: u16, delay: Duration) -> u16 {
    let listener = TcpListener::bind(("127.0.0.1", 0)).unwrap();
    let port = listener.local_addr().unwrap().port();
    std::thread::spawn(move || {
        for client in listener.incoming().flatten() {
            let server = TcpStream::connect(("127.0.0.1", target)).unwrap();
            for stream in [&client, &server] {
                stream.set_nodelay(true).unwrap();
            }
            relay(client.try_clone().unwrap(), server.try_clone().unwrap(), delay);
            relay(server, client, delay);
        }
    });
    port
}

#[test]
#[ignore = "misst nur: mit --release, --ignored und --nocapture"]
fn transfers_and_output_over_a_line_with_delay() {
    let real = std::env::var("NEXUS_SPEED_SSH").ok();
    let real: Option<Vec<&str>> = real.as_deref().map(|real| real.split(',').collect());
    for delay in [0, 20] {
        let fixture = Fixture::with(|directory| Options {
            sftp_root: Some(directory.join("remote")),
            ..with_password()
        });
        let (remote, local) = (fixture.directory.join("remote"), fixture.directory.join("local"));
        std::fs::create_dir_all(&remote).unwrap();
        std::fs::create_dir_all(&local).unwrap();
        let content: Vec<u8> = (0..SIZE).map(|index| (index * 31 + index / 251) as u8).collect();
        for file in 0..FILES {
            std::fs::write(remote.join(format!("down{file}")), &content).unwrap();
            std::fs::write(local.join(format!("up{file}")), &content).unwrap();
        }

        // Der Testserver zeigt `remote` als `/`, ein echter die ganze Platte.
        let base = real.as_ref().map_or(String::new(), |_| remote.display().to_string());
        let target = real.as_ref().map_or(fixture.port, |real| real[0].parse().unwrap());
        let port = far_away(target, Duration::from_millis(delay));
        let profile = fixture.profile(match &real {
            Some(real) => json!({ "port": port, "user": real[1], "key_path": real[2] }),
            None => json!({ "port": port }),
        });
        fixture.secrets.set(&password_key(&profile), "demo", "geheim").unwrap();
        fixture.open(1, &profile);
        fixture.trust_host_key();
        fixture.recorder.state("authenticating");
        fixture.recorder.state("connected");

        let mut line = format!("{} ms:", delay * 2);
        for (number, direction) in ["down", "up"].into_iter().enumerate() {
            let started = Instant::now();
            let transfer = |file: usize| (number * FILES + file + 1) as u64;
            for file in 0..FILES {
                let name = format!("{direction}{file}");
                let (from, to) = (local.join(&name), format!("{base}/{name}"));
                let (here, there) = if direction == "down" {
                    (&local, to.as_str())
                } else {
                    (&from, if base.is_empty() { "/" } else { &base })
                };
                fixture.ok(json!({
                    "op": "transfer.start", "session": 1, "transfer": transfer(file),
                    "direction": format!("{direction}load"),
                    "local": here, "remote": there,
                }));
            }
            for file in 0..FILES {
                let end = fixture
                    .recorder
                    .find_within(Duration::from_secs(120), "the end", |event| {
                        event["event"] == "transfer.state"
                            && event["transfer"] == transfer(file)
                            && ["completed", "failed"].contains(&event["state"].as_str().unwrap())
                    });
                assert_eq!(end["state"], "completed", "{end}");
                let name = format!("{direction}{file}");
                assert!(std::fs::read(local.join(&name)).unwrap() == std::fs::read(remote.join(&name)).unwrap());
            }
            let rate = (FILES * SIZE) as f64 / 1e6 / started.elapsed().as_secs_f64();
            line += &format!(" {direction} {rate:.0} MB/s,");
        }

        if real.is_some() {
            println!("{line}");
            continue;
        }

        fixture.recorder.output(1, "$ ");
        let started = Instant::now();
        assert!(fixture.core.write(1, b"flood 400000\r"));
        let output = fixture.recorder.output(1, "\r\n$ ");
        let rate = output.len() as f64 / 1e6 / started.elapsed().as_secs_f64();
        println!("{line} terminal {rate:.0} MB/s");
    }
}
