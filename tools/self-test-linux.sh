#!/bin/bash
# Startet die veröffentlichte Linux-Fassung im Selbsttest und meldet, ob sie läuft – wie tools/self-test.ps1 unter Windows.
#
# Unter Native AOT fällt manches erst zur Laufzeit auf (eine Bindung, die nichts findet, ein Dialog, der beim Aufbau wirft). Der
# Selbsttest (--self-test) startet die App mit den Beispieldaten für Prüfläufe, ohne den Fokus zu nehmen, geht jede Seite, jeden
# Bereich und jeden Dialog einmal durch, wechselt mit F6 von Bereich zu Bereich, sieht nach, ob die Terminal-Seite steht (WebKitGTK),
# und endet von selbst: Exit 0 = nichts gefunden, 3 = gefunden (steht in app.log). Dazu misst er die Zeit bis zum Fenster und den
# höchsten Speicher des Prozesses; das Skript vergleicht beides und die Größe des Ordners mit dem Abschnitt "linux" in
# tools/budgets.json – Grenzen mit Abstand, nicht Messwerte.
#
# Mit --test-server folgt ein zweiter Durchgang mit echter Verbindung (--self-test-live): Die App verbindet sich mit nexus-testserver
# auf 127.0.0.1, liest die Dateiliste, schickt eine Datei hin und zurück und misst das Tempo des Terminals (flood).
#
# Die App schreibt dabei nur in einen eigenen Ordner (Daten, ~/.ssh, Cache), nie in die Daten des Benutzers. Ohne DISPLAY startet
# das Skript ein eigenes Xvfb (CI, Container); mit DISPLAY läuft der Test dort, etwa in einer Sitzung mit Fenstermanager.
#
# Aufruf:   ./tools/self-test-linux.sh [--test-server <nexus-testserver>] [--flood-lines <zeilen>] [--report-only] <Pfad zu nexusssh>
#           --report-only: Zeit bis zum Fenster und Tempo des Terminals nur nennen, nicht verlangen – für einen Runner, auf dem
#           anderes läuft (die Erfahrung unter Windows: Die Marke riss unter Last). Speicher und Größe gelten immer.
# Braucht:  Xvfb (ohne DISPLAY), WebKitGTK 4.1 (libwebkit2gtk-4.1-0), libicu, libfontconfig1, libx11-6, libice6, libsm6, eine Schrift.
set -euo pipefail

server= lines=200000 report=
while [ $# -gt 1 ]; do
    case $1 in
        --test-server) server=$2; shift 2 ;;
        --flood-lines) lines=$2; shift 2 ;;
        --report-only) report=1; shift ;;
        *) echo "FEHLER: unbekannter Schalter $1" >&2; exit 1 ;;
    esac
done
exe=${1:?Aufruf: self-test-linux.sh [--test-server <nexus-testserver>] [--flood-lines <zeilen>] [--report-only] <Pfad zu nexusssh>}
[ -x "$exe" ] || { echo "FEHLER: $exe gibt es nicht oder ist nicht ausführbar" >&2; exit 1; }
[ -z "$server" ] || [ -x "$server" ] || { echo "FEHLER: $server gibt es nicht oder ist nicht ausführbar" >&2; exit 1; }
budgets=$(cd "$(dirname "$0")" && pwd)/budgets.json

work=$(mktemp -d)
xvfb= app= testserver=
cleanup() {
    for pid in $app $testserver $xvfb; do kill -KILL "$pid" 2> /dev/null || true; done
    wait 2> /dev/null || true
    rm -rf "$work" || true
}
trap cleanup EXIT

# Nichts aus dem Konto, unter dem der Test läuft: eigene Daten, eigenes ~/.ssh, eigener Cache und eigene Einstellungen von GTK.
mkdir -p "$work/data" "$work/ssh" "$work/cache" "$work/config" "$work/share"
export NEXUSSSH_DATA_DIR=$work/data NEXUSSSH_SSH_DIR=$work/ssh XDG_CACHE_HOME=$work/cache XDG_CONFIG_HOME=$work/config XDG_DATA_HOME=$work/share
# Eine Schrift, die noch in keinem Zwischenspeicher steht, als wäre sie eben installiert worden: fontconfig liest sie beim Start neu
# ein, und FreeType ab 2.14 holt dafür das HarfBuzz des Systems dazu – daran stürzte die App ab (OwnHarfBuzz.cs).
font=$(find /usr/share/fonts -name '*.ttf' 2> /dev/null | head -1 || true)
[ -z "$font" ] || { mkdir -p "$work/share/fonts" && cp "$font" "$work/share/fonts/new.ttf"; }
# Ohne Sitzungsbus suchte libdbus am üblichen Ort, und dort läge womöglich der des Benutzers.
[ -n "${DBUS_SESSION_BUS_ADDRESS:-}" ] || export DBUS_SESSION_BUS_ADDRESS=unix:path=$work/no-bus

