param(
  # Root of Intel oneVPL SDK install (or oneAPI vpl\latest). Must contain include\vpl\mfxvideo.h
  [Parameter(Mandatory = $true)][string]$VplRoot,
  [string]$Dest = "native\\build\\vpl-sdk"
)

$ErrorActionPreference = 'Stop'

function Assert-Path([string]$p, [string]$name) {
  if (!(Test-Path $p)) { throw "$name not found: $p" }
}

$repoRoot = (Resolve-Path "$PSScriptRoot\\..\\.." | Select-Object -ExpandProperty Path)
$vplRootFull = (Resolve-Path $VplRoot | Select-Object -ExpandProperty Path)
$destFull = Join-Path $repoRoot ($Dest -replace '/', '\\')

$inc = Join-Path $vplRootFull "include"
Assert-Path $inc "oneVPL include dir"
Assert-Path (Join-Path $inc "vpl\\mfxvideo.h") "oneVPL header (include\\vpl\\mfxvideo.h)"

$libCandidates = @(
  (Join-Path $vplRootFull "lib\\intel64"),
  (Join-Path $vplRootFull "lib\\x64"),
  (Join-Path $vplRootFull "lib")
)
$libDir = $libCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $libDir) { throw "oneVPL lib dir not found under: $vplRootFull" }

$lib = @(
  (Join-Path $libDir "vpl.lib"),
  (Join-Path $libDir "libvpl.lib")
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $lib) { throw "vpl.lib not found under: $libDir" }

New-Item -ItemType Directory -Force -Path (Join-Path $destFull "include") | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $destFull "lib") | Out-Null

Copy-Item -Recurse -Force -Path $inc\* -Destination (Join-Path $destFull "include")
Copy-Item -Force -Path $lib -Destination (Join-Path $destFull "lib\\vpl.lib")

Write-Host "Imported oneVPL SDK"
Write-Host "  include -> $destFull\\include"
Write-Host "  vpl.lib  -> $destFull\\lib\\vpl.lib"
Write-Host
Write-Host "Next:"
Write-Host "  native\\scripts\\build_ffmpeg_msvc.ps1 -EnableQsv -VplSdkPath '$destFull' -Clean"
