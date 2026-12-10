#!/bin/bash
# Packt die veröffentlichte Linux-Fassung (publish/linux-<arch> von tools/build-linux.sh) als Archiv, DEB und RPM:
#   - x64:   NexusSSH-<version>-linux-x64.tar.gz, nexusssh_<version>_amd64.deb, nexusssh-<version>-1.x86_64.rpm
#   - arm64: NexusSSH-<version>-linux-arm64.tar.gz, nexusssh_<version>_arm64.deb, nexusssh-<version>-1.aarch64.rpm
#
# Läuft direkt unter Linux oder im selben SDK-Container wie build-linux.sh (ohne Python). Die Version kommt aus
# Directory.Build.props (wie tools/make-release.ps1 unter Windows), sofern nicht mit --version angegeben.
#
# Aufruf aus public/:
#   ./tools/package-linux.sh [--arch x64|arm64] [--input <publish/linux-<arch>>] [--dist <dist>] [--version <1.2.3>]
# Braucht: dpkg-deb, rpmbuild (Paket rpm), file, tar, gzip, md5sum, objdump/readelf und strip (für arm64-Cross: aarch64-linux-gnu-strip aus
# binutils-aarch64-linux-gnu) sowie rsvg-convert (librsvg2-bin; sonst magick/convert).
set -euo pipefail
umask 022

die() { echo "FEHLER: $*" >&2; exit 1; }

root=$(cd "$(dirname "$0")/.." && pwd)
default_out=${NexusArtifactsRoot:-${XDG_CACHE_HOME:-$HOME/.cache}/NexusSSH.build}
arch=
input=
dist=$default_out/dist
version=

while [ $# -gt 0 ]; do
    case $1 in
        --arch)
            [ $# -ge 2 ] || die "--arch braucht x64 oder arm64"
            arch=$2; shift 2
            ;;
        --input)
            [ $# -ge 2 ] || die "--input braucht einen Pfad"
            input=$2; shift 2
            ;;
        --dist)
            [ $# -ge 2 ] || die "--dist braucht einen Pfad"
            dist=$2; shift 2
            ;;
        --version)
            [ $# -ge 2 ] || die "--version braucht eine Versionsnummer"
            version=$2; shift 2
            ;;
        -h | --help) sed -n '2,/^set -euo/{/^#/s/^# \{0,1\}//p}' "$0"; exit 0 ;;
        *) die "unbekannter Schalter: $1 (siehe --help)" ;;
    esac
done

# Architektur bestimmen: aus --arch, sonst aus dem Namen des Eingabeordners (oder der ELF-Datei darin), sonst x64.
if [ -z "$arch" ]; then
    if [ -n "$input" ]; then
        case $(basename "$input") in
            *arm64* | *aarch64*) arch=arm64 ;;
            *x64* | *amd64* | *x86_64*) arch=x64 ;;
            *)
                if [ -f "$input/nexusssh" ] && command -v readelf > /dev/null \
                    && LC_ALL=C readelf -h "$input/nexusssh" 2>/dev/null | grep -q 'Machine:.*AArch64'; then
                    arch=arm64
                else
                    arch=x64
                fi
                ;;
        esac
    else
        arch=x64
    fi
fi

case $arch in
    x64)
        deb_arch=amd64
        rpm_arch=x86_64
        strip_tool=strip
        ;;
    arm64)
        deb_arch=arm64
        rpm_arch=aarch64
        if command -v aarch64-linux-gnu-strip > /dev/null; then
            strip_tool=aarch64-linux-gnu-strip
        elif [[ $(uname -m) == aarch64 || $(uname -m) == arm64 ]] && command -v strip > /dev/null; then
            strip_tool=strip
        else
            die "aarch64-linux-gnu-strip fehlt (Paket binutils-aarch64-linux-gnu)"
        fi
        ;;
    *)
        die "unbekannte Architektur '$arch' (erwartet: x64 oder arm64)"
        ;;
esac

if [ -z "$input" ]; then
    input=$default_out/publish/linux-$arch
fi

