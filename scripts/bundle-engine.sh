#!/usr/bin/env bash
# =============================================================================
#  AirMirror - bundles the GStreamer runtime next to engine/uxplay.exe
# =============================================================================
#  Run this INSIDE an "MSYS2 UCRT64" terminal, after scripts/build-engine.sh has
#  produced engine/uxplay.exe. It copies the plugins the mirroring pipeline uses
#  plus their full DLL closure into engine\, so the application no longer needs a
#  local MSYS2 install: the folder can be zipped and shipped as is.
#
#  Result: engine\uxplay.exe + engine\*.dll + engine\gstreamer-1.0\ (~190 MB).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PREFIX="${MINGW_PREFIX:-/ucrt64}"
BIN="$PREFIX/bin"
GSRC="$PREFIX/lib/gstreamer-1.0"
SCANNER="$PREFIX/libexec/gstreamer-1.0/gst-plugin-scanner.exe"
ENGINE="$ROOT/engine"

# Plugins a mirroring session needs. UxPlay refuses to start without "libav" and
# uses "level" for its audio pipeline; the rest is the H.264/audio chain and the
# Windows sinks. Encoders, DVD, OCR and image loaders are left out on purpose:
# they would double the download size for nothing.
PLUGINS="
app coreelements playback typefindfunctions videoconvertscale videorate
videoparsersbad audioparsers audioconvert audioresample audiorate
audiobuffersplit autodetect audiomixer volume alpha videobox videocrop
videofilter deinterlace d3d11 d3d12 openh264 fdkaac faad wasapi wasapi2
directsound rtp rtpmanager rtpmanagerbad udp srtp isomp4 microdns opus
opusparse alaw mulaw wavparse audiotestsrc level libav
"

if [ ! -f "$ENGINE/uxplay.exe" ]; then
    echo "engine/uxplay.exe is missing: run scripts/build-engine.sh first." >&2
    exit 1
fi

echo "==> [1/3] Copying the GStreamer plugins"
mkdir -p "$ENGINE/gstreamer-1.0"
rm -f "$ENGINE/gstreamer-1.0"/*.dll
for name in $PLUGINS; do
    if [ -f "$GSRC/libgst$name.dll" ]; then
        cp -f "$GSRC/libgst$name.dll" "$ENGINE/gstreamer-1.0/"
    else
        echo "    warning: plugin '$name' not found in $GSRC" >&2
    fi
done
cp -f "$SCANNER" "$ENGINE/" 2>/dev/null || true

echo "==> [2/3] Resolving the DLL closure"
rm -f "$ENGINE"/*.dll
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

: > "$work/seen"
: > "$work/deps"
: > "$work/queue"
ls "$ENGINE/uxplay.exe" "$ENGINE/gstreamer-1.0"/*.dll > "$work/queue"

while [ -s "$work/queue" ]; do
    file="$(head -1 "$work/queue")"
    sed -i '1d' "$work/queue"
    for dll in $("$BIN/objdump.exe" -p "$file" 2>/dev/null |
                 grep -i "DLL Name" | sed 's/.*DLL Name: //' | tr -d '\r'); do
        grep -qix "$dll" "$work/seen" && continue
        echo "$dll" >> "$work/seen"
        if [ -f "$BIN/$dll" ]; then
            echo "$dll" >> "$work/deps"
            echo "$BIN/$dll" >> "$work/queue"
        fi
    done
done

echo "==> [3/3] Copying the DLLs"
while read -r dll; do
    cp -f "$BIN/$dll" "$ENGINE/"
done < "$work/deps"

echo
echo "Done: $ENGINE ($(ls "$ENGINE"/*.dll | wc -l) DLLs, $(ls "$ENGINE/gstreamer-1.0"/*.dll | wc -l) plugins)"
echo "Ship the whole engine\\ folder next to AirMirror.exe."
