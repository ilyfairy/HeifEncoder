param(
  # 仓库根目录(包含 native/ 目录的文件夹)
  [string]$Root = (Resolve-Path "$PSScriptRoot\..\.." | Select-Object -ExpandProperty Path),

  # 源码目录
  [string]$Src = "native\\src\\libjpeg-turbo",

  # 输出目录
  [string]$Prefix = "native\\build\\libjpeg-turbo-install",
  [string]$BuildDir = "native\\build\\libjpeg-turbo-build",

  [ValidateSet('x64')][string]$Arch = 'x64',

  # 工具链
  [string]$VsInstallPath = ""
)

$ErrorActionPreference = 'Stop'

function Write-MissingTool([string]$tool, [string]$why, [string[]]$howTo)
{
  Write-Host "[错误] 缺少工具：$tool" -ForegroundColor Red
  if ($why) { Write-Host "        用途：$why" }
  foreach ($h in $howTo) { if ($h) { Write-Host "        $h" } }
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
  $lines = & cmd.exe /d /s /c $cmd
  foreach ($line in $lines)
  {
    $idx = $line.IndexOf('=')
    if ($idx -le 0) { continue }
    $key = $line.Substring(0, $idx)
    $val = $line.Substring($idx + 1)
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

    $install = & $vswhere -latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if ([string]::IsNullOrWhiteSpace($install))
    {
      $install = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    }
  }

  if ([string]::IsNullOrWhiteSpace($install) -or !(Test-Path $install))
  {
    Write-MissingTool -tool "Visual Studio" -why "需要 MSVC 工具链(cl/link)" -howTo @(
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

function Resolve-Rel([string]$p)
{
  $full = Join-Path $Root ($p -replace '/', '\\')
  return (Resolve-Path $full | Select-Object -ExpandProperty Path)
}

if (-not (Get-Command cmake -ErrorAction SilentlyContinue))
{
  Write-MissingTool -tool "cmake" -why "Used to build libjpeg-turbo" -howTo @(
    "Install CMake:",
    "  https://cmake.org/download/",
    "安装后请重启终端(让 PATH 生效)。"
  )
  throw "cmake not found"
}

$vs = Enter-VsDev -VsInstallPathOrEmpty $VsInstallPath -arch $Arch
Write-Host "VS: $vs"
Write-Host "cl: $((Get-Command cl.exe).Source)"

$srcFull = Resolve-Rel $Src
$buildFull = Join-Path $Root ($BuildDir -replace '/', '\\')
$prefixFull = Join-Path $Root ($Prefix -replace '/', '\\')

New-Item -ItemType Directory -Force -Path $buildFull | Out-Null
New-Item -ItemType Directory -Force -Path $prefixFull | Out-Null

# Prefer Ninja if available; otherwise use NMake Makefiles.
# This avoids hardcoding a specific Visual Studio generator/version.
$gen = if (Get-Command ninja -ErrorAction SilentlyContinue) { "Ninja" } else { "NMake Makefiles" }

$configureArgs = @(
  "-S", $srcFull,
  "-B", $buildFull,
  "-G", $gen,
  "-DCMAKE_INSTALL_PREFIX=$prefixFull",
  "-DENABLE_SHARED=OFF",
  "-DENABLE_STATIC=ON",
  "-DCMAKE_BUILD_TYPE=Release"
)

Write-Host "Configuring libjpeg-turbo..."
& cmake @configureArgs
if ($LASTEXITCODE -ne 0) { throw "cmake configure failed" }

Write-Host "Building + installing libjpeg-turbo (Release)..."
& cmake --build $buildFull --target install
if ($LASTEXITCODE -ne 0) { throw "cmake build failed" }

Write-Host "Done. Installed to: $prefixFull"