# --- Version: Parameter oder Directory.Build.props (eine Quelle der Wahrheit, wie make-release.ps1) ---
if [ -z "$version" ]; then
    props=$root/Directory.Build.props
    [ -f "$props" ] || die "$props nicht gefunden"
    version=$(sed -n 's|.*<Version>\([^<]*\)</Version>.*|\1|p' "$props" | head -1 | tr -d '[:space:]')
    [ -n "$version" ] || die "Version nicht in $props gefunden"
fi
if ! [[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    die "Version '$version' hat nicht die Form 1.2.3"
fi
echo "Version: $version ($arch / Debian: $deb_arch / RPM: $rpm_arch)"

# --- Eingaben und Werkzeuge prüfen ---
[[ -f $input/nexusssh && -f $input/nexusssh-mcp && -f $input/libnexus_core.so ]] \
    || die "In $input fehlen nexusssh, nexusssh-mcp oder libnexus_core.so – zuerst tools/build-linux.sh --arch $arch laufen lassen"
for tool in dpkg-deb rpmbuild file tar gzip md5sum "$strip_tool"; do
    command -v "$tool" > /dev/null || die "$tool fehlt"
done

packaging=$root/frontend/NexusSSH.Linux/packaging
for f in install.sh uninstall.sh nexusssh.desktop nexusssh.svg; do
    [ -f "$packaging/$f" ] || die "$packaging/$f fehlt"
done
[ -f "$root/LICENSE" ] || die "$root/LICENSE fehlt"

# Keine neuere glibc ausliefern als erlaubt (Ubuntu 24.04 = 2.39) und Architektur der Binärdateien prüfen.
bash "$root/tools/build-linux.sh" --arch "$arch" --check-glibc "$input"

# PNG-Symbole aus dem SVG rendern (48, 128, 256).
render_png() {
    local svg=$1 size=$2 target=$3
    if command -v rsvg-convert > /dev/null; then
        rsvg-convert -w "$size" -h "$size" "$svg" -o "$target"
    elif command -v magick > /dev/null; then
        magick -background none -density 384 "$svg" -resize "${size}x${size}" "$target"
    elif command -v convert > /dev/null; then
        convert -background none -density 384 "$svg" -resize "${size}x${size}" "$target"
    else
        die "weder rsvg-convert (Paket librsvg2-bin) noch magick/convert gefunden"
    fi
}

stage=$(mktemp -d)
cleanup() { rm -rf -- "${stage:?}"; }
trap cleanup EXIT

icons=$stage/icons
for size in 48 128 256; do
    mkdir -p "$icons/${size}x${size}/apps"
    render_png "$packaging/nexusssh.svg" "$size" "$icons/${size}x${size}/apps/nexusssh.png"
    chmod 644 "$icons/${size}x${size}/apps/nexusssh.png"
done
mkdir -p "$icons/scalable/apps"
install -m 644 "$packaging/nexusssh.svg" "$icons/scalable/apps/nexusssh.svg"

# --- Programmdateien ohne Debug-Symbole sammeln ---
# *.dbg und *.pdb liegen neben dem Build, gehören aber nicht in die Pakete.
app_payload=$stage/app
mkdir -p "$app_payload"
(
    cd "$input"
    for entry in *; do
        [ -e "$entry" ] || continue
        case $entry in *.dbg | *.pdb) continue ;; esac
        cp -RP --preserve=timestamps -- "$entry" "$app_payload/"
    done
)
# Einheitliche Rechte: beide Programme ausführbar, Bibliotheken und übrige Dateien 644, Ordner 755.
find "$app_payload" -type d -exec chmod 755 {} +
find "$app_payload" -type f -exec chmod 644 {} +
chmod 755 "$app_payload/nexusssh" "$app_payload/nexusssh-mcp"

mkdir -p "$dist"
dist=$(cd "$dist" && pwd)

# --- 1. Tarball: dist/NexusSSH-<v>-linux-<arch>.tar.gz ---
tar_name="NexusSSH-${version}-linux-${arch}"
tar_root=$stage/$tar_name
mkdir -p "$tar_root/app" "$tar_root/share/applications" "$tar_root/share/icons/hicolor"
cp -RP --preserve=mode,timestamps -- "$app_payload/." "$tar_root/app/"
install -m 755 "$packaging/install.sh" "$tar_root/install.sh"
install -m 755 "$packaging/uninstall.sh" "$tar_root/uninstall.sh"
install -m 644 "$root/LICENSE" "$tar_root/LICENSE"
install -m 644 "$packaging/nexusssh.desktop" "$tar_root/share/applications/nexusssh.desktop"
cp -RP --preserve=mode,timestamps -- "$icons/." "$tar_root/share/icons/hicolor/"

tar_out=$dist/${tar_name}.tar.gz
find "$tar_root" -type d -exec chmod 755 {} +
tar --owner=0 --group=0 -C "$stage" -czf "$tar_out" "$tar_name"
echo "  -> $tar_out ($(du -h "$tar_out" | cut -f1))"

# --- 2. Debian-Paket: dist/nexusssh_<v>_<deb_arch>.deb ---
deb_root=$stage/deb
mkdir -p \
    "$deb_root/DEBIAN" \
    "$deb_root/usr/bin" \
    "$deb_root/usr/lib/nexusssh" \
    "$deb_root/usr/share/applications" \
    "$deb_root/usr/share/icons/hicolor" \
    "$deb_root/usr/share/doc/nexusssh" \
    "$deb_root/usr/share/lintian/overrides" \
    "$deb_root/usr/share/man/man1"

# Programmdateien nach /usr/lib/nexusssh; separate Lizenzdateien wandern geordnet in /usr/share/doc/nexusssh/copyright
# (sonst meldet lintian extra-license-file).
(
    cd "$app_payload"
    for entry in *; do
        [ -e "$entry" ] || continue
        [ "$entry" != "licenses" ] || continue
        cp -RP --preserve=mode,timestamps -- "$entry" "$deb_root/usr/lib/nexusssh/"
    done
)
# Die .NET- und Rust-Builds liefern Bibliotheken mit zusätzlichen Symbolen. Dynamische Exporte bleiben erhalten.
find "$deb_root/usr/lib/nexusssh" -type f -name '*.so' -exec "$strip_tool" --strip-unneeded {} +
ln -s ../lib/nexusssh/nexusssh "$deb_root/usr/bin/nexusssh"
install -m 644 "$packaging/nexusssh.desktop" "$deb_root/usr/share/applications/nexusssh.desktop"
cp -RP --preserve=mode,timestamps -- "$icons/." "$deb_root/usr/share/icons/hicolor/"

# Urheberrecht (DEP-5) samt den Lizenzen der eingebetteten Terminal-Bibliotheken (xterm.js).
{
    cat <<'EOF'
Format: https://www.debian.org/doc/packaging-manuals/copyright-format/1.0/
Upstream-Name: NexusSSH
Upstream-Contact: Ariazonaa <ariazonaa@users.noreply.github.com>
Source: https://github.com/Ariazonaa/NexusSSH

Files: *
Copyright: 2026 Ariazonaa
License: MIT
EOF
    sed 's/^$/./; s/^/ /' "$root/LICENSE"
    if [ -d "$app_payload/licenses" ]; then
        bundled_licenses=
        for lic in "$app_payload/licenses"/*.LICENSE.txt; do
            [ -f "$lic" ] || continue
            if [ -z "$bundled_licenses" ]; then
                echo 'Comment: Bundled terminal components'
                bundled_licenses=1
            fi
            base=$(basename "$lic" .LICENSE.txt)
            printf ' .\n %s\n' "$base"
            sed 's/^$/./; s/^/ /' "$lic"
        done
    fi
} > "$deb_root/usr/share/doc/nexusssh/copyright"
chmod 644 "$deb_root/usr/share/doc/nexusssh/copyright"

# Komprimiertes Changelog für ein Paket ohne Debian-Revisionsnummer.
changelog_date=$(date -Ru)
cat <<EOF | gzip -9n > "$deb_root/usr/share/doc/nexusssh/changelog.gz"
nexusssh (${version}) unstable; urgency=medium

  * Upstream release ${version}.

 -- Ariazonaa <ariazonaa@users.noreply.github.com>  ${changelog_date}
EOF
chmod 644 "$deb_root/usr/share/doc/nexusssh/changelog.gz"

# Die vorgefertigten Laufzeitpakete für SkiaSharp und Native AOT binden diese Komponenten statisch ein.
# Die Ausnahme gilt nur für die gemeldete Komponente in der jeweiligen Datei.
cat <<'EOF' > "$deb_root/usr/share/lintian/overrides/nexusssh"
# SkiaSharp NativeAssets für Linux enthält die Bild- und Schriftbibliotheken.
nexusssh: embedded-library freetype [usr/lib/nexusssh/libSkiaSharp.so]
nexusssh: embedded-library libjpeg [usr/lib/nexusssh/libSkiaSharp.so]
nexusssh: embedded-library libpng [usr/lib/nexusssh/libSkiaSharp.so]
# Die .NET-Laufzeit liefert zlib im Native-AOT-Programm.
nexusssh: embedded-library zlib [usr/lib/nexusssh/nexusssh]
EOF
chmod 644 "$deb_root/usr/share/lintian/overrides/nexusssh"

# Knappe Handbuchseite zu /usr/bin/nexusssh (vermeidet lintian no-manual-page).
cat <<EOF | gzip -9n > "$deb_root/usr/share/man/man1/nexusssh.1.gz"
.TH NEXUSSSH 1 "$(date -u +%Y-%m-%d)" "NexusSSH ${version}" "User Commands"
.SH NAME
nexusssh \- SSH and SFTP client with terminal and file browser
.SH SYNOPSIS
.B nexusssh
[\fIURL\fR]
.SH DESCRIPTION
NexusSSH is a graphical SSH, SFTP and FTP client with a tabbed and split terminal,
file browser, transfer queue, port forwarding and server overview.
.SH FILES
.TP
.I ~/.local/share/NexusSSH
User profiles, settings, host keys and logs (override with \fBNEXUSSSH_DATA_DIR\fR).
.SH SEE ALSO
https://github.com/Ariazonaa/NexusSSH
EOF
chmod 644 "$deb_root/usr/share/man/man1/nexusssh.1.gz"

# Einheitliche Rechte im gesamten Paketbaum.
find "$deb_root" -type d -exec chmod 755 {} +

installed_kb=$(du -sk "$deb_root/usr" | cut -f1)
# glibc ist auch direkt nötig: Der Rust-Kern aus dem Noble-Build lädt Symbole von glibc 2.39.
cat <<EOF > "$deb_root/DEBIAN/control"
Package: nexusssh
Version: ${version}
Section: net
Priority: optional
Architecture: ${deb_arch}
Maintainer: Ariazonaa <ariazonaa@users.noreply.github.com>
Homepage: https://github.com/Ariazonaa/NexusSSH
Installed-Size: ${installed_kb}
Depends: libwebkit2gtk-4.1-0, libgtk-3-0, libfontconfig1, libx11-6, libice6, libsm6, libc6 (>= 2.39)
Recommends: libcanberra0, gnome-keyring | kwalletmanager, libpoppler-glib8
Suggests: libwpewebkit-2.0-1
Description: SSH and SFTP client with terminal and file browser
 NexusSSH is a desktop SSH, SFTP and FTP client with tabbed and split
 terminals, dual-pane file browser, transfer queue, port forwarding,
 server resource monitor and saved commands.
EOF
chmod 644 "$deb_root/DEBIAN/control"

# Prüfsummen der installierten Dateien (erwartet lintian).
(
    cd "$deb_root"
    find usr -type f -print0 | LC_ALL=C sort -z | xargs -0 md5sum > DEBIAN/md5sums
)
chmod 644 "$deb_root/DEBIAN/md5sums"

deb_out=$dist/nexusssh_${version}_${deb_arch}.deb
dpkg-deb -Zxz --root-owner-group --build "$deb_root" "$deb_out" > /dev/null
echo "  -> $deb_out ($(du -h "$deb_out" | cut -f1))"

# --- 3. RPM-Paket: dist/nexusssh-<v>-1.<rpm_arch>.rpm ---
# Dieselben Programmdateien, Starter, Desktop-Datei, Symbole und Handbuchseite wie im DEB.
# RPM verfolgt die Lizenzen separat. Private Bibliotheken sind keine systemweiten Anbieter.
cat > "$stage/nexusssh.spec" <<'EOF'
%global debug_package %{nil}
%global _build_id_links none
%global __provides_exclude_from ^/usr/lib/nexusssh/
%global _licensedir /usr/share/licenses

Name: nexusssh
Version: %{nexus_version}
Release: 1
Summary: SSH and SFTP client with terminal and file browser
License: MIT
URL: https://github.com/Ariazonaa/NexusSSH

# Zur Laufzeit geladene Bibliotheken, deren Paketnamen sich je nach Distribution unterscheiden.
Requires: libwebkit2gtk-4.1.so.0()(64bit)
Requires: libgtk-3.so.0()(64bit)
Requires: libfontconfig.so.1()(64bit)
Requires: libX11.so.6()(64bit)
Requires: libICE.so.6()(64bit)
Requires: libSM.so.6()(64bit)
Requires: glibc >= 2.39
# Avalonia braucht auch auf einer Minimalinstallation eine Standardschrift.
Requires: (dejavu-sans-fonts or dejavu-fonts)
Recommends: libcanberra-gtk3.so.0()(64bit)
Recommends: (gnome-keyring or /usr/bin/kwalletd6)
Recommends: libpoppler-glib.so.8()(64bit)

%description
NexusSSH is a desktop SSH, SFTP and FTP client with tabbed and split
terminals, dual-pane file browser, transfer queue, port forwarding,
server resource monitor and saved commands.

%install
mkdir -p "%{buildroot}/usr/lib" "%{buildroot}/usr/share" "%{buildroot}%{_licensedir}/%{name}"
cp -a "%{deb_payload}/usr/bin" "%{buildroot}/usr/"
cp -a "%{deb_payload}/usr/lib/nexusssh" "%{buildroot}/usr/lib/"
cp -a "%{deb_payload}/usr/share/applications" "%{deb_payload}/usr/share/icons" \
    "%{deb_payload}/usr/share/man" "%{buildroot}/usr/share/"
install -m 644 "%{source_license}" "%{buildroot}%{_licensedir}/%{name}/LICENSE"
for license in "%{bundled_licenses}/"*.LICENSE.txt; do
    [ -f "$license" ] || continue
    install -m 644 "$license" "%{buildroot}%{_licensedir}/%{name}/"
done

%files
%license %{_licensedir}/%{name}/
/usr/bin/nexusssh
/usr/lib/nexusssh/
/usr/share/applications/nexusssh.desktop
/usr/share/icons/hicolor/*/apps/nexusssh.*
/usr/share/man/man1/nexusssh.1*

%changelog
* %{rpm_changelog_date} Ariazonaa <ariazonaa@users.noreply.github.com> - %{version}-%{release}
- Upstream release %{version}.
EOF

rpmbuild -bb --target "$rpm_arch" --define "_topdir $stage/rpm" \
    --define "nexus_version $version" --define "deb_payload $deb_root" \
    --define "rpm_changelog_date $(LC_ALL=C date -u '+%a %b %d %Y')" \
    --define "source_license $root/LICENSE" --define "bundled_licenses $app_payload/licenses" \
    --define "__strip $(command -v "$strip_tool")" "$stage/nexusssh.spec"
rpm_name=nexusssh-$version-1.$rpm_arch.rpm
rpm_out=$dist/$rpm_name
install -m 644 "$stage/rpm/RPMS/$rpm_arch/$rpm_name" "$rpm_out"
echo "  -> $rpm_out ($(du -h "$rpm_out" | cut -f1))"

echo "Fertig. Pakete in: $dist"
