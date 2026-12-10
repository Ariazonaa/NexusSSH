#!/bin/bash
# Baut NexusSSH für Linux (linux-x64 oder linux-arm64 als Cross-Build) im Container mcr.microsoft.com/dotnet/sdk:10.0-noble
# (Ubuntu 24.04): den Rust-Kern (libnexus_core.so, --release), die Avalonia-Oberfläche (nexusssh) und nexusssh-mcp als
# Native-AOT-Build. Für linux-x64 startet das Ergebnis anschließend zur Probe ohne Bildschirm; für linux-arm64 auf x64 wird
# diese Probe übersprungen. Gedacht für Verteilungen ab der glibc von Ubuntu 24.04 (2.39).
#
# Aufruf aus public/:   ./tools/build-linux.sh [--arch x64|arm64]
#                       ./tools/build-linux.sh --check-glibc [--arch x64|arm64] <ordner>
#                       ./tools/build-linux.sh --setup-arm64-cross
# Ausgabe:              <NexusArtifactsRoot>/publish/linux-<arch>
#                       (Standard: $XDG_CACHE_HOME/NexusSSH.build, sonst ~/.cache/NexusSSH.build)
# Braucht docker; Rust (rustup) und die AOT-Werkzeuge (clang, zlib bzw. arm64-Cross-Toolchain) holt sich der Container selbst.
# Rust-Toolchain und NuGet-Pakete liegen im Ausgabeordner und werden bei späteren Läufen wiederverwendet.
set -euo pipefail

# Der Tag ist festgelegt: "10.0" schwimmt auf eine neuere Basis, mit neuerer glibc, und das Ergebnis liefe dann nicht mehr auf Ubuntu 24.04.
image=mcr.microsoft.com/dotnet/sdk:10.0-noble
# Höchste glibc-Version, die das Ergebnis verlangen darf (Ubuntu 24.04 hat 2.39).
glibc_max=${NEXUS_GLIBC_MAX:-2.39}

# Die Obergrenze darf nur eine Version sein; sonst ließe sich die Prüfung unten still ausschalten.
if ! [[ $glibc_max =~ ^[0-9]+\.[0-9]+$ ]]; then
    echo "FEHLER: NEXUS_GLIBC_MAX muss eine Version wie 2.39 sein, nicht \"$glibc_max\"" >&2
    exit 1
fi
[ "$glibc_max" = 2.39 ] || echo "HINWEIS: glibc-Obergrenze ist $glibc_max statt der üblichen 2.39 (NEXUS_GLIBC_MAX)"

