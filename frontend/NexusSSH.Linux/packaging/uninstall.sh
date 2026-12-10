#!/bin/bash
# Entfernt die Dateien und leeren Ordner, die install.sh angelegt hat. App-Daten bleiben erhalten.
# Aufruf: uninstall.sh [--quiet]
set -euo pipefail

die() { echo "${0##*/}: $*" >&2; exit 1; }

init_paths() {
    local home_input=${HOME:-} share_input=${XDG_DATA_HOME:-} data_override=${NEXUSSSH_DATA_DIR:-}
    local override_path
    [[ $home_input == /* && $home_input != *$'\n'* && -d $home_input ]] || die "HOME must be an absolute directory"
    home=$(realpath -ms -- "$home_input")
    [[ $home != / && $home == "$(realpath -m -- "$home_input")" ]] || die "unsafe HOME: $home_input"

    [[ $share_input == /* ]] || share_input=$home/.local/share
    [[ $share_input != *$'\n'* ]] || die "XDG_DATA_HOME must not contain a newline"
    share=$(realpath -ms -- "$share_input")
    [[ $share != / && $share == "$(realpath -m -- "$share_input")" ]] || die "unsafe XDG_DATA_HOME: $share_input"

    lib=$home/.local/lib/nexusssh
    bin=$home/.local/bin
    apps=$share/applications
    icons=$share/icons/hicolor
    manifest=$lib/installed-files
    default_data=$home/.local/share/NexusSSH
    data=$share/NexusSSH
    protected_data=("$default_data" "$data" "$(realpath -m -- "$default_data")" "$(realpath -m -- "$data")")
    if [[ -n $data_override ]]; then
        override_path=$(realpath -m -- "$data_override")
        protected_data+=("$override_path")
    fi

    # Beide Skripte sperren dasselbe HOME, ohne dafür eine Datei anlegen oder löschen zu müssen.
    exec {install_lock}< "$home"
    flock -x "$install_lock"
}

safe_path() {
    local path=$1 protected
    [[ $path == /* && $path != / && $path != *$'\n'* && $path == "$(realpath -ms -- "$path")" ]] \
        || die "unsafe installation path: $path"
    for protected in "${protected_data[@]}"; do
        if [[ $protected == / || $path == "$protected" || $path == "$protected/"* ]]; then
            die "refusing to touch app data: $path"
        fi
    done
    # Den letzten Bestandteil prüft der Aufrufer: Der Starter ist absichtlich ein symbolischer Link.
    local parent=${path%/*}
    parent=${parent:-/}
    [[ $parent == "$(realpath -m -- "$parent")" ]] || die "symbolic link in installation path: $path"
}

check_entry() {
    local kind=$1 path=$2
    safe_path "$path"
    case $kind in
        d)
            case $path in
                "$home/.local"|"$home/.local/lib"|"$lib"|"$lib/"*|"$bin"|"$share"|"$apps"|"$share/icons"|"$icons"|\
                "$icons/48x48"|"$icons/48x48/apps"|"$icons/128x128"|"$icons/128x128/apps"|\
                "$icons/256x256"|"$icons/256x256/apps"|"$icons/scalable"|"$icons/scalable/apps") ;;
                *) die "unexpected installation directory: $path" ;;
            esac
            [[ ! -L $path && ( ! -e $path || -d $path ) ]] || die "installation directory changed: $path"
            ;;
        f)
            case $path in
                "$lib/"*|"$apps/nexusssh.desktop"|"$icons/48x48/apps/nexusssh.png"|"$icons/128x128/apps/nexusssh.png"|\
                "$icons/256x256/apps/nexusssh.png"|"$icons/scalable/apps/nexusssh.svg") ;;
                *) die "unexpected installation file: $path" ;;
            esac
            [[ $path != "$manifest" && ! -L $path && ( ! -e $path || -f $path ) ]] || die "installation file changed: $path"
            ;;
        l)
            [[ $path == "$bin/nexusssh" ]] || die "unexpected launcher: $path"
            if [[ -e $path || -L $path ]]; then
                [[ -L $path && $(readlink -- "$path") == "$lib/nexusssh" ]] || die "launcher changed: $path"
            fi
            ;;
        c|s)
            [[ $path == "$apps/mimeinfo.cache" && ! -L $path && ( ! -e $path || -f $path ) ]] \
                || die "desktop cache changed: $path"
            ;;
        *) die "unknown entry in the installation manifest: $kind" ;;
    esac
}

remove_entry() {
    local kind=$1 path=$2 contents
    check_entry "$kind" "$path"
    case $kind in
        d) rmdir -- "$path" 2> /dev/null || true ;;
        f|l) rm -f -- "$path" ;;
        c|s)
            # Den Desktop-Index erst nach dem Entfernen der .desktop-Datei neu aufbauen.
            if [[ -f $path ]]; then
                if command -v update-desktop-database > /dev/null; then
                    update-desktop-database -q "$apps" || true
                fi
                if [[ $kind == c && -f $path ]] && contents=$(< "$path"); then
                    # Den von uns erzeugten Index nur löschen, wenn er keine fremden Zuordnungen enthält.
                    case $contents in
                        '[MIME Cache]'|$'[MIME Cache]\nx-scheme-handler/ssh=nexusssh.desktop;') rm -f -- "$path" ;;
                    esac
                fi
            fi
            ;;
    esac
}

uninstall_nexusssh() {
    local line kind path i header uninstaller=
    local entries=()
    safe_path "$manifest"
    [[ -d $lib && ! -L $lib && -f $manifest && ! -L $manifest ]] \
        || die "$lib does not contain an installation from install.sh"

    # Alles vor der ersten Änderung prüfen. Für ein benutzerdefiniertes XDG_DATA_HOME denselben Wert wie beim Einrichten verwenden.
    {
        IFS= read -r header
        [[ $header == "share $share" ]] || die "installation manifest does not match XDG_DATA_HOME used for this run"
        while IFS= read -r line || [[ -n $line ]]; do
            [[ ${line:1:1} == ' ' ]] || die "invalid installation manifest"
            kind=${line:0:1}
            path=${line:2}
            check_entry "$kind" "$path"
            if [[ $line == "f $lib/uninstall.sh" ]]; then uninstaller=1; fi
            entries+=("$line")
        done
    } < "$manifest"
    [[ -n $uninstaller ]] || die "installation manifest is incomplete"

    for kind in f l c s; do
        for line in "${entries[@]}"; do
            [[ $line != "f $lib/uninstall.sh" ]] || continue
            [[ ${line:0:1} != "$kind" ]] || remove_entry "$kind" "${line:2}"
        done
    done
    remove_entry f "$lib/uninstall.sh"
    safe_path "$manifest"
    rm -f -- "$manifest"
    for ((i = ${#entries[@]} - 1; i >= 0; i--)); do
        line=${entries[$i]}
        [[ ${line:0:1} != d ]] || remove_entry d "${line:2}"
    done
}

if [[ ${BASH_SOURCE[0]} == "$0" ]]; then
    case ${1:-} in
        '') ;;
        --quiet) [[ $# == 1 ]] || die "usage: uninstall.sh [--quiet]" ;;
        -h|--help) echo "Usage: uninstall.sh [--quiet]"; exit 0 ;;
        *) die "usage: uninstall.sh [--quiet]" ;;
    esac
    init_paths
    uninstall_nexusssh
    [[ ${1:-} == --quiet ]] || echo "NexusSSH was removed. Your app data stays in $data."
fi
