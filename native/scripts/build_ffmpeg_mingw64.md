# Build minimal FFmpeg on Windows (MSYS2 MinGW64)

This repo is Windows-only. The simplest working setup is MSYS2 MinGW-w64.

## 0) Install prerequisites

- Install MSYS2: https://www.msys2.org/
- Open **MSYS2 MinGW x64** shell (important)

Install packages:

```bash
pacman -Syu
pacman -S --needed base-devel mingw-w64-x86_64-toolchain git nasm yasm pkgconf make
```

## 1) Clone sources
From PowerShell:

```powershell
# Run this from the repo's HeifEncoder directory.
pwsh ./native/scripts/get_sources.ps1
```

## 2) Build nv-codec-headers
From **MSYS2 MinGW x64** shell:

```bash
# Run this from the repo's HeifEncoder/native directory.
cd src/nv-codec-headers
mkdir -p ../../build/prefix
make PREFIX="$(cd ../../build/prefix && pwd)" install
```

## 3) Build minimal FFmpeg
From **MSYS2 MinGW x64** shell:

```bash
cd ../ffmpeg
bash ../../scripts/build_ffmpeg_mingw64.sh
```

Outputs:
- `build/ffmpeg-install/include/...`
- `build/ffmpeg-install/lib/libavcodec.a` etc.
