#!/bin/bash
# Installiert NexusSSH aus dem ausgepackten Archiv für diesen Benutzer.
# Programm und Starter liegen unter ~/.local, der Menüeintrag und die Symbole unter XDG_DATA_HOME (Vorgabe: ~/.local/share).
# Zum Entfernen ~/.local/lib/nexusssh/uninstall.sh mit demselben XDG_DATA_HOME ausführen. App-Daten bleiben erhalten.
#
# Aufruf: ./install.sh [--ssh-links]
#   --ssh-links  NexusSSH als möglichen Handler für ssh://-Links eintragen. Die App fragt vor dem Verbinden.
set -euo pipefail

here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)

require_archive_file() {
    if [[ ! -f $here/$1 || ! -r $here/$1 ]]; then
        printf 'install.sh: unpack the whole archive before installing (missing or unreadable: %s)\n' "$1" >&2
        exit 1
    fi
}

# Gemeinsame Pfadprüfung aus dem ausgepackten Archiv laden, auch beim Aktualisieren einer vorhandenen Installation.
require_archive_file uninstall.sh
source "$here/uninstall.sh"

links=
case ${1:-} in
    '') ;;
    --ssh-links) [[ $# == 1 ]] || die "usage: install.sh [--ssh-links]"; links=1 ;;
    -h|--help) sed -n '2,/^set -euo/{/^#/s/^# \{0,1\}//p}' "$0"; exit 0 ;;
    *) die "usage: install.sh [--ssh-links]" ;;
esac
init_paths

desktop_file=share/applications/nexusssh.desktop
icon_files=(48x48/apps/nexusssh.png 128x128/apps/nexusssh.png 256x256/apps/nexusssh.png scalable/apps/nexusssh.svg)
for file in app/nexusssh app/libnexus_core.so "$desktop_file"; do
    require_archive_file "$file"
done

desktop=$apps/nexusssh.desktop
cache=$apps/mimeinfo.cache
targets=("$desktop")
for relative in "${icon_files[@]}"; do
    require_archive_file "share/icons/hicolor/$relative"
    targets+=("$icons/$relative")
done
check_entry d "$lib"
check_entry l "$bin/nexusssh"
for target in "${targets[@]}"; do check_entry f "$target"; done
if [[ -n $links ]]; then check_entry c "$cache"; fi

if [[ -d $lib ]]; then
    echo "Removing the installed version first ..."
    uninstall_nexusssh
    [[ ! -e $lib ]] || die "$lib still contains other files; move them before reinstalling"
fi
for target in "$bin/nexusssh" "${targets[@]}"; do
    [[ ! -e $target && ! -L $target ]] || die "$target already exists"
done

created=()
completed=
cache_kind=
cache_touched=
manifest_created=

rollback() {
    local i entry
    [[ -z $completed ]] || return 0
    trap - EXIT
    if [[ -n $manifest_created ]]; then rm -f -- "$manifest"; fi
    for ((i = ${#created[@]} - 1; i >= 0; i--)); do
        entry=${created[$i]}
        if [[ ${entry:0:1} != d ]]; then remove_entry "${entry:0:1}" "${entry:2}"; fi
    done
    if [[ -n $cache_touched ]]; then remove_entry "$cache_kind" "$cache"; fi
    for ((i = ${#created[@]} - 1; i >= 0; i--)); do
        entry=${created[$i]}
        if [[ ${entry:0:1} == d ]]; then remove_entry d "${entry:2}"; fi
    done
}
trap rollback EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

folder() {
    local dir=$1
    [[ $dir != "$home" ]] || return 0
    check_entry d "$dir"
    [[ ! -d $dir ]] || return 0
    # Bei einem frei gewählten XDG_DATA_HOME nur den Ordner selbst anlegen. Übergeordnete Verzeichnisse gehören dem Benutzer.
    if [[ $dir == "$share" && $dir != "$home/.local/share" ]]; then
        [[ -d ${dir%/*}/ ]] || die "create the parent directory of XDG_DATA_HOME first"
    else
        folder "${dir%/*}"
    fi
    mkdir -m 755 -- "$dir"
    created+=("d $dir")
}

place() {
    local source=$1 target=$2 mode=$3
    folder "${target%/*}"
    check_entry f "$target"
    [[ ! -e $target ]] || die "$target already exists"
    # Nach dem exklusiven Anlegen merken, damit auch eine unvollständige Kopie zurückgenommen wird.
    (set -o noclobber; : > "$target")
    created+=("f $target")
    install -m "$mode" -- "$source" "$target"
}

echo "Installing NexusSSH to $lib ..."
folder "$lib"
# Das Paket enthält nur reguläre Dateien und Verzeichnisse. Jeden Eintrag einzeln vermerken.
copy_payload() {
    local source=$1 destination=$2 entry target mode
    for entry in "$source"/*; do
        target=$destination/${entry##*/}
        [[ ! -L $entry ]] || die "unexpected symbolic link in app payload: $entry"
        if [[ -d $entry ]]; then
            folder "$target"
            copy_payload "$entry" "$target"
        elif [[ -f $entry ]]; then
            mode=644
            [[ $target != "$lib/nexusssh" && $target != "$lib/nexusssh-mcp" ]] || mode=755
            place "$entry" "$target" "$mode"
        else
            die "unexpected entry in app payload: $entry"
        fi
    done
}
shopt -s dotglob nullglob
copy_payload "$here/app" "$lib"
shopt -u dotglob nullglob
place "$here/uninstall.sh" "$lib/uninstall.sh" 755

folder "$bin"
ln -s -- "$lib/nexusssh" "$bin/nexusssh"
created+=("l $bin/nexusssh")
for relative in "${icon_files[@]}"; do
    place "$here/share/icons/hicolor/$relative" "$icons/$relative" 644
done

# Exec= nutzt den vollen Pfad, auch wenn ~/.local/bin im Suchpfad des Desktops fehlt.
folder "$apps"
(set -o noclobber; : > "$desktop")
created+=("f $desktop")
exec_path=$bin/nexusssh
exec_path=${exec_path//%/%%}
exec_path=${exec_path//\\/\\\\\\\\}
exec_path=${exec_path//\"/\\\\\"}
exec_path=${exec_path//\$/\\\\\$}
exec_path=${exec_path//\`/\\\\\`}
while IFS= read -r line || [[ -n $line ]]; do
    if [[ $line == 'Exec=nexusssh %u' ]]; then
        printf 'Exec="%s" %%u\n' "$exec_path"
    else
        printf '%s\n' "$line"
    fi
done < "$here/$desktop_file" > "$desktop"
chmod 644 -- "$desktop"

if [[ -n $links ]]; then
    echo 'MimeType=x-scheme-handler/ssh;' >> "$desktop"
    if command -v update-desktop-database > /dev/null; then
        cache_kind=c
        [[ ! -f $cache ]] || cache_kind=s
        cache_touched=1
        update-desktop-database -q "$apps"
    fi
fi

(set -o noclobber; : > "$manifest")
manifest_created=1
{
    printf 'share %s\n' "$share"
    printf '%s\n' "${created[@]}"
    if [[ -n $cache_touched ]]; then printf '%s %s\n' "$cache_kind" "$cache"; fi
} > "$manifest"
completed=1

echo "Done. Start NexusSSH from the menu or with: $bin/nexusssh"
echo "Remove it again with: $lib/uninstall.sh"
