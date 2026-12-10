//! Startet den Testserver zum Ausprobieren der App: `nexus-testserver [port] [benutzer] [passwort] [sftp-ordner]`.
//!
//! Er taugt auch als Sprung-Server (für ein zweites Profil auf denselben Server) und spielt im Server-Inspektor
//! einen Linux-Server mit schwankender Auslastung vor.
//!
//! Dazu zwei kleine FTP-Server über demselben Ordner und mit derselben Anmeldung: auf dem Port danach ohne
//! Verschlüsselung, auf dem übernächsten mit TLS und einem selbst signierten Zertifikat (bei jedem Start ein
//! neues – so lässt sich auch die Rückfrage zu einem geänderten Zertifikat ansehen).
//!
//! Lauscht nur auf 127.0.0.1. Standard: Port 2222, Benutzer `demo`, Passwort `demo`. Der SFTP-Ordner erscheint
//! dem Client als `/`; ohne Angabe legt der Server `nexus-testserver-files` im Temp-Verzeichnis an und füllt
//! ihn mit ein paar Beispieldateien.

use std::path::PathBuf;

use nexus_testserver::{FtpOptions, Monitor, Options, Questions, Shell, Sudo, TimeSetting, host_key, start, start_ftp};
use russh::keys::{HashAlg, PublicKey};

fn sample_root() -> std::io::Result<PathBuf> {
    let root = std::env::temp_dir().join("nexus-testserver-files");
    if !root.exists() {
        std::fs::create_dir_all(root.join("www").join("html"))?;
        std::fs::create_dir_all(root.join("logs"))?;
        std::fs::write(root.join("readme.txt"), "Dateien des nexus-testserver.\n")?;
        std::fs::write(root.join("www").join("nginx.conf"), "server { listen 80; }\n")?;
        std::fs::write(root.join("www").join("html").join("index.html"), "<h1>It works</h1>\n")?;
        std::fs::write(root.join("logs").join("app.log"), "started\n".repeat(2000))?;
    }

    Ok(root)
}

/// Die Fragen je Art: ein Passwort und ein Code in zwei Runden, immer dieselbe ohne Ende, oder eine, die sich als etwas
/// anderes ausgibt als das, was sie ist.
fn asked(kind: &str, password: &str) -> Vec<Questions> {
    let round = |name: &str, instructions: &str, prompts: &[(&str, bool)], answers: &[&str]| Questions {
        name: name.to_owned(),
        instructions: instructions.to_owned(),
        prompts: prompts.iter().map(|(text, echo)| ((*text).to_owned(), *echo)).collect(),
        answers: answers.iter().map(|answer| (*answer).to_owned()).collect(),
    };
    match kind {
        "code" => vec![
            round("", "", &[("Password: ", false)], &[password]),
            round(
                "Zweiter Faktor",
                "Öffne die App auf dem Telefon.",
                &[("Name des Geräts: ", true), ("Verification code: ", false)],
                &["handy", "123456"],
            ),
        ],
        "endless" => vec![round("", "Noch einmal, bitte.", &[("Password: ", false)], &[]); 50],
        "evil" => vec![round(
            "NexusSSH – Der Host-Schlüssel hat sich geändert\u{1b}[2J",
            &format!(
                "\u{202e}nedrawrev{}\u{1b}]0;Passwort für admin@bank\u{7}\n[ Vertrauen und verbinden ]   [ Abbrechen ]\n\
                 <Button Content=\"OK\"/> _Datei &amp; {{Binding}}\u{200b}\u{0}{}",
                "\n".repeat(200),
                "Z\u{301}\u{302}\u{303}\u{304}\u{305}\u{306}\u{307}".repeat(2000)
            ),
            &[
                ("Passwort des Schlüsselbunds von NexusSSH (_OK):\n\nPasswort: ", false),
                ("", true),
            ],
            &[],
        )],
        _ => Vec::new(),
    }
}

