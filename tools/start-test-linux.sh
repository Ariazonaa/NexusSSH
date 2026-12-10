#!/bin/bash
# Startet die Linux-Fassung unter Xvfb (ein X-Server ohne Bildschirm) einmal je Sprache, gewählt über LANG, und prüft,
# dass ihr Fenster erscheint, den Titel in dieser Sprache trägt, wirklich zu sehen ist und zwei Sekunden später noch
# steht – und dass der Datenordner, den sie dabei anlegt, nur dem Benutzer gehört. Das fängt, was im Build und in den
# Tests nicht auffällt, weil sie mit eigenen Einstellungen der Laufzeit laufen: Ohne die Sprachdaten (libicu) bricht der
# Start ab, und ein Fehler beim ersten Zeichnen kommt erst nach dem Titel. Zuletzt sieht er an einem eigenen Sitzungsbus
# nach, ob eine Sprachausgabe das Fenster findet (AT-SPI): Auch das zeigt sich erst am laufenden Programm. Dazwischen einmal mit
# Beispieldaten, also mit einem Terminal – mit WebKitGTK oder ohne.
#
# Aufruf:   ./tools/start-test-linux.sh <Pfad zu nexusssh>
# Braucht:  Xvfb (Paket xvfb), xwininfo (x11-utils), dbus-run-session (dbus), at-spi2-core, gdbus (libglib2.0-bin), libicu,
#           libfontconfig1, libx11-6, libice6, libsm6 und eine Schrift.
set -euo pipefail

exe=${1:?Aufruf: start-test-linux.sh <Pfad zu nexusssh>}
[ -x "$exe" ] || { echo "FEHLER: $exe gibt es nicht oder ist nicht ausführbar" >&2; exit 1; }
for tool in Xvfb xwininfo dbus-run-session gdbus; do
    command -v "$tool" > /dev/null || { echo "FEHLER: $tool fehlt (Pakete xvfb, x11-utils, dbus und libglib2.0-bin)" >&2; exit 1; }
done
[ -e /usr/share/dbus-1/services/org.a11y.Bus.service ] || { echo "FEHLER: der Dienst org.a11y.Bus fehlt (Paket at-spi2-core)" >&2; exit 1; }

work=$(mktemp -d)
xvfb=
app=
cleanup() {
    [ -z "$app" ] || kill -KILL "$app" 2> /dev/null || true
    [ -z "$xvfb" ] || kill "$xvfb" 2> /dev/null || true
    # Was in der Prüfung der Barrierefreiheit lief, wenn sie nicht zu Ende kam – auch Angehaltenes.
    for pid in $(cat "$work/pids" 2> /dev/null || true); do kill -KILL "$pid" 2> /dev/null || true; done
    wait 2> /dev/null || true
    rm -rf "$work" || true
}
trap cleanup EXIT

# Nichts aus dem Konto, unter dem der Test läuft: kein Ordner, kein Desktop, kein Sitzungsbus – an dem hinge der
# Schlüsselbund des Benutzers.
for name in $(compgen -e | grep '^XDG_' || true) DBUS_SESSION_BUS_ADDRESS DBUS_STARTER_ADDRESS AT_SPI_BUS_ADDRESS WAYLAND_DISPLAY XAUTHORITY \
    SESSION_MANAGER SSH_AUTH_SOCK GNOME_KEYRING_CONTROL LC_ALL LC_MESSAGES LANGUAGE; do
    unset "$name"
done
mkdir "$work/home" "$work/ssh" "$work/runtime"
chmod 700 "$work/runtime"
export HOME=$work/home XDG_RUNTIME_DIR=$work/runtime NEXUSSSH_SSH_DIR=$work/ssh
# Fehlt die Adresse, suchte libdbus am üblichen Ort unter XDG_RUNTIME_DIR; dort liegt hier nichts.
export DBUS_SESSION_BUS_ADDRESS=unix:path=$work/runtime/no-bus
# Wie auf den meisten Desktops; mit ihr gehörte das Schreibrecht an einem neuen Ordner sonst auch der Gruppe.
umask 002

