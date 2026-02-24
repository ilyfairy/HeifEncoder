#!/usr/bin/env bash
set -euo pipefail

# Run this from MSYS2 MinGW x64 shell.
# Expected layout:
#   native/src/ffmpeg
#   native/build/prefix      (nv-codec-headers installed here)
# Output:
#   native/build/ffmpeg-install

ROOT_DIR="$(cd "$(dirname "$0")/.." && pwd)"
FFMPEG_SRC="$ROOT_DIR/src/ffmpeg"
NV_PREFIX="$ROOT_DIR/build/prefix"
INSTALL_PREFIX="$ROOT_DIR/build/ffmpeg-install"
BUILD_DIR="$ROOT_DIR/build/ffmpeg-build"

mkdir -p "$BUILD_DIR" "$INSTALL_PREFIX"

cd "$FFMPEG_SRC"

# Clean configure cache if you re-run with different flags
make distclean || true

# Minimal static build:
# - libavcodec (mjpeg decoder + hevc_nvenc encoder)
# - libavutil
# - libswscale
# Disable everything else.
#
# Notes:
# - FFmpeg uses its own configure; CMake is NOT used here.
# - NVENC requires nv-codec-headers in include path.

PKG_CONFIG_PATH="$NV_PREFIX/lib/pkgconfig" \
./configure \
  --prefix="$INSTALL_PREFIX" \
  --pkg-config-flags="--static" \
  --extra-cflags="-I$NV_PREFIX/include" \
  --extra-ldflags="-L$NV_PREFIX/lib" \
  --disable-programs \
  --disable-doc \
  --disable-debug \
  --disable-shared \
  --enable-static \
  --disable-everything \
  --enable-nonfree \
  --enable-ffnvcodec \
  --enable-avcodec \
  --enable-avutil \
  --enable-swscale \
  --enable-decoder=mjpeg \
  --enable-encoder=hevc_nvenc \
  --enable-parser=mjpeg \
  --enable-protocol=file \
  --enable-nvenc \
  

# Build and install
make -j"$(nproc)"
make install

echo "FFmpeg installed to: $INSTALL_PREFIX"