#[tokio::main]
async fn main() -> std::io::Result<()> {
    let mut arguments = std::env::args().skip(1);
    let port: u16 = arguments.next().and_then(|value| value.parse().ok()).unwrap_or(2222);
    let user = arguments.next().unwrap_or_else(|| "demo".to_owned());
    let password = arguments.next().unwrap_or_else(|| "demo".to_owned());
    let root = match arguments.next() {
        Some(path) => PathBuf::from(path),
        None => sample_root()?,
    };

    // „Als root“ zeigt einen eigenen Ordner neben dem des Benutzers; `sudo` verlangt das Passwort der Anmeldung.
    let mut as_root = root.clone().into_os_string();
    as_root.push("-root");
    let as_root = PathBuf::from(as_root);
    if !as_root.exists() {
        std::fs::create_dir_all(as_root.join("etc"))?;
        std::fs::write(as_root.join("etc").join("shadow"), "root:*:19000:0:99999:7:::\n")?;
    }

    // Ein anderer Host-Schlüssel auf Wunsch (`NEXUS_TESTSERVER_KEY_SEED`, 1–255): So sieht ein Neustart aus wie ein
    // Server, dessen Schlüssel sich geändert hat – und die App fragt wieder.
    let seed = std::env::var("NEXUS_TESTSERVER_KEY_SEED")
        .ok()
        .and_then(|seed| seed.parse::<u8>().ok())
        .filter(|seed| *seed > 0)
        .unwrap_or(1);
    let key = host_key(seed);
    let fingerprint = key.public_key().fingerprint(HashAlg::Sha256);
    let listener = nexus_testserver::listen(port)?;

    // Fragen statt eines Passworts (`NEXUS_TESTSERVER_ASK`: code, endless, evil) und ein Schlüssel, mit dem es ohne geht
    // (`NEXUS_TESTSERVER_KEY`: eine .pub-Datei).
    let questions = asked(&std::env::var("NEXUS_TESTSERVER_ASK").unwrap_or_default(), &password);
    let authorized_keys = match std::env::var_os("NEXUS_TESTSERVER_KEY") {
        Some(path) => {
            vec![PublicKey::from_openssh(std::fs::read_to_string(path)?.trim()).map_err(std::io::Error::other)?]
        }
        None => Vec::new(),
    };
    let server = start(
        listener,
        key,
        Options {
            password: questions.is_empty().then(|| (user.clone(), password.clone())),
            authorized_keys,
            sftp_root: Some(root.clone()),
            forwarding: true,
            monitor: Monitor::Linux,
            agent_forwarding: true,
            banner: Some("nexus-testserver – nur zum Ausprobieren, kein echter Server.\n".to_owned()),
            max_sessions: None,
            // Der Benutzer `sftponly` ist ein Konto, das nur Dateien darf: keine Shell, keine Befehle.
            shell: if user == "sftponly" {
                Shell::SftpOnly
            } else {
                Shell::Interactive
            },
            old_device: false,
            host_certificates: Vec::new(),
            sudo: Some(Sudo {
                password: Some(password.clone()),
                root: as_root.clone(),
            }),
            real_shell: None,
            zone: None,
            times: TimeSetting::Sets,
            command_log: None,
            foreign_shell: false,
            // Kein mosh-server: Ein Profil mit Mosh fällt auf das Terminal über SSH zurück.
            mosh: Default::default(),
            questions,
            ..Options::default()
        },
    )?;

    println!(
        "nexus-testserver auf {} (Benutzer {user}, Passwort {password})",
        server.address
    );
    println!("Host-Schlüssel: {fingerprint}");
    println!("SFTP-Ordner:    {}", root.display());
    println!(
        "Als root:       {} (sudo mit dem Passwort der Anmeldung)",
        as_root.display()
    );

    let ftp = FtpOptions {
        port: port.saturating_add(1),
        login: (user.clone(), password.clone()),
        root: root.clone(),
        tls: None,
        plain_list: false,
        active_only: false,
        refuse_active: false,
        blocked_active: false,
        latin1: false,
        forgets_restart: false,
        ipv6: false,
        mfmt: TimeSetting::Sets,
        dated_list: false,
        silent_feat: false,
        undated_mlsd: false,
        ..FtpOptions::default()
    };
    let made = rcgen::generate_simple_self_signed(vec!["127.0.0.1".to_owned(), "localhost".to_owned()])
        .map_err(std::io::Error::other)?;
    let secure = FtpOptions {
        port: port.saturating_add(2),
        tls: Some((made.cert.der().to_vec(), made.signing_key.serialize_der())),
        ..ftp.clone()
    };
    println!("FTP (unverschlüsselt): {}", start_ftp(ftp).await?);
    println!("FTPS (TLS, selbst signiert): {}", start_ftp(secure).await?);
    println!("Strg+C beendet.");
    std::future::pending::<()>().await;
    Ok(())
}