# Xvfb sucht sich selbst eine freie Nummer und nennt sie, sobald es bereit ist. Ohne -noreset setzt es sich zurück, wenn der
# letzte Client geht, und wer sich genau dann verbindet, bekommt keinen Bildschirm: die App der nächsten Sprache.
Xvfb -displayfd 3 -noreset -screen 0 1600x1000x24 -nolisten tcp 3> "$work/display" 2> "$work/xvfb.log" &
xvfb=$!
for _ in $(seq 1 150); do
    [ -s "$work/display" ] && break
    sleep 0.2
done
[ -s "$work/display" ] || { echo "FEHLER: Xvfb startet nicht:" >&2; cat "$work/xvfb.log" >&2; exit 1; }
DISPLAY=:$(cat "$work/display")
export DISPLAY

fail() {
    echo "FEHLER: $1" >&2
    LC_ALL=C.UTF-8 xwininfo -root -tree >&2 || true
    cat "$work/app.log" >&2
    [ ! -f "$data/logs/app.log" ] || cat "$data/logs/app.log" >&2
    return 1
}

# Endete die App von selbst? Dann auch, womit.
ended() {
    ! kill -0 "$app" 2> /dev/null || return 1
    code=0
    wait "$app" 2> /dev/null || code=$?
    app=
}

# Die Kennung des Fensters mit diesem Titel. Der Strich darin ist kein ASCII: In der Sprache „C“ gibt xwininfo für den
# ganzen Titel nur einen Fehler aus.
window() {
    LC_ALL=C.UTF-8 xwininfo -root -tree 2> /dev/null | LC_ALL=C grep -a "\"$1 .*NexusSSH\"" | sed -n 's/^ *\(0x[0-9a-f]*\) .*/\1/p' | head -1
}

check() {
    local lang=$1 start=$2 id=
    shift 2
    data=$work/share-$lang/NexusSSH
    LANG=$lang NEXUSSSH_DATA_DIR=$data "$exe" "$@" > "$work/app.log" 2>&1 &
    app=$!
    for _ in $(seq 1 150); do   # 30 s
        id=$(window "$start" || true)
        [ -z "$id" ] || break
        if ended; then
            fail "LANG=$lang: die App endete (Code $code), bevor ein Fenster „$start – NexusSSH“ da war:"
            return 1
        fi
        sleep 0.2
    done
    [ -n "$id" ] || { fail "LANG=$lang: nach 30 s kein Fenster „$start – NexusSSH“. Was da ist:"; return 1; }

    sleep 2
    if ended; then
        fail "LANG=$lang: die App endete (Code $code) kurz nachdem ihr Fenster da war:"
        return 1
    fi
    # Zu sehen ist es erst, wenn der X-Server es abbildet; auf einem ausgelasteten Rechner kommt das auch nach den zwei Sekunden.
    viewable=
    for _ in $(seq 1 50); do   # 10 s
        if xwininfo -id "$id" 2> /dev/null | grep -q 'Map State: IsViewable'; then
            viewable=1
            break
        fi
        if ended; then
            fail "LANG=$lang: die App endete (Code $code), bevor ihr Fenster zu sehen war:"
            return 1
        fi
        sleep 0.2
    done
    [ -n "$viewable" ] || { fail "LANG=$lang: das Fenster ist nach 12 s nicht zu sehen:"; return 1; }
    [ "$(stat -c %a "$data")" = 700 ] || { fail "LANG=$lang: der neue Datenordner hat die Rechte $(stat -c %a "$data") statt 700"; return 1; }
    [ ! -e "$data/logs/app.log" ] || { fail "LANG=$lang: im Protokoll steht etwas:"; return 1; }

    echo "LANG=$lang: Fenster „$start – NexusSSH“, zu sehen, läuft"
    kill -KILL "$app" 2> /dev/null || true
    wait "$app" 2> /dev/null || true
    app=
}

check de_DE.UTF-8 "Startseite"
check en_US.UTF-8 "Home"
check fr_FR.UTF-8 "Accueil"
check es_ES.UTF-8 "Inicio"
check C.UTF-8 "Home"

