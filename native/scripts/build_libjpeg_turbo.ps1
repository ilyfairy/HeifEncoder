param(
  # 仓库根目录(包含 native/ 目录的文件夹)
  [string]$Root = (Resolve-Path "$PSScriptRoot\..\.." | Select-Object -ExpandProperty Path),

  [switch]$Clean,
  [switch]$Force
)

$ErrorActionPreference = 'Stop'

# libjpeg-turbo build entry (MSVC/CMake)
# - Fetches sources (if missing)
# - Builds static libs
# - Copies required .lib into HeifEncoder.NativeLib/lib.
#
# Usage (from repo's HeifEncoder directory):
#   pwsh ./native/scripts/build_libjpeg_turbo.ps1

$root = (Resolve-Path $Root | Select-Object -ExpandProperty Path)
$nativeDir = Join-Path $root 'native'

$getSources = Join-Path $PSScriptRoot 'get_sources.ps1'
$build = Join-Path $PSScriptRoot 'build_libjpeg_turbo_msvc.ps1'

$dstLibDir = Join-Path $root 'HeifEncoder.NativeLib\lib'
$libs = @('turbojpeg-static.lib', 'jpeg-static.lib')

function Test-LibsReady([string]$dir, [string[]]$names)
{
  if (!(Test-Path $dir)) { return $false }
  foreach ($n in $names)
  {
    if (!(Test-Path (Join-Path $dir $n))) { return $false }
  }
  return $true
}

Write-Host "=== libjpeg-turbo 原生依赖构建 ==="
Write-Host "根目录：$root"`n

if (-not $Clean -and -not $Force)
{
  if (Test-LibsReady -dir $dstLibDir -names $libs)
  {
    Write-Host "libjpeg-turbo .lib 已存在于：$dstLibDir"
    Write-Host "跳过(如需重编：-Clean；如需强制重跑：-Force)"
    return
  }
}

if ($Clean)
{
  $buildDir = Join-Path $nativeDir 'build\libjpeg-turbo-build'
  $prefixDir = Join-Path $nativeDir 'build\libjpeg-turbo-install'

  Write-Host "[0/3] 清理旧的 libjpeg-turbo build/install ..."`n
  if (Test-Path $buildDir) { Remove-Item -Recurse -Force $buildDir }
  if (Test-Path $prefixDir) { Remove-Item -Recurse -Force $prefixDir }
}

# Step 1: sources (only if missing)
$srcDir = Join-Path $nativeDir 'src\libjpeg-turbo'
if (!(Test-Path $srcDir))
{
  Write-Host "[1/3] 拉取源码(libjpeg-turbo)..."`n
  & $getSources -Root $nativeDir
}
else
{
  Write-Host "[1/3] 源码已存在，跳过。"`n
}

# Step 2: build
Write-Host "[2/3] 编译 libjpeg-turbo(MSVC/CMake)..."`n
& $build -Root $root

# Step 3: copy libs into NativeLib project
Write-Host "`n[3/3] 复制 .lib 到 HeifEncoder.NativeLib/lib ..."`n

$prefix = Join-Path $nativeDir 'build\libjpeg-turbo-install'
$libDir = Join-Path $prefix 'lib'

if (!(Test-Path $libDir))
{
  throw "未找到 libjpeg-turbo 安装输出目录(lib)：$libDir"
}

New-Item -ItemType Directory -Force -Path $dstLibDir | Out-Null

foreach ($lib in $libs)
{
  $src = Join-Path $libDir $lib
  $dst = Join-Path $dstLibDir $lib
  if (Test-Path $src)
  {
    Copy-Item -Force -Path $src -Destination $dst
    Write-Host "  已复制：$lib"
  }
  else
  {
    throw "libjpeg-turbo 输出中缺少：$src"
  }
}

Write-Host "`n完成。"
