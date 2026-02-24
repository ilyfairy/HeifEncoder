param(
  [switch]$Clean,
  [switch]$Force,
  [switch]$DisableQsv,
  [switch]$DisableAmf
)

$ErrorActionPreference = 'Stop'

# 一键编译原生依赖：FFmpeg + libjpeg-turbo
# - 编译并复制 .lib 到 HeifEncoder.NativeLib/lib
#
# Usage:
#   pwsh ./native/build.ps1

$heifRoot = (Resolve-Path "$PSScriptRoot\.." | Select-Object -ExpandProperty Path)
$ff = Join-Path $heifRoot 'build_ffmpeg.ps1'
$jpeg = Join-Path $heifRoot 'native\scripts\build_libjpeg_turbo.ps1'

Write-Host "=== Native deps build ==="
Write-Host "Root: $heifRoot"`n

Write-Host "[1/2] FFmpeg..."`n
& $ff -Clean:$Clean -Force:$Force -DisableQsv:$DisableQsv -DisableAmf:$DisableAmf

Write-Host "`n[2/2] libjpeg-turbo..."`n
& $jpeg -Root $heifRoot -Clean:$Clean -Force:$Force

Write-Host "`n完成"