# Richtet Ubuntu-Multiarch für arm64-Cross-Builds ein (ports.ubuntu.com nur für arm64, bestehende Quellen auf amd64
# festgelegt) und installiert die Werkzeuge für Rust (aarch64-linux-gnu-gcc) und Native AOT (clang, lld, arm64-Sysroot).
setup_arm64_cross() {
    local os_id="" codename="" dpkg_arch="" f
    if [ "$(id -u)" -ne 0 ]; then
        echo "FEHLER: --setup-arm64-cross braucht root-Rechte" >&2
        return 1
    fi
    if [ -r /etc/os-release ]; then
        os_id=$(. /etc/os-release && printf '%s' "${ID:-}")
        codename=$(. /etc/os-release && printf '%s' "${VERSION_CODENAME:-}")
    fi
    if [ "$os_id" != "ubuntu" ] || [ -z "$codename" ] || [ ! -r /usr/share/keyrings/ubuntu-archive-keyring.gpg ]; then
        echo "FEHLER: --setup-arm64-cross unterstützt nur Ubuntu (gefunden: ${os_id:-unbekannt} ${codename:-ohne Codename})" >&2
        return 1
    fi
    dpkg_arch=$(dpkg --print-architecture)
    if [ "$dpkg_arch" != "amd64" ]; then
        echo "FEHLER: --setup-arm64-cross ist nur für amd64-Hosts/Container gedacht (gefunden: $dpkg_arch)" >&2
        return 1
    fi

    dpkg --add-architecture arm64

    # Bestehende Quellen ohne Architektur-Angabe auf amd64 festlegen, damit archive.ubuntu.com & Co. bei apt-get update
    # nicht mit 404 nach arm64-Paketen suchen. Eigene arm64-Quelle auslassen.
    for f in /etc/apt/sources.list.d/*.sources; do
        [ -f "$f" ] || continue
        [ "$(basename "$f")" = "ubuntu-arm64.sources" ] && continue
        (
            tmp=$(mktemp)
            trap 'rm -f "$tmp"' EXIT
            awk '
                BEGIN { RS = ""; ORS = "\n\n" }
                {
                    low = tolower($0)
                    if (low ~ /(^|\n)types:[ \t]*([^\n]*[ \t])?deb([ \t\n]|$)/ && low !~ /(^|\n)architectures:/) {
                        print $0 "\nArchitectures: amd64"
                    } else {
                        print $0
                    }
                }
            ' "$f" > "$tmp"
            if ! cmp -s "$f" "$tmp"; then
                cat "$tmp" > "$f"
            fi
        )
    done

    for f in /etc/apt/sources.list /etc/apt/sources.list.d/*.list; do
        [ -f "$f" ] || continue
        (
            tmp=$(mktemp)
            trap 'rm -f "$tmp"' EXIT
            awk '
                /^[ \t]*deb[ \t]+\[([^]]*[ \t])?arch[+-]?=/ { print; next }
                /^[ \t]*deb[ \t]+\[/ { sub(/\[/, "[arch=amd64 "); print; next }
                /^[ \t]*deb[ \t]+/ { sub(/^([ \t]*deb)[ \t]+/, "&[arch=amd64] "); print; next }
                { print }
            ' "$f" > "$tmp"
            if ! cmp -s "$f" "$tmp"; then
                cat "$tmp" > "$f"
            fi
        )
    done

    cat > /etc/apt/sources.list.d/ubuntu-arm64.sources <<EOF
Types: deb
URIs: http://ports.ubuntu.com/ubuntu-ports/
Suites: ${codename} ${codename}-updates ${codename}-security
Components: main universe
Architectures: arm64
Signed-By: /usr/share/keyrings/ubuntu-archive-keyring.gpg
EOF
    chmod 644 /etc/apt/sources.list.d/ubuntu-arm64.sources

    apt-get update -qq
    DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends \
        clang lld gcc-aarch64-linux-gnu g++-aarch64-linux-gnu binutils-aarch64-linux-gnu \
        libc6-dev:arm64 zlib1g-dev:arm64 >/dev/null
}

# Läuft das Ergebnis auf Ubuntu 24.04? Keine ELF-Datei in <ordner> darf eine neuere glibc verlangen als $glibc_max
# (Versionen werden als Versionen verglichen: 2.4 ist älter als 2.39), und jede ELF-Datei muss zur erwarteten Architektur
# passen. nexusssh, nexusssh-mcp und libnexus_core.so müssen geprüft sein und eine Version nennen; fehlt das Werkzeug oder
# scheitert es an einer Datei, ist das ein Fehler – nie "braucht nichts".
check_glibc() {
    local dir=$1 target_arch=${2:-x64} f name out need bad=0 checked=" "
    local host_arch inspect_tool inspect_mode readelf_tool="" expected_machine="" machine=""
    host_arch=$(uname -m)

    if [ "$target_arch" = "arm64" ]; then
        expected_machine="AArch64"
        if command -v aarch64-linux-gnu-objdump > /dev/null; then
            inspect_tool=aarch64-linux-gnu-objdump
            inspect_mode=objdump
        elif [[ $host_arch == aarch64 || $host_arch == arm64 ]] && command -v objdump > /dev/null; then
            inspect_tool=objdump
            inspect_mode=objdump
        elif command -v aarch64-linux-gnu-readelf > /dev/null; then
            inspect_tool=aarch64-linux-gnu-readelf
            inspect_mode=readelf
        elif command -v readelf > /dev/null; then
            inspect_tool=readelf
            inspect_mode=readelf
        else
            echo "FEHLER: weder aarch64-linux-gnu-objdump noch readelf gefunden, die glibc-Prüfung für arm64 ist nicht möglich" >&2
            return 1
        fi
    else
        expected_machine="X86-64"
        if [ "$host_arch" = "x86_64" ] && command -v objdump > /dev/null; then
            inspect_tool=objdump
            inspect_mode=objdump
        elif command -v x86_64-linux-gnu-objdump > /dev/null; then
            inspect_tool=x86_64-linux-gnu-objdump
            inspect_mode=objdump
        elif command -v objdump > /dev/null; then
            inspect_tool=objdump
            inspect_mode=objdump
        elif command -v readelf > /dev/null; then
            inspect_tool=readelf
            inspect_mode=readelf
        else
            echo "FEHLER: objdump fehlt, die glibc-Prüfung ist nicht möglich" >&2
            return 1
        fi
    fi

    if command -v aarch64-linux-gnu-readelf > /dev/null; then
        readelf_tool=aarch64-linux-gnu-readelf
    elif command -v readelf > /dev/null; then
        readelf_tool=readelf
    fi

    for f in "$dir"/*; do
        [ -f "$f" ] || continue
        name=$(basename "$f")
        case $name in *.dbg) continue ;; esac   # nur Debug-Symbole, nichts, was geladen wird (objdump -T scheitert daran)
        [ "$(head -c 4 "$f" | tail -c 3)" = ELF ] || continue
        if [ -n "$readelf_tool" ]; then
            machine=$(LC_ALL=C "$readelf_tool" -h "$f" 2>/dev/null | sed -n 's/^[ \t]*Machine:[ \t]*//p' | head -1 || true)
            if [ -n "$machine" ] && [[ $machine != *"$expected_machine"* ]]; then
                echo "FEHLER: $name hat ELF-Architektur \"$machine\", erwartet wird $expected_machine ($target_arch)" >&2
                bad=1
                continue
            fi
        fi
        if [ "$inspect_mode" = "objdump" ]; then
            if ! out=$("$inspect_tool" -T "$f" 2>&1); then
                echo "FEHLER: $inspect_tool scheitert an $name: $out" >&2
                bad=1
                continue
            fi
        else
            if ! out=$("$inspect_tool" -W --dyn-syms "$f" 2>&1); then
                echo "FEHLER: $inspect_tool scheitert an $name: $out" >&2
                bad=1
                continue
            fi
        fi
        need=$(printf '%s\n' "$out" | { grep -o 'GLIBC_[0-9.]*' || true; } | sed 's/^GLIBC_//' | sort -V | tail -1)
        echo "glibc ($target_arch): $name braucht ${need:-nichts} (erlaubt bis $glibc_max)"
        if [ -n "$need" ]; then
            checked="$checked$name "
            if [ "$(printf '%s\n%s\n' "$need" "$glibc_max" | sort -V | tail -1)" != "$glibc_max" ]; then
                echo "FEHLER: $name verlangt GLIBC_$need, erlaubt ist höchstens GLIBC_$glibc_max" >&2
                bad=1
            fi
        fi
    done
    for name in nexusssh nexusssh-mcp libnexus_core.so; do
        case $checked in
            *" $name "*) ;;
            *) echo "FEHLER: $name wurde nicht geprüft (keine ELF-Datei oder ohne glibc-Version)" >&2; bad=1 ;;
        esac
    done
    return $bad
}

