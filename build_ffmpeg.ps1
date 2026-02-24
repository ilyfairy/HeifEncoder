param(
  [switch]$Clean,
  [switch]$Force,
  [switch]$DisableQsv,
  [switch]$DisableAmf
)

$ErrorActionPreference = 'Stop'

# One-time FFmpeg build entry.
# - Builds minimal static FFmpeg libs for NativeAOT.
# - Enables NVENC + (default) AMF/QSV.
# - Copies required .lib into HeifEncoder.NativeLib/lib.
#
# Typical usage:
#   pwsh ./build_ffmpeg.ps1
#
# Rebuild:
#   pwsh ./build_ffmpeg.ps1 -Clean
#
# Opt-out:
#   pwsh ./build_ffmpeg.ps1 -DisableQsv -DisableAmf

$root = (Resolve-Path $PSScriptRoot | Select-Object -ExpandProperty Path)
$nativeDir = Join-Path $root 'native'
$scriptDir = Join-Path $nativeDir 'scripts'

$getSources = Join-Path $scriptDir 'get_sources.ps1'
$buildFfmpeg = Join-Path $scriptDir 'build_ffmpeg_msvc.ps1'

Write-Host "=== FFmpeg 原生依赖构建 ==="
Write-Host "根目录：$root"`n

$dstLibDir = Join-Path $root 'HeifEncoder.NativeLib\lib'
$qsvEnabled = -not $DisableQsv

$libs = @('avcodec.lib', 'avutil.lib', 'swscale.lib')
if ($qsvEnabled) { $libs += 'vpl.lib' }

function Test-LibsReady([string]$dir, [string[]]$names)
{
  if (!(Test-Path $dir)) { return $false }
  foreach ($n in $names)
  {
    if (!(Test-Path (Join-Path $dir $n))) { return $false }
  }
  return $true
}

if (-not $Clean -and -not $Force)
{
  if (Test-LibsReady -dir $dstLibDir -names $libs)
  {
    Write-Host "FFmpeg .lib 已存在于：$dstLibDir"
    Write-Host "跳过(如需重编：-Clean；如需强制重跑：-Force)"
    return
  }
}

$ffPrefix = Join-Path $nativeDir 'build\ffmpeg-msvc-install'
$ffLibDir = Join-Path $ffPrefix 'lib'

# If FFmpeg has already been built (outputs exist), we can skip rebuilding and just copy.
$needBuild = $true
if (-not $Clean -and -not $Force)
{
  if (Test-LibsReady -dir $ffLibDir -names @('avcodec.lib','avutil.lib','swscale.lib'))
  {
    if (-not $qsvEnabled -or (Test-Path (Join-Path $nativeDir 'build\onevpl-install\lib\vpl.lib')))
    {
      $needBuild = $false
      Write-Host "[提示] 检测到 FFmpeg 已有构建产物，将跳过编译，仅执行复制步骤。" -ForegroundColor Yellow
    }
  }
}

if ($Clean)
{
  $buildDir = Join-Path $nativeDir 'build'
  Write-Host "[0/3] 清理旧的 native/build ..."`n
  if (Test-Path $buildDir)
  {
    Remove-Item -Recurse -Force $buildDir
  }
}

if ($needBuild)
{
  # Step 1: sources (only if missing)
  $ffmpegDir = Join-Path $nativeDir 'src\ffmpeg'
  $nvCodecDir = Join-Path $nativeDir 'src\nv-codec-headers'
  if (!(Test-Path $ffmpegDir) -or !(Test-Path $nvCodecDir))
  {
    Write-Host "[1/3] 拉取源码(FFmpeg + nv-codec-headers)..."`n
    & $getSources -Root $nativeDir -FetchOneVpl:$qsvEnabled
  }
  else
  {
    Write-Host "[1/3] 源码已存在，跳过。"`n
  }

  # Step 2: build FFmpeg
  Write-Host "[2/3] 编译 FFmpeg(MSVC)..."`n

# 如果 FFmpeg 源码目录里已经有上一次 configure/build 的痕迹(例如 config.h/ffbuild\config.mak)，
# 为避免遗留 object 导致 NativeAOT 链接时出现未解析符号，
# 这里默认对 FFmpeg 源码执行 distclean(等价于给 build_ffmpeg_msvc.ps1 传 -Clean)。
$cleanFfmpegSrc = $Clean -or (Test-Path (Join-Path $ffmpegDir 'config.h')) -or (Test-Path (Join-Path $ffmpegDir 'ffbuild\config.mak'))
if (-not $Clean -and $cleanFfmpegSrc)
{
  Write-Host "[提示] 检测到 FFmpeg 源码目录存在上次 configure/build 产物，默认执行 distclean 以避免残留对象文件。" -ForegroundColor Yellow
}

$args = @{
  Root = $root
  Clean = $cleanFfmpegSrc
}
if ($qsvEnabled) { $args.EnableQsv = $true }
if (-not $DisableAmf) { $args.FetchAmf = $true }

  & $buildFfmpeg @args
}
else
{
  Write-Host "[1/3] 跳过拉取源码(已有产物)"`n
  Write-Host "[2/3] 跳过编译 FFmpeg(已有产物)"`n
}

# Step 3: copy libs into NativeLib project
Write-Host "`n[3/3] 复制 .lib 到 HeifEncoder.NativeLib/lib ..."`n

if (!(Test-Path $ffLibDir))
{
  throw "未找到 FFmpeg 安装输出目录(lib)：$ffLibDir"
}

New-Item -ItemType Directory -Force -Path $dstLibDir | Out-Null

foreach ($lib in $libs)
{
  $src = if ($lib -eq 'vpl.lib') { Join-Path $nativeDir 'build\onevpl-install\lib\vpl.lib' } else { Join-Path $ffLibDir $lib }
  $dst = Join-Path $dstLibDir $lib
  if (Test-Path $src)
  {
    Copy-Item -Force -Path $src -Destination $dst
    Write-Host "  已复制：$lib"
  }
  else
  {
    throw "FFmpeg 输出中缺少：$src"
  }
}

Write-Host "`n完成。下一步：执行 pwsh ./HeifEncoder.NativeLib/publish.ps1 或运行 pwsh ./build.ps1"