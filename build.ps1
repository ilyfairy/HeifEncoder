param(
  [switch]$Clean,
  [switch]$DisableQsv,
  [switch]$DisableAmf
)

$ErrorActionPreference = 'Stop'

# HeifEncoder 一键构建。
# - 缺少原生依赖时，会自动编译 FFmpeg + libjpeg-turbo(native/build.ps1)
# - 发布 NativeAOT 的 HeifEncoder.dll，并复制到托管项目
# - 构建解决方案

$root = (Resolve-Path $PSScriptRoot | Select-Object -ExpandProperty Path)

Write-Host "=== HeifEncoder 一键构建 ==="
Write-Host "根目录：$root"`n

if ($DisableQsv -or $DisableAmf)
{
  Write-Host "[提示] -DisableQsv/-DisableAmf 会影响 FFmpeg 的启用项。" -ForegroundColor Yellow
}

function Test-LibsPresent([string]$dir, [string[]]$names)
{
  foreach ($n in $names)
  {
    if (!(Test-Path (Join-Path $dir $n))) { return $false }
  }
  return $true
}

function Ensure-NativeDeps([string]$dir)
{
  $ffmpegLibs = @('avcodec.lib', 'avutil.lib', 'swscale.lib')
  if (-not $DisableQsv) { $ffmpegLibs += 'vpl.lib' }
  $jpegLibs = @('turbojpeg-static.lib', 'jpeg-static.lib')

  $needFfmpeg = -not (Test-LibsPresent -dir $dir -names $ffmpegLibs)
  $needJpeg = -not (Test-LibsPresent -dir $dir -names $jpegLibs)

  if (-not $needFfmpeg -and -not $needJpeg) { return }

  Write-Host "[0/3] 检测到原生依赖缺失，开始构建 native deps ..." -ForegroundColor Yellow
  & (Join-Path $root 'native\build.ps1') -DisableQsv:$DisableQsv -DisableAmf:$DisableAmf
  if ($LASTEXITCODE -ne 0) { throw "native/build.ps1 failed" }

  $needFfmpeg = -not (Test-LibsPresent -dir $dir -names $ffmpegLibs)
  $needJpeg = -not (Test-LibsPresent -dir $dir -names $jpegLibs)
  if ($needFfmpeg -or $needJpeg)
  {
    $missing = @()
    foreach ($n in ($ffmpegLibs + $jpegLibs))
    {
      if (!(Test-Path (Join-Path $dir $n))) { $missing += $n }
    }
    throw "Native deps still missing: $($missing -join ', ')"
  }
}

$libDir = "$root\HeifEncoder.NativeLib\lib"
Ensure-NativeDeps -dir $libDir

if ($Clean)
{
  Write-Host "[1/3] 清理托管输出 ..."`n
  dotnet clean "$root\HeifEncoder.slnx" -c Release
}

# 2) 发布 NativeLib + 复制 HeifEncoder.dll 到托管项目
Write-Host "`n[2/3] 发布 HeifEncoder.NativeLib(NativeAOT)..."`n
& "$root\HeifEncoder.NativeLib\publish.ps1" -Configuration Release

# 3) 构建解决方案
Write-Host "`n[3/3] 构建解决方案 ..."`n
dotnet build "$root\HeifEncoder.slnx" -c Release

Write-Host "`n完成" 