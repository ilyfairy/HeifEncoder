param(
  # 仓库根目录(包含 native/ 目录的文件夹)
  [string]$Root = (Resolve-Path "$PSScriptRoot\..\.." | Select-Object -ExpandProperty Path),

  # 源码目录
  [string]$FfmpegSrc = "native\\src\\ffmpeg",
  [string]$NvCodecHeaders = "native\\src\\nv-codec-headers\\include",
  [string]$NvCodecHeadersPrefix = "native\\build\\nv-codec-headers-install",

  # 输出目录
  [string]$Prefix = "native\\build\\ffmpeg-msvc-install",
  [string]$BuildDir = "native\\build\\ffmpeg-msvc-build",

  [ValidateSet('x64')][string]$Arch = 'x64',

  # 工具链
  [string]$VsInstallPath = "",
  [string]$GitBash = "",
  [int]$Jobs = 0,

  # 可选：AMD AMF 支持(hevc_amf)
  [string]$AmfSdkPath = "",
  [switch]$FetchAmf,
  [string]$AmfRepoDir = "native\\src\\amf",
  [string]$AmfRepoUrl = "https://github.com/GPUOpen-LibrariesAndSDKs/AMF.git",

  # 可选：Intel QSV(oneVPL / libvpl)
  [switch]$EnableQsv,
  [string]$VplSdkPath = "",
  # 默认探测路径：如果你把 oneVPL 构建/安装到了仓库内，这里会被自动发现
  [string]$VplVendoredDir = "native\\build\\onevpl-install",

  [switch]$Clean
)

$ErrorActionPreference = 'Stop'

function Write-MissingTool([string]$tool, [string]$why, [string[]]$howTo)
{
  Write-Host "[错误] 缺少工具：$tool" -ForegroundColor Red
  if ($why) { Write-Host "        用途：$why" }
  foreach ($h in $howTo) { if ($h) { Write-Host "        $h" } }
}

function Assert-Path([string]$p, [string]$name)
{
  if (!(Test-Path $p)) { throw "$name not found: $p" }
}

function Find-FirstExisting([string[]]$candidates)
{
  foreach ($c in $candidates)
  {
    if ([string]::IsNullOrWhiteSpace($c)) { continue }
    if (Test-Path $c) { return $c }
  }
  return $null
}

function Ensure-Command([string]$name, [string]$why, [string[]]$howTo)
{
  if (Get-Command $name -ErrorAction SilentlyContinue) { return }
  Write-MissingTool -tool $name -why $why -howTo $howTo
  throw "$name not found"
}

function Resolve-Rel([string]$p)
{
  $full = Join-Path $Root ($p -replace '/', '\\')
  return (Resolve-Path $full | Select-Object -ExpandProperty Path)
}

function To-GitBashPath([string]$winPath)
{
  # Convert "C:\a\b" -> "/c/a/b" (works under Git for Windows bash)
  $p = $winPath -replace '\\','/'
  if ($p -match '^([A-Za-z]):/(.*)$')
  {
    $drive = $matches[1].ToLowerInvariant()
    $rest = $matches[2]
    return "/$drive/$rest"
  }
  return $p
}