arch=
mode=host
check_dir=

while [ $# -gt 0 ]; do
    case $1 in
        --arch)
            [ $# -ge 2 ] || { echo "FEHLER: --arch braucht x64 oder arm64" >&2; exit 1; }
            arch=$2
            shift 2
            ;;
        --in-container)
            mode=container
            shift
            ;;
        --setup-arm64-cross)
            mode=setup-arm64-cross
            shift
            ;;
        --check-glibc)
            mode=check-glibc
            shift
            ;;
        -h | --help)
            sed -n '2,/^set -euo/{/^#/s/^# \{0,1\}//p}' "$0"
            exit 0
            ;;
        -*)
            echo "FEHLER: unbekannter Schalter: $1 (siehe --help)" >&2
            exit 1
            ;;
        *)
            if [ "$mode" = "check-glibc" ] && [ -z "$check_dir" ]; then
                check_dir=$1
                shift
            else
                echo "FEHLER: unbekannter Schalter: $1 (siehe --help)" >&2
                exit 1
            fi
            ;;
    esac
done

if [ "$mode" = "setup-arm64-cross" ]; then
    setup_arm64_cross
    exit 0
fi

if [ "$mode" = "check-glibc" ]; then
    [ -n "$check_dir" ] || { echo "FEHLER: Aufruf: --check-glibc [--arch x64|arm64] <ordner>" >&2; exit 1; }
    [ -d "$check_dir" ] || { echo "FEHLER: Ordner nicht gefunden: $check_dir" >&2; exit 1; }
    if [ -z "$arch" ]; then
        case $(basename "$check_dir") in
            *arm64* | *aarch64*) arch=arm64 ;;
            *) arch=x64 ;;
        esac
    fi
    case $arch in
        x64 | arm64) ;;
        *) echo "FEHLER: unbekannte Architektur \"$arch\" (erwartet: x64 oder arm64)" >&2; exit 1 ;;
    esac
    check_glibc "$check_dir" "$arch"
    exit
fi

arch=${arch:-x64}
case $arch in
    x64 | arm64) ;;
    *) echo "FEHLER: unbekannte Architektur \"$arch\" (erwartet: x64 oder arm64)" >&2; exit 1 ;;
esac
rid="linux-$arch"

if [ "$mode" = "host" ]; then
    root=$(cd "$(dirname "$0")/.." && pwd)
    out=${NexusArtifactsRoot:-${XDG_CACHE_HOME:-$HOME/.cache}/NexusSSH.build}
    mkdir -p "$out"
    out=$(cd "$out" && pwd)
    # NEXUS_BUILD_MEMORY (z. B. 8g) begrenzt den Speicher des Containers, wenn auf dem Rechner noch anderes läuft.
    docker run --rm ${NEXUS_BUILD_MEMORY:+--memory "$NEXUS_BUILD_MEMORY"} \
        -v "$root":/src:ro -v "$out":/out \
        -e NexusArtifactsRoot=/out -e HOST_UID="$(id -u)" -e HOST_GID="$(id -g)" \
        -e NEXUS_GLIBC_MAX="$glibc_max" -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 \
        -e AVALONIA_TELEMETRY_OPTOUT=1 \
        "$image" bash /src/tools/build-linux.sh --in-container --arch "$arch"
    echo "Fertig: $out/publish/$rid"
    exit 0
