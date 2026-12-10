#!/usr/bin/env bash
# =============================================================================
#  AirMirror - compilation du moteur AirPlay (UxPlay) sous Windows / MSYS2
# =============================================================================
#  A executer DANS un terminal "MSYS2 UCRT64" (pas MSYS, pas MINGW64).
#
#  UxPlay est distribue sous GPLv3. On compile depuis "master" (1.74+) car
#  c'est la premiere branche qui embarque son propre repondeur mDNS :
#  c'est ce qui permet au PC d'apparaitre dans "Recopie de l'ecran" de
#  l'iPhone SANS installer le Bonjour SDK d'Apple.
# =============================================================================
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD_DIR="$ROOT/build/uxplay"
SRC_DIR="$BUILD_DIR/UxPlay"
OUT_DIR="$ROOT/engine"

mkdir -p "$BUILD_DIR" "$OUT_DIR"
cd /tmp

echo "==> [1/5] Mise a jour de MSYS2"
# La toute premiere mise a jour remplace msys2-runtime : pacman ferme alors le
# terminal. C'est normal : il suffit de relancer ce script une seconde fois.
if pacman -Qu 2>/dev/null | grep -q '^msys2-runtime'; then
    echo "    msys2-runtime doit etre mis a jour : le terminal va se fermer."
    echo "    >>> RELANCEZ CE SCRIPT APRES LA FERMETURE <<<"
    pacman -Syu --noconfirm || true
    exit 0
fi
pacman -Sy --noconfirm || true
[ -d /etc/pacman.d/gnupg ] || { pacman-key --init && pacman-key --populate msys2; }

echo "==> [2/5] Installation des dependances (GStreamer, OpenSSL, libplist...)"
pacman -S --needed --noconfirm \
    git \
    mingw-w64-ucrt-x86_64-cmake \
    mingw-w64-ucrt-x86_64-ninja \
    mingw-w64-ucrt-x86_64-gcc \
    mingw-w64-ucrt-x86_64-pkgconf \
    mingw-w64-ucrt-x86_64-openssl \
    mingw-w64-ucrt-x86_64-libplist \
    mingw-w64-ucrt-x86_64-gstreamer \
    mingw-w64-ucrt-x86_64-gst-plugins-base \
    mingw-w64-ucrt-x86_64-gst-plugins-good \
    mingw-w64-ucrt-x86_64-gst-plugins-bad \
    mingw-w64-ucrt-x86_64-gst-plugins-ugly \
    mingw-w64-ucrt-x86_64-gst-libav

echo "==> [3/5] Recuperation du source UxPlay"
if [ -d "$SRC_DIR/.git" ]; then
    git -C "$SRC_DIR" fetch --depth 1 origin master
    git -C "$SRC_DIR" reset --hard origin/master
else
    rm -rf "$SRC_DIR"
    git clone --depth 1 https://github.com/FDH2/UxPlay.git "$SRC_DIR"
fi

echo "==> [4/5] Configuration + compilation (Ninja)"
cd "$SRC_DIR"
rm -rf build
cmake -S . -B build -G Ninja \
    -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_INSTALL_PREFIX=/ucrt64 \
    -DUSE_MDNS=1 \
    -DNO_MARCH_NATIVE=ON
cmake --build build --parallel

echo "==> [5/5] Copie de uxplay.exe vers engine/"
cp build/uxplay.exe "$OUT_DIR/uxplay.exe"
"$OUT_DIR/uxplay.exe" -v || true

echo
echo "Termine : $OUT_DIR/uxplay.exe"
echo "Les DLL GStreamer/OpenSSL restent dans C:\\msys64\\ucrt64\\bin :"
echo "l'application AirMirror ajoute ce dossier au PATH de uxplay.exe au demarrage."