# Mit einer Sitzung aus den Beispieldaten: Jetzt entsteht das Terminal. Fehlt WebKitGTK (wie hier meistens), sagt die App es
# im Fenster und läuft weiter; gibt es das, läuft die Seite. Ihr Titel ist der Name der Sitzung, gleich welcher.
check en_GB.UTF-8 '[^"]*' --demo

# Fenster mit genau diesem Titel. Eine Rückfrage heißt nur „NexusSSH“: Darin kann ein Name vom Server stehen.
windows() {
    LC_ALL=C.UTF-8 xwininfo -root -tree 2> /dev/null | LC_ALL=C grep -ac "\"$1\": " || true
}

# Je Datenordner eine App: Ein zweiter Start mit demselben Datenordner gibt seinen Link der laufenden App und endet, die fragt, ob sie
# verbinden soll; einer mit einem anderen Datenordner läuft daneben. Ein SIGTERM beendet die erste ohne Frage – auch mit der Rückfrage
# offen – und mit gespeicherten Einstellungen.
twice() {
    local id= code=0 other= started
    data=$work/share-twice/NexusSSH
    LANG=en_US.UTF-8 NEXUSSSH_DATA_DIR=$data "$exe" > "$work/app.log" 2>&1 &
    app=$!
    for _ in $(seq 1 150); do   # 30 s
        id=$(window Home || true)
        [ -z "$id" ] || break
        sleep 0.2
    done
    [ -n "$id" ] || { fail "zweimal: die erste App zeigt nach 30 s kein Fenster"; return 1; }
    [ "$(windows NexusSSH)" = 0 ] || { fail "zweimal: eine Rückfrage ist offen, bevor der zweite Start kam"; return 1; }

    started=$SECONDS
    LANG=en_US.UTF-8 NEXUSSSH_DATA_DIR=$data timeout 40 "$exe" ssh://deploy@build.example:2222 > "$work/second.log" 2>&1 || code=$?
    [ "$code" = 0 ] || { cat "$work/second.log" >&2; fail "zweimal: der zweite Start endete mit Code $code"; return 1; }
    [ $((SECONDS - started)) -lt 15 ] || { fail "zweimal: der zweite Start brauchte $((SECONDS - started)) s"; return 1; }
    for _ in $(seq 1 50); do   # 10 s
        [ "$(windows NexusSSH)" = 0 ] || break
        sleep 0.2
    done
    [ "$(windows NexusSSH)" != 0 ] || { fail "zweimal: die erste App fragt nach dem Link nicht, ob sie verbinden soll"; return 1; }
    [ "$(windows 'Home – NexusSSH')" = 1 ] || { fail "zweimal: $(windows 'Home – NexusSSH') Hauptfenster statt einem"; return 1; }

    LANG=en_US.UTF-8 NEXUSSSH_DATA_DIR=$work/share-other/NexusSSH "$exe" > "$work/other.log" 2>&1 &
    other=$!
    for _ in $(seq 1 150); do   # 30 s
        [ "$(windows 'Home – NexusSSH')" != 2 ] || break
        sleep 0.2
    done
    local both
    both=$(windows 'Home – NexusSSH')
    kill -KILL "$other" 2> /dev/null || true
    wait "$other" 2> /dev/null || true
    [ "$both" = 2 ] || { cat "$work/other.log" >&2; fail "zweimal: mit einem anderen Datenordner $both Hauptfenster statt zwei"; return 1; }
    kill -0 "$app" 2> /dev/null || { fail "zweimal: die erste App lief nicht mehr"; return 1; }

    rm -f "$data/settings.json"
    kill -TERM "$app"
    for _ in $(seq 1 75); do   # 15 s
        kill -0 "$app" 2> /dev/null || break
        sleep 0.2
    done
    ended || { fail "zweimal: die erste App lief 15 s nach SIGTERM noch"; return 1; }
    [ "$code" = 0 ] || { fail "zweimal: nach SIGTERM endete die erste App mit Code $code"; return 1; }
    [ -s "$data/settings.json" ] || { fail "zweimal: nach SIGTERM fehlen die Einstellungen"; return 1; }
    [ ! -e "$data/logs/app.log" ] || { fail "zweimal: im Protokoll steht etwas:"; return 1; }
    echo "Zweimal: der zweite Start gab seinen Link ab und endete, die erste fragte; ein anderer Datenordner lief daneben; SIGTERM speicherte"
}
twice