if [ -z "${DISPLAY:-}" ]; then
    # Ein eigenes Xvfb ist ein eigener Bildschirm: nichts vom Desktop des Kontos dazu, wie in start-test-linux.sh.
    unset AT_SPI_BUS_ADDRESS XAUTHORITY WAYLAND_DISPLAY
    mkdir -m 700 "$work/runtime"
    export XDG_RUNTIME_DIR=$work/runtime
    command -v Xvfb > /dev/null || { echo "FEHLER: ohne DISPLAY braucht es Xvfb (Paket xvfb)" >&2; exit 1; }
    Xvfb -displayfd 3 -noreset -screen 0 1600x1000x24 -nolisten tcp 3> "$work/display" 2> "$work/xvfb.log" &
    xvfb=$!
    for _ in $(seq 1 150); do
        [ -s "$work/display" ] && break
        sleep 0.2
    done
    [ -s "$work/display" ] || { echo "FEHLER: Xvfb startet nicht:" >&2; cat "$work/xvfb.log" >&2; exit 1; }
    DISPLAY=:$(cat "$work/display")
    export DISPLAY
fi

# Eine Zahl aus einer flachen JSON-Datei; aus budgets.json die im Abschnitt "linux".
# Fehlt die Datei, ist es leer – das sagt der Aufrufer, statt dass set -e hier still mit 2 endet.
number() { sed -n "s/.*\"$2\": *\([0-9][0-9.]*\).*/\1/p" "$1" 2> /dev/null | head -1 || true; }
limit() { sed -n '/"linux"/,/}/p' "$budgets" | sed -n "s/.*\"$1\": *\([0-9][0-9]*\).*/\1/p" | head -1; }

failed=
problem() { echo "::error::$1"; failed=1; }
# Was nur unter Last streut: mit --report-only ein Hinweis, sonst ein Fehler.
loose() { if [ -n "$report" ]; then echo "::warning::$1 (nur berichtet)"; else problem "$1"; fi; }

