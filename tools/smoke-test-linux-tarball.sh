#!/bin/bash
# Rauchtest für das Linux-Archiv: entpackt das Tarball, installiert es mit install.sh in ein temporäres HOME, prüft die
# installierte App im Selbsttest (Xvfb, eigener Datenordner), entfernt sie mit uninstall.sh und prüft, dass nichts zurückbleibt
# außer einem vorhandenen Datenordner.
#
# Aufruf aus public/:
#   ./tools/smoke-test-linux-tarball.sh [--report-only] <Pfad zu NexusSSH-<v>-linux-x64.tar.gz>
set -euo pipefail

die() { echo "FEHLER: $*" >&2; exit 1; }

report=()
while [ $# -gt 1 ]; do
    case $1 in
        --report-only) report=(--report-only); shift ;;
        *) die "unbekannter Schalter: $1" ;;
    esac
done
tarball=${1:?Aufruf: smoke-test-linux-tarball.sh [--report-only] <tar.gz>}
[ -f "$tarball" ] || die "$tarball gibt es nicht"

tools=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
cleanup() { rm -rf -- "${work:?}"; }
trap cleanup EXIT

mkdir -p "$work/unpack" "$work/home/.local/share/NexusSSH"
echo "must-stay" > "$work/home/.local/share/NexusSSH/keep.txt"
tar -xzf "$tarball" -C "$work/unpack"

archives=("$work/unpack/"*/)
[ "${#archives[@]}" -eq 1 ] || die "statt eines Archivordners wurden ${#archives[@]} gefunden"
dir=${archives[0]%/}
[ -x "$dir/install.sh" ] || die "install.sh im ausgepackten Archiv nicht gefunden"

# Erst gewöhnlich installieren, dann mit --ssh-links darüber aktualisieren (prüft auch das Update).
env -i PATH="$PATH" HOME="$work/home" bash "$dir/install.sh"
[ ! -L "$work/home/.local/lib/nexusssh" ] && [ -x "$work/home/.local/bin/nexusssh" ] \
    || die "Starter ~/.local/bin/nexusssh fehlt nach install.sh"
[ -x "$work/home/.local/lib/nexusssh/nexusssh-mcp" ] \
    || die "nexusssh-mcp ist nach install.sh nicht ausführbar"
[ -x "$dir/app/nexusssh-mcp" ] || die "nexusssh-mcp ist im Archiv nicht ausführbar"
! grep -q '^MimeType=x-scheme-handler/ssh;' "$work/home/.local/share/applications/nexusssh.desktop" \
    || die "MimeType wurde ohne --ssh-links gesetzt"

env -i PATH="$PATH" HOME="$work/home" bash "$dir/install.sh" --ssh-links
grep -q '^MimeType=x-scheme-handler/ssh;' "$work/home/.local/share/applications/nexusssh.desktop" \
    || die "MimeType fehlt nach install.sh --ssh-links"
for icon in 48x48/apps/nexusssh.png 128x128/apps/nexusssh.png 256x256/apps/nexusssh.png scalable/apps/nexusssh.svg; do
    [ -f "$work/home/.local/share/icons/hicolor/$icon" ] || die "Symbol fehlt: $icon"
done

# Selbsttest der installierten App über den Starter (eigener Datenordner über self-test-linux.sh).
HOME="$work/home" bash "$tools/self-test-linux.sh" "${report[@]}" "$work/home/.local/bin/nexusssh"

# Deinstallieren: alles von install.sh weg, Datenordner bleibt unberührt.
env -i PATH="$PATH" HOME="$work/home" bash "$work/home/.local/lib/nexusssh/uninstall.sh"

[ "$(cat "$work/home/.local/share/NexusSSH/keep.txt")" = "must-stay" ] \
    || die "uninstall.sh hat den Datenordner berührt"
left=$(find "$work/home" -mindepth 1 ! -path "$work/home/.local" ! -path "$work/home/.local/share" \
    ! -path "$work/home/.local/share/NexusSSH" ! -path "$work/home/.local/share/NexusSSH/keep.txt")
if [ -n "$left" ]; then
    echo "Nach uninstall.sh übrig:" >&2
    echo "$left" >&2
    die "uninstall.sh hat Dateien oder Ordner zurückgelassen"
fi

# Auch fremde Dateien im Programmordner und Verweise auf andere Ordner müssen erhalten bleiben.
other_home="$work/other home"
other_lib=$other_home/.local/lib/nexusssh
other_icons=$other_home/.local/share/icons
mkdir -p "$other_home" "$work/foreign"
printf 'must-stay\n' > "$work/foreign/keep.txt"
ln -s -- "$work/foreign" "$other_home/.local"
if env -i PATH="$PATH" HOME="$other_home" bash "$dir/install.sh"; then
    die "install.sh ist einem symbolischen Link im Zielpfad gefolgt"
fi
[ "$(find "$work/foreign" -mindepth 1 -printf '%P\n')" = keep.txt ] || die "fremder Ordner wurde verändert"
unlink "$other_home/.local"
env -i PATH="$PATH" HOME="$other_home" bash "$dir/install.sh"
printf 'must-stay\n' > "$other_lib/keep.txt"
mv -- "$other_icons" "$work/saved-icons"
ln -s -- "$work/foreign" "$other_icons"
if env -i PATH="$PATH" HOME="$other_home" bash "$other_lib/uninstall.sh"; then
    die "uninstall.sh ist einem symbolischen Link im Zielpfad gefolgt"
fi
[ -x "$other_lib/nexusssh" ] || die "uninstall.sh hat trotz unsicherem Ziel bereits Dateien entfernt"
unlink "$other_icons"
mv -- "$work/saved-icons" "$other_icons"
env -i PATH="$PATH" HOME="$other_home" bash "$other_lib/uninstall.sh"
[ "$(cat "$other_lib/keep.txt")" = must-stay ] || die "fremde Datei im Programmordner wurde entfernt"
[ "$(find "$other_lib" -mindepth 1 -printf '%P\n')" = keep.txt ] || die "im Programmordner sind installierte Dateien übrig"
echo "Löschgrenzen geprüft: fremde Datei, verlinkter Zielpfad und App-Daten bleiben erhalten."

echo "Rauchtest Tarball bestanden: $tarball"
