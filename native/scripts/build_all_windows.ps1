param(
  [string]$MsysBash = "C:\msys64\usr\bin\bash.exe",
  [string]$Root = (Resolve-Path "$PSScriptRoot\.." | Select-Object -ExpandProperty Path),
  [string]$CMakeGenerator = "MinGW Makefiles"
)

$ErrorActionPreference = 'Stop'

function Assert-Path([string]$p, [string]$name)
{
  if (!(Test-Path $p)) { throw "$name not found: $p" }
}

Write-Host "Native root: $Root"

# 0) Validate MSYS2
if (!(Test-Path $MsysBash))
{
  # Try auto-detect common MSYS2 locations
  $candidates = @(
    "C:\msys64\usr\bin\bash.exe",
    "C:\tools\msys64\usr\bin\bash.exe"
  )
  foreach ($c in $candidates)
  {
    if (Test-Path $c) { $MsysBash = $c; break }
  }
}

if (!(Test-Path $MsysBash))
{
  throw "MSYS2 bash not found. Install MSYS2 (https://www.msys2.org/) and then rerun: native\\scripts\\build_all_windows.ps1 -MsysBash <path-to-msys2-bash>. Expected like C:\\msys64\\usr\\bin\\bash.exe"
}

# 1) Validate sources
$ffmpegSrc = Join-Path $Root "src\ffmpeg"
$nvSrc = Join-Path $Root "src\nv-codec-headers"
Assert-Path $ffmpegSrc "FFmpeg source"
Assert-Path $nvSrc "nv-codec-headers source"

# 2) Build nv-codec-headers
$nvPrefixWin = Join-Path $Root "build\prefix"
New-Item -ItemType Directory -Force -Path $nvPrefixWin | Out-Null

# Convert to /k/... style for MSYS
$drive = (Split-Path -Qualifier $Root).TrimEnd(':')
$rest = ($Root.Substring(2)).Replace('\\','/')
$rootMsys = "/$drive$rest"

Write-Host "MSYS root: $rootMsys"

Write-Host "Building nv-codec-headers..."
& $MsysBash -lc "cd $rootMsys/src/nv-codec-headers && make PREFIX=$rootMsys/build/prefix install"

# 3) Build FFmpeg (minimal)
Write-Host "Building minimal FFmpeg (static libs)..."
& $MsysBash -lc "cd $rootMsys/src/ffmpeg && bash ../../scripts/build_ffmpeg_mingw64.sh"

Write-Host "Done. (native/shim has been removed; this script only builds nv-codec-headers + FFmpeg)"