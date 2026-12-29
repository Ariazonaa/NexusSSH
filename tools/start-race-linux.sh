#!/bin/bash
# Stellt die Verklemmung beim Start nach, an der die Linux-Fassung 0.8.0 bis 0.8.3 manchmal hing: GTK startet auf seinem eigenen
# Thread und hält in g_module_open die Sperre von GModule, während ein anderer Thread WebKit lädt (Sperre des Laders) und dessen
# libsoup ebenfalls g_module_open ruft. Eine kleine Bibliothek (LD_PRELOAD) hält GTK genau dazwischen drei Sekunden an: Lädt dann
# noch jemand WebKit, hängt die App immer statt selten.
#
# Aufruf:   ./tools/start-race-linux.sh <Pfad zu nexusssh>      Exit 0: startet, 1: hängt oder die Probe griff nicht
# Braucht:  cc und, was self-test-linux.sh braucht (Xvfb, WebKitGTK 4.1 ...). Schreibt nur in einen eigenen Ordner.
set -euo pipefail
exe=${1:?Aufruf: start-race-linux.sh <Pfad zu nexusssh>}
work=$(mktemp -d)
app= xvfb=
trap 'kill -KILL $app $xvfb 2> /dev/null || true; wait 2> /dev/null || true; rm -rf "$work"' EXIT

cat > "$work/slow.c" <<'C'
#define _GNU_SOURCE
#include <dlfcn.h>
#include <pthread.h>
#include <stdio.h>
#include <string.h>
#include <unistd.h>
static int seen, done;
void *dlopen(const char *file, int flags)
{
    static void *(*real)(const char *, int);
    char name[16] = "";
    Dl_info from;
    if (!real) real = (void *(*)(const char *, int))dlsym(RTLD_NEXT, "dlopen");
    pthread_getname_np(pthread_self(), name, sizeof name);
    if (!strcmp(name, "GTK3THREAD") && !__sync_lock_test_and_set(&seen, 1)) fputs("start-race: GTK seen\n", stderr);
    // Nur der Aufruf aus GModule: Da hält der Thread dessen Sperre schon. Davor lädt .NET auf demselben Thread GTK selbst.
    if (!strcmp(name, "GTK3THREAD") && dladdr(__builtin_return_address(0), &from) && from.dli_fname
        && strstr(from.dli_fname, "libgmodule") && !__sync_lock_test_and_set(&done, 1)) {
        fputs("start-race: GTK waits\n", stderr);
        sleep(3);
    }
    return real(file, flags);
}
C
cc -shared -fPIC -o "$work/slow.so" "$work/slow.c" -ldl

mkdir -p "$work/data" "$work/ssh" "$work/cache" "$work/config" "$work/share"
mkdir -m 700 "$work/runtime"
export NEXUSSSH_DATA_DIR=$work/data NEXUSSSH_SSH_DIR=$work/ssh XDG_CACHE_HOME=$work/cache XDG_CONFIG_HOME=$work/config
export XDG_DATA_HOME=$work/share XDG_RUNTIME_DIR=$work/runtime DBUS_SESSION_BUS_ADDRESS=unix:path=$work/no-bus
unset AT_SPI_BUS_ADDRESS XAUTHORITY WAYLAND_DISPLAY
Xvfb -displayfd 3 -noreset -screen 0 1600x1000x24 -nolisten tcp 3> "$work/display" 2> /dev/null &
xvfb=$!
for _ in $(seq 1 100); do [ -s "$work/display" ] && break; sleep 0.1; done
DISPLAY=:$(cat "$work/display")
export DISPLAY

LD_PRELOAD=$work/slow.so "$exe" --self-test > "$work/out" 2>&1 &
app=$!
for _ in $(seq 1 180); do kill -0 "$app" 2> /dev/null || break; sleep 0.5; done
# Angehalten wird GTK nur, solange es GModule selbst einrichtet; ist WebKit vorher geladen, ist das schon geschehen.
grep -q 'start-race: GTK seen' "$work/out" || { echo "::error::Die Probe griff nicht: GTK startete nicht über GTK3THREAD."; tail -n 20 "$work/out"; exit 1; }
if kill -0 "$app" 2> /dev/null; then
    echo "::error::Die App hängt beim Start, wenn GTK langsam ist (90 s)."
    exit 1
fi
code=0; wait "$app" || code=$?
app=
[ "$code" = 0 ] || { echo "::error::Selbsttest mit langsamem GTK: Exit $code"; tail -n 20 "$work/out"; tail -n 40 "$work/data/logs/app.log" 2> /dev/null || true; exit 1; }
echo "Start mit langsamem GTK bestanden: $exe"