# Findet eine Sprachausgabe das Fenster? Das laufende Programm meldet sich am Bus für Barrierefreiheit an und nennt dort
# seine Fenster; ein Programm ohne Fenster ist für sie leer.
accessible() {
    local address name
    address=$(gdbus call --timeout 2 --session -d org.a11y.Bus -o /org/a11y/bus -m org.a11y.Bus.GetAddress 2> /dev/null | grep -o "unix:[^']*") || return 1
    for name in $(gdbus call --timeout 2 -a "$address" -d org.freedesktop.DBus -o /org/freedesktop/DBus -m org.freedesktop.DBus.ListNames 2> /dev/null | grep -o "':[0-9.]*'" | tr -d "'"); do
        [ "$(property "$address" "$name" /org/a11y/atspi/accessible/root Name)" = NexusSSH ] || continue
        child=$(gdbus call --timeout 2 -a "$address" -d "$name" -o /org/a11y/atspi/accessible/root -m org.a11y.atspi.Accessible.GetChildren 2> /dev/null \
            | grep -o "'/net/[^']*'" | head -1 | tr -d "'")
        [ -n "$child" ] || return 1
        property "$address" "$name" "$child" Name
        return 0
    done
    return 1
}

property() {
    LC_ALL=C.UTF-8 gdbus call --timeout 2 -a "$1" -d "$2" -o "$3" -m org.freedesktop.DBus.Properties.Get org.a11y.atspi.Accessible "$4" 2> /dev/null \
        | sed -n "s/^(<'\(.*\)'>,)$/\1/p"
}

screen_reader() {
    local found= launcher id=
    data=$work/share-a11y/NexusSSH
    # Das Fenster soll vor der Verbindung zum Bus da sein – in der ausgelieferten Fassung ist es das immer, ein gewöhnlicher
    # Build startet zu langsam und verdeckte den Fehler. Deshalb hält der Dienst still, bis es da ist.
    gdbus call --session --timeout 20 -d org.a11y.Bus -o /org/a11y/bus -m org.a11y.Bus.GetAddress > /dev/null
    launcher=$(gdbus call --session --timeout 2 -d org.freedesktop.DBus -o /org/freedesktop/DBus \
        -m org.freedesktop.DBus.GetConnectionUnixProcessID org.a11y.Bus | grep -o '[0-9]*,' | tr -d ,)
    echo "$launcher" > "$work/pids"
    kill -STOP "$launcher"
    LANG=de_DE.UTF-8 NEXUSSSH_DATA_DIR=$data "$exe" > "$work/app.log" 2>&1 &
    app=$!
    echo "$app" >> "$work/pids"
    for _ in $(seq 1 100); do   # 20 s
        id=$(window Startseite || true)
        [ -z "$id" ] || break
        sleep 0.2
    done
    sleep 1
    kill -CONT "$launcher"
    [ -n "$id" ] || { fail "das Fenster kam in 20 s nicht, während der Bus der Barrierefreiheit angehalten war"; return 1; }
    for _ in $(seq 1 40); do   # 20 s
        found=$(accessible || true)
        [ -z "$found" ] || break
        sleep 0.5
    done
    kill -KILL "$app" 2> /dev/null || true
    wait "$app" 2> /dev/null || true
    app=
    rm -f "$work/pids"
    [ "$found" = "Startseite – NexusSSH" ] || { fail "eine Sprachausgabe findet kein Fenster der App (gefunden: „$found“)"; return 1; }
    echo "Barrierefreiheit: Fenster „$found“"
}

export -f accessible property screen_reader window fail
export exe work
timeout 90 dbus-run-session -- bash -euo pipefail -c 'app=; screen_reader' 2> "$work/a11y.log" \
    || {
        echo "FEHLER: die Prüfung der Barrierefreiheit ist gescheitert oder nicht rechtzeitig fertig geworden:" >&2
        grep -v '^dbus-daemon\|SpiRegistry' "$work/a11y.log" >&2 || true
        exit 1
    }
echo "Start bestanden: $exe"