function Find-VsWhere()
{
  return Find-FirstExisting @(
    (Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\\Installer\\vswhere.exe"),
    (Join-Path $env:ProgramFiles "Microsoft Visual Studio\\Installer\\vswhere.exe")
  )
}

function Import-VsDevEnvironment([string]$vsInstall, [string]$arch)
{
  $vsDevCmd = Join-Path $vsInstall "Common7\\Tools\\VsDevCmd.bat"
  if (!(Test-Path $vsDevCmd))
  {
    throw "VsDevCmd.bat not found under: $vsInstall"
  }

  $cmd = "`"$vsDevCmd`" -no_logo -arch=$arch -host_arch=$arch && set"
  # VsDevCmd.bat may emit cmd.exe warnings when user environment variables are very long.
  # Those warnings are not key=value lines and should not be parsed. Discard stderr to keep output parseable.
  $lines = & cmd.exe /d /s /c $cmd
  foreach ($line in $lines)
  {
    $text = [string]$line
    $idx = $text.IndexOf('=')
    if ($idx -le 0) { continue }
    $key = $text.Substring(0, $idx)
    $val = $text.Substring($idx + 1)
    try { [System.Environment]::SetEnvironmentVariable($key, $val) } catch { }
  }
}

function Enter-VsDev([string]$VsInstallPathOrEmpty, [string]$arch)
{
  $install = $VsInstallPathOrEmpty
  if ([string]::IsNullOrWhiteSpace($install))
  {
    $vswhere = Find-VsWhere
    if (-not $vswhere)
    {
      Write-MissingTool -tool "vswhere.exe" -why "用于定位 Visual Studio/Build Tools" -howTo @(
        "请安装 Visual Studio(或 Build Tools)，并确保存在以下文件：",
        "  %ProgramFiles(x86)%\\Microsoft Visual Studio\\Installer\\vswhere.exe"
      )
      throw "vswhere.exe not found"
    }

    # 优先选择确实包含 MSVC 工具链的实例。
    # 注意：VS Preview/预览版需要带 -prerelease 才能被 vswhere 找到。
    $install = & $vswhere -latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath

    # 兜底：如果没有命中(例如 vswhere 行为变化/某些实例未被 latest 选中)，再做一次全量扫描。
    if ([string]::IsNullOrWhiteSpace($install))
    {
      $candidates = @(
        & $vswhere -all -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
      ) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }

      foreach ($c in $candidates)
      {
        if (Test-Path $c) { $install = $c; break }
      }
    }

    # 再兜底：非预览版(避免用户机器只有稳定版但上面被环境影响)。
    if ([string]::IsNullOrWhiteSpace($install))
    {
      $install = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    }
  }

  if ([string]::IsNullOrWhiteSpace($install) -or !(Test-Path $install))
  {
    Write-MissingTool -tool "Visual Studio" -why "需要 MSVC 工具链(cl/link/nmake)" -howTo @(
      "请安装 Visual Studio 或 Build Tools：",
      "  https://visualstudio.microsoft.com/downloads/",
      "工作负载：Desktop development with C++(使用 C++ 的桌面开发)"
    )
    throw "Visual Studio installation not found"
  }

  Import-VsDevEnvironment -vsInstall $install -arch $arch

  if (-not (Get-Command cl.exe -ErrorAction SilentlyContinue))
  {
    throw "MSVC 环境加载失败(执行 VsDevCmd 后仍找不到 cl.exe)。"
  }

  return $install
}

function Find-VplSdk(
  [string]$repoRoot,
  [string]$vplSdkPath,
  [string]$vendoredRel
)
{
  if ([string]::IsNullOrWhiteSpace($vplSdkPath) -and $env:VPL_SDK_PATH) { $vplSdkPath = $env:VPL_SDK_PATH }

  $roots = @()
  if (-not [string]::IsNullOrWhiteSpace($vplSdkPath))
  {
    $roots += (Join-Path $repoRoot ($vplSdkPath -replace '/', '\\'))
    $roots += $vplSdkPath
  }

  $roots += (Join-Path $repoRoot ($vendoredRel -replace '/', '\\'))

  $pf86 = ${env:ProgramFiles(x86)}
  if ($pf86)
  {
    $roots += (Join-Path $pf86 "Intel\\oneAPI\\vpl")
    $roots += (Join-Path $pf86 "Intel\\oneAPI\\oneVPL")
    $roots += (Join-Path $pf86 "Intel\\oneAPI")
  }
  $pf = $env:ProgramFiles
  if ($pf)
  {
    $roots += (Join-Path $pf "Intel\\oneAPI\\vpl")
    $roots += (Join-Path $pf "Intel\\oneAPI\\oneVPL")
    $roots += (Join-Path $pf "Intel\\oneAPI")
  }

  foreach ($r in $roots)
  {
    if ([string]::IsNullOrWhiteSpace($r)) { continue }
    if (!(Test-Path $r)) { continue }

    $latest = Find-FirstExisting @((Join-Path $r "latest"), (Join-Path $r "Latest"))
    $root = if ($latest) { $latest } else { $r }

    $inc = Find-FirstExisting @((Join-Path $root "include"), (Join-Path $root "Include"))
    if (-not $inc) { continue }
    $hdr = Join-Path $inc "vpl\\mfxvideo.h"
    if (!(Test-Path $hdr)) { continue }

    $libDir = Find-FirstExisting @(
      (Join-Path $root "lib\\intel64"),
      (Join-Path $root "lib\\x64"),
      (Join-Path $root "lib"),
      (Join-Path $root "Lib\\intel64"),
      (Join-Path $root "Lib\\x64"),
      (Join-Path $root "Lib")
    )
    if (-not $libDir) { continue }

    $vplLib = Find-FirstExisting @((Join-Path $libDir "vpl.lib"), (Join-Path $libDir "libvpl.lib"))
    if (-not $vplLib) { continue }

    $pkgConfigDir = Find-FirstExisting @(
      (Join-Path $root "lib\\pkgconfig"),
      (Join-Path $root "Lib\\pkgconfig")
    )

    return @{
      Root = $root
      IncludeDir = $inc
      LibDir = $libDir
      LibPath = $vplLib
      PkgConfigDir = $pkgConfigDir
    }
  }

  return $null
}

function Try-Build-VplFromSource(
  [string]$repoRoot
)
{
  # Vendored source (if present): native/src/onevpl
  $src = Join-Path $repoRoot "native\src\onevpl"
  if (!(Test-Path $src)) { return $null }

  Ensure-Command -name cmake -why "Used to build Intel oneVPL from vendored sources" -howTo @(
    "Install CMake:",
    "  https://cmake.org/download/"
  )

  $buildDir = Join-Path $repoRoot "native\build\onevpl-build"
  $installDir = Join-Path $repoRoot "native\build\onevpl-install"
  New-Item -ItemType Directory -Force -Path $buildDir | Out-Null
  New-Item -ItemType Directory -Force -Path $installDir | Out-Null

  Write-Host "oneVPL SDK not found; trying to build vendored oneVPL..." -ForegroundColor Yellow
  Write-Host "oneVPL src: $src"
  Write-Host "oneVPL build: $buildDir"
  Write-Host "oneVPL install: $installDir"

  & cmake -S "$src" -B "$buildDir" -DCMAKE_INSTALL_PREFIX="$installDir" -DCMAKE_BUILD_TYPE=Release | Out-Host
  & cmake --build "$buildDir" --config Release --target install | Out-Host

  if (Test-Path (Join-Path $installDir "include\vpl\mfxvideo.h"))
  {
    $lib = Find-FirstExisting @(
      (Join-Path $installDir "lib\vpl.lib"),
      (Join-Path $installDir "lib\libvpl.lib"),
      (Join-Path $installDir "lib\intel64\vpl.lib"),
      (Join-Path $installDir "lib\x64\vpl.lib")
    )
    if ($lib) { return $installDir }
  }

  return $null
}

function Ensure-AmfHeaderLayout([string]$amfIncludeDir)
{
  # FFmpeg configure checks for: AMF/core/Version.h
  $expected = Join-Path $amfIncludeDir "AMF\\core\\Version.h"
  if (Test-Path $expected) { return }

  $alt = Join-Path $amfIncludeDir "core\\Version.h"
  if (-not (Test-Path $alt)) { return }

  $amfWrapper = Join-Path $amfIncludeDir "AMF"
  New-Item -ItemType Directory -Force -Path $amfWrapper | Out-Null

  foreach ($dirName in @("core", "components"))
  {
    $src = Join-Path $amfIncludeDir $dirName
    $dst = Join-Path $amfWrapper $dirName
    if ((Test-Path $src) -and (-not (Test-Path $dst)))
    {
      Copy-Item -Recurse -Force -Path $src -Destination $dst
    }
  }
}

function Invoke-GitCloneWithRetry([string]$repoUrl, [string]$destDir, [int]$retries)
{
  Ensure-Command -name git -why "Used to clone sources" -howTo @(
    "Install Git for Windows:",
    "  https://git-scm.com/download/win"
  )

  for ($i = 1; $i -le $retries; $i++)
  {
    try
    {
      Write-Host "git clone (attempt $i/$retries): $repoUrl -> $destDir"
      git clone --depth 1 --single-branch --no-tags $repoUrl $destDir
      return $true
    }
    catch
    {
      if ($i -eq $retries) { return $false }
      Start-Sleep -Seconds 2
    }
  }
  return $false
}

function Get-GitBashExe([string]$explicit)
{
  if (-not [string]::IsNullOrWhiteSpace($explicit) -and (Test-Path $explicit)) { return $explicit }

  function Test-GnuBash([string]$p)
  {
    if ([string]::IsNullOrWhiteSpace($p)) { return $false }
    if (!(Test-Path $p)) { return $false }
    try
    {
      $line = (& $p --version 2>$null | Select-Object -First 1)
      return ($line -match 'GNU bash')
    }
    catch
    {
      return $false
    }
  }

  # Prefer Git for Windows bash.exe explicitly (more reliable than PATH shims).
  $preferred = @(
    "C:\\Program Files\\Git\\bin\\bash.exe",
    "C:\\Program Files\\Git\\usr\\bin\\bash.exe",
    "C:\\Program Files (x86)\\Git\\bin\\bash.exe",
    "C:\\Program Files (x86)\\Git\\usr\\bin\\bash.exe"
  )

  foreach ($p in $preferred)
  {
    if (Test-GnuBash $p) { return $p }
  }

  $fromPath = (Get-Command bash.exe -ErrorAction SilentlyContinue)
  if ($fromPath -and (Test-GnuBash $fromPath.Source)) { return $fromPath.Source }

  # Last resort: return any existing path even if version check failed.
  if ($fromPath) { return $fromPath.Source }
  return Find-FirstExisting $preferred
}

# -------------------- main --------------------

$repoRoot = (Resolve-Path $Root | Select-Object -ExpandProperty Path)

# Resolve source paths
$ffmpegSrcCandidate = Join-Path $repoRoot ($FfmpegSrc -replace '/', '\\')
$nvHdrCandidate = Join-Path $repoRoot ($NvCodecHeaders -replace '/', '\\')

if (!(Test-Path $ffmpegSrcCandidate))
{
  Write-Host "[error] FFmpeg source folder not found: $ffmpegSrcCandidate" -ForegroundColor Red
  Write-Host "        Run: pwsh native/scripts/get_sources.ps1 (or: pwsh native/build.ps1)" -ForegroundColor Yellow
  throw "FFmpeg sources missing"
}

if (!(Test-Path $nvHdrCandidate))
{
  Write-Host "[error] nv-codec-headers include folder not found: $nvHdrCandidate" -ForegroundColor Red
  Write-Host "        Run: pwsh native/scripts/get_sources.ps1 (or: pwsh native/build.ps1)" -ForegroundColor Yellow
  throw "nv-codec-headers sources missing"
}

$ffmpegSrcFull = Resolve-Path $ffmpegSrcCandidate
$nvHdrFull = Resolve-Path $nvHdrCandidate
$nvSrcDir = Split-Path -Parent $nvHdrFull
$nvSrcFull = Resolve-Path $nvSrcDir

# Outputs
$nvPrefixFull = Join-Path $repoRoot ($NvCodecHeadersPrefix -replace '/', '\\')
$prefixFull = Join-Path $repoRoot ($Prefix -replace '/', '\\')
$buildDirFull = Join-Path $repoRoot ($BuildDir -replace '/', '\\')

if ($Clean)
{
  if (Test-Path $buildDirFull) { Remove-Item -Recurse -Force $buildDirFull }
  if (Test-Path $prefixFull) { Remove-Item -Recurse -Force $prefixFull }
  if (Test-Path $nvPrefixFull) { Remove-Item -Recurse -Force $nvPrefixFull }
}

New-Item -ItemType Directory -Force -Path $nvPrefixFull | Out-Null
New-Item -ItemType Directory -Force -Path $prefixFull | Out-Null
New-Item -ItemType Directory -Force -Path $buildDirFull | Out-Null

$gitBashExe = Get-GitBashExe -explicit $GitBash
if (-not $gitBashExe)
{
  Write-MissingTool -tool "Git Bash (bash.exe)" -why "Used to run FFmpeg configure/make on Windows" -howTo @(
    "Install Git for Windows:",
    "  https://git-scm.com/download/win",
    "Or pass -GitBash <path-to-bash.exe>"
  )
  throw "Git Bash not found"
}

$jobsFinal = if ($Jobs -gt 0) { $Jobs } else { [Math]::Min(8, [Environment]::ProcessorCount) }

$vsPath = Enter-VsDev -VsInstallPathOrEmpty $VsInstallPath -arch $Arch

Write-Host "FFmpeg src: $ffmpegSrcFull"
Write-Host "nv-codec-headers src: $nvSrcFull"
Write-Host "nv-codec-headers prefix: $nvPrefixFull"
Write-Host "Install prefix: $prefixFull"
Write-Host "Build dir: $buildDirFull"
Write-Host "VsInstallPath: $vsPath"
Write-Host "Git Bash: $gitBashExe"
Write-Host "Jobs: $jobsFinal"

# Optional oneVPL
$vpl = $null
if ($EnableQsv)
{
  $vpl = Find-VplSdk -repoRoot $repoRoot -vplSdkPath $VplSdkPath -vendoredRel $VplVendoredDir
  if (-not $vpl)
  {
    $built = Try-Build-VplFromSource -repoRoot $repoRoot
    if ($built)
    {
      $vpl = Find-VplSdk -repoRoot $repoRoot -vplSdkPath $built -vendoredRel $VplVendoredDir
    }
  }

  if (-not $vpl)
  {
    Write-MissingTool -tool "Intel oneVPL SDK" -why "已启用 QSV，但未找到 oneVPL(用于 FFmpeg 的 libvpl)" -howTo @(
      "脚本已尝试从 native/src/onevpl 自动构建 oneVPL；若仍失败，请安装 Intel oneAPI oneVPL 或设置环境变量 VPL_SDK_PATH：",
      "  VPL_SDK_PATH=<包含 include\\vpl\\mfxvideo.h 与 vpl.lib 的目录>",
      "也可以显式关闭 QSV：",
      "  pwsh native/build.ps1 -DisableQsv"
    )
    throw "oneVPL SDK not found (QSV enabled)"
  }
  else
  {
    Write-Host "Enabling Intel QSV via oneVPL"
    Write-Host "oneVPL include: $($vpl.IncludeDir)"
    Write-Host "oneVPL lib:     $($vpl.LibPath)"
  }
}

# Optional AMF
if ([string]::IsNullOrWhiteSpace($AmfSdkPath) -and $env:AMF_SDK_PATH) { $AmfSdkPath = $env:AMF_SDK_PATH }

if ([string]::IsNullOrWhiteSpace($AmfSdkPath) -and $FetchAmf)
{
  $amfRepoFull = Join-Path $repoRoot ($AmfRepoDir -replace '/', '\\')
  if (-not (Test-Path $amfRepoFull))
  {
    $ok = Invoke-GitCloneWithRetry -repoUrl $AmfRepoUrl -destDir $amfRepoFull -retries 3
    if (-not $ok)
    {
      Write-MissingTool -tool "AMD AMF 头文件" -why "已启用 AMF，但自动拉取失败" -howTo @(
        "请检查网络/Git，然后重试；或手动设置 AMF_SDK_PATH 指向 AMF 根目录。",
        "也可以显式关闭 AMF：",
        "  pwsh native/build.ps1 -DisableAmf"
      )
      throw "Unable to fetch AMF headers automatically (AMF enabled)"
    }
  }
  if (Test-Path $amfRepoFull) { $AmfSdkPath = $amfRepoFull }
}

$amfIncFull = $null
if (-not [string]::IsNullOrWhiteSpace($AmfSdkPath))
{
  $amfRoot = $AmfSdkPath
  $amfRootFull = if (Test-Path $amfRoot) { (Resolve-Path $amfRoot | Select-Object -ExpandProperty Path) } else { $null }
  if ($amfRootFull)
  {
    $amfIncFull = Find-FirstExisting @(
      (Join-Path $amfRootFull "public\\include"),
      (Join-Path $amfRootFull "amf\\public\\include"),
      (Join-Path $amfRootFull "include"),
      (Join-Path $amfRootFull "AMF")
    )
  }

  if (-not $amfIncFull)
  {
    Write-Host "[warn] AMF SDK path set but headers were not found under: $AmfSdkPath" -ForegroundColor Yellow
  }
}

if ($amfIncFull)
{
  Ensure-AmfHeaderLayout $amfIncFull
}

Write-Host "cl: $((Get-Command cl.exe).Source)"
Write-Host "link: $((Get-Command link.exe).Source)"
Write-Host "nmake: $((Get-Command nmake.exe).Source)"

# Configure flags (minimal)
# Notes:
# - NVENC requires --enable-nonfree and --enable-ffnvcodec.
# - We disable everything and then enable only avcodec/avutil/swscale and required codecs.
$cfgArgs = @(
  "--toolchain=msvc",
  "--arch=x86_64",
  "--target-os=win64",
  "--disable-shared",
  "--enable-static",
  "--disable-programs",
  "--disable-doc",
  "--disable-debug",
  "--disable-everything",
  "--enable-avcodec",
  "--enable-avutil",
  "--enable-swscale",
  "--enable-decoder=mjpeg",
  "--enable-parser=mjpeg",
  "--enable-encoder=hevc_nvenc",
  "--enable-nvenc",
  "--enable-ffnvcodec",
  "--enable-nonfree",
  "--enable-small"
)

if ($EnableQsv)
{
  $cfgArgs += "--enable-libvpl"
  $cfgArgs += "--enable-encoder=hevc_qsv"
  $cfgArgs += "--enable-decoder=mjpeg_qsv"
  $cfgArgs += "--enable-parser=hevc"
  $cfgArgs += "--enable-decoder=hevc"
  $cfgArgs += "--enable-d3d11va"
  $cfgArgs += "--enable-dxva2"
}

if ($amfIncFull)
{
  Write-Host "Enabling AMD AMF (hevc_amf) using headers: $amfIncFull"
  $cfgArgs += "--enable-amf"
  $cfgArgs += "--enable-encoder=hevc_amf"
}

$cfg = $cfgArgs -join ' '

# Build commands executed under: VS env -> Git Bash.
$buildSh = Join-Path $buildDirFull 'build.sh'
$buildLog = Join-Path $buildDirFull 'build.log'

$scriptText = @(
  '#!/usr/bin/env bash',
  'set -euo pipefail',
  'set -x',
  'MSVC_BIN_U="$(cygpath -u "$MSVC_BIN")"',
  'export PATH="$MSVC_BIN_U:$PATH"',
  'export LD=link.exe',
  'FFSRC="$(cygpath -u "$FFMPEG_SRC")"',
  'NVSRCDIR="$(cygpath -u "$NV_CODEC_HEADERS_SRC")"',
  'NVPREFIXU="$(cygpath -u "$NV_CODEC_HEADERS_PREFIX")"',
  'NVINC="$NVPREFIXU/include"',
  'AMFINC_U=""',
  'AMFINC_M=""',
  'if [ -n "${AMF_INC_WIN:-}" ]; then AMFINC_U="$(cygpath -u "$AMF_INC_WIN")"; fi',
  'if [ -n "${AMF_INC_WIN:-}" ]; then AMFINC_M="$(cygpath -m "$AMF_INC_WIN")"; fi',
  'VPLINC_U=""',
  'VPLINC_M=""',
  'VPLLIB_M=""',
  'VPLLDFLAGS=""',
  'VPLLIBS=""',
  'VPLSYSLIBS=""',
  'if [ -n "${VPL_INC_WIN:-}" ]; then VPLINC_U="$(cygpath -u "$VPL_INC_WIN")"; fi',
  'if [ -n "${VPL_INC_WIN:-}" ]; then VPLINC_M="$(cygpath -m "$VPL_INC_WIN")"; fi',
  'if [ -n "${VPL_LIB_WIN:-}" ]; then VPLLIB_M="$(cygpath -m "$VPL_LIB_WIN")"; fi',
  'if [ -n "$VPLLIB_M" ]; then VPLLDFLAGS="$VPLLDFLAGS -LIBPATH:$VPLLIB_M"; VPLLIBS="vpl.lib"; VPLSYSLIBS="advapi32.lib ole32.lib"; fi',
  'PREFIXU="$(cygpath -u "$FFMPEG_PREFIX")"',
  'BUILD_DIR_U="$(cygpath -u "$BUILD_DIR")"',
  'echo "=== installing nv-codec-headers (ffnvcodec) ==="',
  'cd "$NVSRCDIR"',
  'make PREFIX="$NVPREFIXU" install',
  'NVPREFIXW="$(cygpath -w "$NVPREFIXU")"',
  'export PKG_CONFIG_PATH="$NVPREFIXW\\lib\\pkgconfig;${PKG_CONFIG_PATH:-}"',
  'cd "$FFSRC"',
  'echo "=== tool probes ==="',
  'echo "PATH=$PATH"',
  'echo "PKG_CONFIG_PATH=${PKG_CONFIG_PATH:-}"',
  'command -v pkg-config || true',
  'command -v cl || true',
  'command -v link || true',
  'command -v lib || true',
  'command -v make || true',
  'command -v nasm || true',
  'echo "=== end probes ==="',
  'echo "=== pkg-config check (ffnvcodec) ==="',
  'if command -v pkg-config >/dev/null 2>&1; then',
  '  pkg-config --version || true',
  '  pkg-config --modversion ffnvcodec || (echo "ffnvcodec not found via pkg-config" && exit 2)',
  'else',
  '  echo "pkg-config not found in bash PATH" && exit 2',
  'fi',
  'echo "=== end pkg-config check ==="',
  'if [ "${CLEAN:-0}" = "1" ]; then',
  '  if [ -f Makefile ]; then make distclean || true; fi',
  '  rm -rf ffconf.* || true',
  '  rm -f config.h config.mak config.fate.h config.asm config.log config.err config.status || true',
  'fi',
  'echo "=== configuring FFmpeg (MSVC toolchain) ==="',
  ('./configure --prefix="$PREFIXU" --extra-cflags="-I$NVINC${AMFINC_U:+ -I$AMFINC_U}${AMFINC_M:+ -I$AMFINC_M}${VPLINC_U:+ -I$VPLINC_U}${VPLINC_M:+ -I$VPLINC_M}" --extra-ldflags="$VPLLDFLAGS" --extra-libs="$VPLLIBS $VPLSYSLIBS" ' + $cfg + ' 2>&1 | tee "$BUILD_DIR_U/configure.log"'),
  'echo "=== patching ffbuild/config.mak (awk depgen) ==="',
  'python - <<"PY" || true',
  'from pathlib import Path',
  '',
  'p = Path("ffbuild/config.mak")',
  'if p.exists():',
  '    s = p.read_text(encoding="utf-8", errors="ignore")',
  '    s2 = s.replace("gsub(/\\\\/, \"/\")", "gsub(/\\\\\\\\/, \"/\")")',
  '    if s2 != s:',
  '        p.write_text(s2, encoding="utf-8")',
  '        print("patched gsub(/\\/, \"/\") -> gsub(/\\\\/, \"/\")")',
  '    else:',
  '        print("no change needed")',
  'else:',
  '    print("ffbuild/config.mak not found")',
  'PY',
  "make -j$jobsFinal V=1",
  'make install V=1',
  'echo "=== FFmpeg MSVC build done ==="'
) -join "`n"

Set-Content -Path $buildSh -Value $scriptText -Encoding UTF8

Write-Host "(If it fails on 'nasm' or 'make', install them and retry)"`n

if (-not (Get-Command pkg-config -ErrorAction SilentlyContinue))
{
  Write-MissingTool -tool "pkg-config" -why "FFmpeg NVENC detection requires pkg-config for ffnvcodec" -howTo @(
    "Recommended (Scoop): scoop install pkgconf",
    "Or install MSYS2 and add pkg-config to PATH"
  )
  throw "pkg-config not found"
}

$env:FFMPEG_SRC = $ffmpegSrcFull
$env:NV_CODEC_HEADERS_SRC = $nvSrcFull
$env:NV_CODEC_HEADERS_PREFIX = $nvPrefixFull
$env:FFMPEG_PREFIX = $prefixFull
$env:BUILD_DIR = $buildDirFull
$env:CLEAN = if ($Clean) { "1" } else { "0" }

# MSVC bin is required so bash can find cl/link/lib.
$env:MSVC_BIN = Split-Path -Parent (Get-Command cl.exe).Source

if ($amfIncFull) { $env:AMF_INC_WIN = $amfIncFull }

if ($vpl)
{
  $env:VPL_INC_WIN = $vpl.IncludeDir
  $env:VPL_LIB_WIN = $vpl.LibDir
  if ($vpl.PkgConfigDir)
  {
    if ([string]::IsNullOrWhiteSpace($env:PKG_CONFIG_PATH)) { $env:PKG_CONFIG_PATH = $vpl.PkgConfigDir }
    else { $env:PKG_CONFIG_PATH = "$($vpl.PkgConfigDir);$env:PKG_CONFIG_PATH" }
  }
}

$buildShBash = To-GitBashPath $buildSh
& $gitBashExe --noprofile --norc -lc "bash '$buildShBash'" 2>&1 | Tee-Object -FilePath $buildLog

Write-Host "Done. Check libs under: $prefixFull\\lib"
Write-Host "Expected outputs: avcodec.lib / avutil.lib / swscale.lib"