fi

# --- ab hier im Container ---
export RUSTUP_HOME=/out/rustup CARGO_HOME=/out/cargo-home NUGET_PACKAGES=/out/nuget
export PATH="$CARGO_HOME/bin:$PATH"

host_arch=$(uname -m)
aot_args=()
if [ "$arch" = "arm64" ] && [[ $host_arch != aarch64 && $host_arch != arm64 ]]; then
    # Cross-Build auf x86_64: Multiarch-Sysroot + Cross-Toolchain; Host-Compiler bleibt für Cargo-Build-Skripte und Proc-Macros nötig.
    setup_arm64_cross
    DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends build-essential curl ca-certificates >/dev/null
    rust_target=aarch64-unknown-linux-gnu
    export CARGO_TARGET_AARCH64_UNKNOWN_LINUX_GNU_LINKER=aarch64-linux-gnu-gcc
    export CC_aarch64_unknown_linux_gnu=aarch64-linux-gnu-gcc
    export AR_aarch64_unknown_linux_gnu=aarch64-linux-gnu-ar
    aot_args=(
        -p:CppCompilerAndLinker=clang
        -p:LinkerFlavor=lld
        -p:SysRoot=/
        -p:TargetTriple=aarch64-linux-gnu
        -p:ObjCopyName=aarch64-linux-gnu-objcopy
    )
elif [ "$arch" = "arm64" ]; then
    # Nativer ARM64-Container: wie bei x64 reichen clang, zlib und die Host-Toolchain.
    apt-get update -qq
    DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends clang zlib1g-dev build-essential curl ca-certificates >/dev/null
    rust_target=aarch64-unknown-linux-gnu
else
    if [ "$host_arch" != "x86_64" ]; then
        echo "FEHLER: linux-x64 braucht einen x86_64-Container (gefunden: $host_arch)" >&2
        exit 1
    fi
    # Native AOT braucht clang und die zlib-Header, cargo einen Linker (cc).
    apt-get update -qq
    DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends clang zlib1g-dev build-essential curl ca-certificates >/dev/null
    rust_target=x86_64-unknown-linux-gnu
fi

if ! command -v cargo >/dev/null; then
    curl -sSf https://sh.rustup.rs | sh -s -- -y --profile minimal --default-toolchain stable >/dev/null
fi
rustup target add "$rust_target" >/dev/null

# Der Quellbaum ist schreibgeschützt eingehängt; gebaut wird aus einer Kopie (bin/obj liegen ohnehin in /out).
rm -rf /work && mkdir /work && cp -a /src/. /work/
cd /work

pub_dir="/out/publish/$rid"
rm -rf "$pub_dir"
dotnet publish frontend/NexusSSH.Linux/NexusSSH.Linux.csproj -c Release -r "$rid" --self-contained \
    "${aot_args[@]}" -o "$pub_dir"
# Das Programm, das ein KI-Programm (Claude Code …) für den MCP-Server startet; es spricht über einen Unix-Socket mit der App.
dotnet publish frontend/NexusSSH.Mcp/NexusSSH.Mcp.csproj -c Release -r "$rid" --self-contained \
    "${aot_args[@]}" -o "$pub_dir"

test -f "$pub_dir/nexusssh"
test -f "$pub_dir/nexusssh-mcp"
test -f "$pub_dir/libnexus_core.so"

# Dem Aufrufer gehören, nicht root.
chown -R "$HOST_UID:$HOST_GID" /out

check_glibc "$pub_dir" "$arch"

# Startet es auch? Der Native-AOT-Build hat eigene Einstellungen der Laufzeit, die kein Test sonst sieht.
# Ein Cross-Build für arm64 lässt sich auf einem x64-Container nicht direkt ausführen.
if [ "$arch" = "arm64" ] && [[ $host_arch != aarch64 && $host_arch != arm64 ]]; then
    echo "HINWEIS: Start-Probe (start-test-linux.sh) wird übersprungen – linux-arm64 lässt sich auf $host_arch nicht direkt starten."
    exit 0
fi

DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends \
    xvfb x11-utils dbus at-spi2-core libglib2.0-bin libfontconfig1 libx11-6 libice6 libsm6 fonts-dejavu-core >/dev/null
bash tools/start-test-linux.sh "$pub_dir/nexusssh"
