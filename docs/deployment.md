# Verteilung im Betrieb

Für alle, die NexusSSH auf vielen Rechnern einrichten: wie das Setup ohne Fenster läuft.

## Still installieren

Das Setup (`NexusSSH-Setup-<Version>.exe`, Inno Setup) läuft ohne Fenster und ohne Rückfragen:

```powershell
NexusSSH-Setup-0.8.0.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CURRENTUSER
```

| Schalter | Wirkung |
|---|---|
| `/VERYSILENT` | kein Fenster, auch kein Fortschritt (`/SILENT` zeigt den Fortschritt) |
| `/SUPPRESSMSGBOXES` | keine Meldungen; jede Frage wird mit der Vorgabe beantwortet |
| `/NORESTART` | kein Neustart von Windows |
| `/CURRENTUSER` | für den angemeldeten Benutzer, ohne Adminrechte – nach `%LOCALAPPDATA%\Programs\NexusSSH` |
| `/ALLUSERS` | für alle Benutzer, braucht Adminrechte – nach `%ProgramFiles%\NexusSSH` |
| `/DIR="C:\Pfad"` | ein anderer Zielordner |
| `/MERGETASKS="desktopicon"` | mit Verknüpfung auf dem Desktop (ohne den Schalter: keine) |
| `/LOG="C:\Pfad\setup.log"` | ein Protokoll der Installation |

Ohne Fenster startet das Setup die App am Ende nicht. Der Rückgabewert ist 0, wenn alles gelang. Ein Upgrade ist
dasselbe Kommando mit dem neueren Setup; eine laufende App wird dabei geschlossen.

Deinstallieren, ebenso still – das Programm dafür liegt im Zielordner:

```powershell
& "$env:LOCALAPPDATA\Programs\NexusSSH\unins000.exe" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART
```

Dabei bleiben die Daten des Benutzers stehen: Profile, Host-Schlüssel und Einstellungen unter
`%LOCALAPPDATA%\NexusSSH` und gespeicherte Passwörter in der Windows-Anmeldeinformationsverwaltung.

Für Windows auf ARM gibt es ein eigenes Setup (`…-arm64.exe`) mit denselben Schaltern.

Voraussetzungen: Windows 10 2004 oder neuer und die WebView2-Runtime (bei Windows 11 dabei).

## Linux

Unterstützte Systeme sind Debian 13, Ubuntu 24.04 und neuer, Fedora 44 und openSUSE Tumbleweed (x86_64 und ARM64,
glibc 2.39 oder neuer).

### Debian und Ubuntu (`.deb`, systemweit)

`nexusssh_<Version>_amd64.deb` legt die Programmdateien (`nexusssh`, `nexusssh-mcp`, `libnexus_core.so`) unter
`/usr/lib/nexusssh` ab, dazu den Starter-Symlink `/usr/bin/nexusssh`, den Menüeintrag
`/usr/share/applications/nexusssh.desktop`, Symbole unter `/usr/share/icons/hicolor/` und die Handbuchseite
`nexusssh(1)`.

Ohne Rückfragen installieren oder aktualisieren:

```bash
sudo apt-get install -y ./nexusssh_<Version>_amd64.deb
```

Das Paket wieder entfernen:

```bash
sudo apt-get remove -y nexusssh
```

Dabei bleiben die Daten des Benutzers (`~/.local/share/NexusSSH`) und gespeicherte Zugangsdaten im Secret Service der
Desktop-Umgebung (GNOME Keyring oder KWallet) unberührt.

Deklarierte Paketabhängigkeiten:

- **Depends:** `libwebkit2gtk-4.1-0`, `libgtk-3-0`, `libfontconfig1`, `libx11-6`, `libice6`, `libsm6`, `libc6 (>= 2.39)`
- **Recommends:** `libcanberra0`, `gnome-keyring | kwalletmanager`
- **Suggests:** `libwpewebkit-2.0-1`

### Fedora und openSUSE (`.rpm`, systemweit)

Das RPM legt Programme, Starter, Menüeintrag, Symbole und Handbuchseite an denselben Orten wie das DEB ab.
Die Lizenzen liegen unter `/usr/share/licenses/nexusssh`. Der Paketmanager installiert WebKitGTK 4.1,
GTK 3, die übrigen Bibliotheken und eine Standardschrift aus den Paketquellen.

Zur Installation den Namen der heruntergeladenen Datei einsetzen. Auf ARM64 lautet er
`nexusssh-<Version>-1.aarch64.rpm`.

```bash
sudo dnf install ./nexusssh-0.8.0-1.x86_64.rpm                           # Fedora
sudo zypper install --allow-unsigned-rpm ./nexusssh-0.8.0-1.x86_64.rpm   # openSUSE
```

Entfernen mit `sudo dnf remove nexusssh` bzw. `sudo zypper remove nexusssh`. Die Benutzerdaten bleiben erhalten.

### Archiv (`NexusSSH-<Version>-linux-x64.tar.gz`, pro Benutzer)

Das Archiv entpacken und `install.sh` als Zielbenutzer ausführen:

```bash
tar -xzf NexusSSH-<Version>-linux-x64.tar.gz
./NexusSSH-<Version>-linux-x64/install.sh
```

- Legt die Programmdateien (`nexusssh`, `nexusssh-mcp`, `libnexus_core.so`) unter `~/.local/lib/nexusssh` ab, einen
  Starter-Symlink unter `~/.local/bin/nexusssh` sowie die `.desktop`-Datei und Symbole unter
  `${XDG_DATA_HOME:-~/.local/share}`.
- Mit `--ssh-links` wird NexusSSH als Handler für `ssh://`-URLs eingetragen (standardmäßig aus; die App fragt vor dem
  Verbinden immer nach).
- Ein erneutes `./install.sh` aus einem neueren Archiv entfernt zuerst die bisherige Installation und aktualisiert an
  Ort und Stelle.
- Entfernen mit `~/.local/lib/nexusssh/uninstall.sh --quiet` (bei abweichendem `XDG_DATA_HOME` mit demselben Wert).
  Benutzerdaten in `~/.local/share/NexusSSH` (oder `$XDG_DATA_HOME/NexusSSH`) bleiben unberührt.

Bei aktivierter Update-Prüfung öffnet der Hinweis die GitHub-Release-Seite im Browser, sofern das Release ein
Linux-Paket für die jeweilige Architektur enthält. Die Installation erfolgt über das heruntergeladene Paket.

## Wo die Daten liegen

Unter Linux liegen die Daten unter `${XDG_DATA_HOME:-~/.local/share}/NexusSSH` (angelegt mit Modus `0700`, Dateien darin
mit Modus `0600`), temporäre Kopien beim Bearbeiten entfernter Dateien unter `${XDG_CACHE_HOME:-~/.cache}/NexusSSH/work`,
benutzerbezogene Unix-Sockets für Einzelinstanz und MCP unter `$XDG_RUNTIME_DIR` oder in einem privaten
`0700`-Temporärverzeichnis und gespeicherte Zugangsdaten im Secret Service der Desktop-Umgebung.

Wo die Daten liegen, lässt sich auch von außen bestimmen: `NEXUSSSH_DATA_DIR` nennt den Datenordner,
`NEXUSSSH_SSH_DIR` den Ordner, den die App anstelle von `~/.ssh` liest.