# Woran ein Prozess hängt, bevor er beendet wird: je Thread, worin er wartet; mit gdb auch die Stapel.
stacks() {
    echo "--- Threads"
    for task in /proc/"$1"/task/*; do
        echo "$(basename "$task") $(cat "$task/comm" 2> /dev/null) $(awk '/^State/ {print $2}' "$task/status" 2> /dev/null) $(cat "$task/wchan" 2> /dev/null)" || true
    done
    if command -v gdb > /dev/null; then
        timeout 60 $([ "$(id -u)" = 0 ] || ! sudo -n true 2> /dev/null || echo sudo -n) \
            gdb -q -batch -p "$1" -ex 'thread apply all bt 40' 2>&1 | grep -vE '^\[New LWP|^warning|debuginfod' | head -600 || true
    fi
}

# Startet die App, wartet höchstens $1 Sekunden; nennt den Exit-Code und, was im Protokoll steht.
run() {
    local patience=$1 code=0
    shift
    rm -f "$NEXUSSSH_DATA_DIR/logs/app.log"
    "$exe" "$@" > "$work/app.out" 2>&1 &
    app=$!
    local started=$SECONDS
    while kill -0 "$app" 2> /dev/null && [ $((SECONDS - started)) -lt "$patience" ]; do sleep 0.5; done
    if kill -0 "$app" 2> /dev/null; then
        stacks "$app"
        kill -KILL "$app" 2> /dev/null || true
        wait "$app" 2> /dev/null || true
        app=
        echo "--- Ausgabe"; tail -n 40 "$work/app.out"
        echo "--- app.log"; tail -n 120 "$NEXUSSSH_DATA_DIR/logs/app.log" 2> /dev/null || true
        problem "Selbsttest $*: Die App hat sich nach $patience s nicht beendet."
        return 1
    fi
    wait "$app" || code=$?
    app=
    echo "Selbsttest $*: Exit $code nach $((SECONDS - started)) s"
    if [ -s "$NEXUSSSH_DATA_DIR/logs/app.log" ]; then
        echo "--- app.log"; tail -n 120 "$NEXUSSSH_DATA_DIR/logs/app.log"
    fi
    if [ "$code" != 0 ] || [ -s "$NEXUSSSH_DATA_DIR/logs/app.log" ]; then
        echo "--- Ausgabe"; tail -n 20 "$work/app.out"
        problem "Selbsttest $* fehlgeschlagen (Exit $code$([ -s "$NEXUSSSH_DATA_DIR/logs/app.log" ] && echo ', app.log nicht leer'))."
        return 1
    fi
}

# --- Ohne Verbindung ---

# Länger als der Wächter der App (4 min): Hängt sie, beendet sie sich selbst und sagt, wo.
if run 300 --self-test; then
    echo "Selbsttest bestanden: Die App startet, geht jede Seite, jeden Bereich und jeden Dialog durch und beendet sich ohne Ausnahme."
    measured=$NEXUSSSH_DATA_DIR/self-test/measure.json
    [ -s "$measured" ] || { problem "Der Selbsttest hat keine Messwerte geschrieben ($measured)."; exit 1; }
    start_ms=$(number "$measured" startMs)
    peak_mb=$(number "$measured" peakMb)
    # Ohne die Debug-Symbole: Sie liegen daneben, ausgeliefert werden sie nicht (wie unter Windows).
    # Bei einem Starter-Link (/usr/bin/nexusssh, ~/.local/bin/nexusssh) zählt der eigentliche Programmordner.
    app_dir=$(dirname "$(readlink -f "$exe")")
    folder_mb=$(( ($(du -sb --exclude='*.dbg' --exclude='*.pdb' "$app_dir" | cut -f1) + 1048575) / 1048576 ))
    [ -n "$start_ms" ] && [ -n "$peak_mb" ] || { problem "Der Selbsttest hat keine Messwerte geschrieben ($measured)."; exit 1; }
    echo "Start bis Fenster: $start_ms ms, Speicher (höchster, ohne WebKit): $peak_mb MB, Ordner: $folder_mb MB; leere Pfade über die aktive Sitzung: $(number "$measured" emptySessionPaths)"
    [ "$start_ms" -le "$(limit startMs)" ] || loose "Start bis Fenster über der Obergrenze ($start_ms > $(limit startMs) ms, tools/budgets.json)"
    [ "$peak_mb" -le "$(limit peakMb)" ] || problem "Speicher über der Obergrenze ($peak_mb > $(limit peakMb) MB, tools/budgets.json)"
    [ "$folder_mb" -le "$(limit folderMb)" ] || problem "Ordner über der Obergrenze ($folder_mb > $(limit folderMb) MB, tools/budgets.json)"
fi

# --- Mit Verbindung ---

# Ein Port, auf dem noch niemand lauscht, samt den beiden danach (FTP und FTPS des Testservers).
listening() { grep -qi ":$(printf '%04X' "$1") [0-9A-F:]* 0A " /proc/net/tcp /proc/net/tcp6 2> /dev/null; }
if [ -n "$server" ] && [ -z "$failed" ]; then
    port=
    for _ in $(seq 1 50); do
        candidate=$((20000 + RANDOM % 40000))
        if ! listening "$candidate" && ! listening $((candidate + 1)) && ! listening $((candidate + 2)); then
            port=$candidate
            break
        fi
    done
    [ -n "$port" ] || { problem "kein freier Port für den Testserver"; exit 1; }
    mkdir -p "$work/server-files"
    echo self-test > "$work/server-files/readme.txt"
    "$server" "$port" demo demo "$work/server-files" > "$work/server.log" 2>&1 &
    testserver=$!
    for _ in $(seq 1 100); do
        listening "$port" && break
        kill -0 "$testserver" 2> /dev/null || break
        sleep 0.1
    done
    # Lauscht ein anderer auf dem Port, wäre das nicht unser Testserver.
    if ! listening "$port" || ! kill -0 "$testserver" 2> /dev/null; then
        cat "$work/server.log"
        problem "Der Testserver lauscht nicht auf $port oder ist schon wieder beendet."
        exit 1
    fi

    if run 300 --self-test-live "$port" --self-test-flood "$lines"; then
        echo "Selbsttest mit Verbindung bestanden: verbunden, Dateiliste gelesen, eine Datei hin- und zurückgeschickt."
        flood=$NEXUSSSH_DATA_DIR/self-test/flood.json
        [ -s "$flood" ] || { problem "Der Selbsttest mit Verbindung hat das Tempo des Terminals nicht geschrieben ($flood)."; exit 1; }
        per_second=$(number "$flood" linesPerSecond)
        [ -n "$per_second" ] || { problem "Der Selbsttest mit Verbindung hat das Tempo des Terminals nicht geschrieben ($flood)."; exit 1; }
        echo "Terminal: $(number "$flood" lines) Zeilen ($(number "$flood" bytes) Bytes) in $(number "$flood" ms) ms – $per_second Zeilen/s, $(number "$flood" mbPerSecond) MB/s"
        # Eine Untergrenze weit unter dem Üblichen: Sie soll nur ein echtes Einbrechen melden.
        [ "$per_second" -ge "$(limit floodLinesPerSecond)" ] || loose "Das Terminal ist langsamer als die Marke ($per_second < $(limit floodLinesPerSecond) Zeilen/s, tools/budgets.json)"
    fi
fi

if [ -n "$failed" ]; then
    exit 1
fi

echo "Selbsttest Linux bestanden: $exe"
