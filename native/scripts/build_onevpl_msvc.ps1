param(
  # Repo root (the folder that contains the 'native/' directory)
  [string]$Root = (Resolve-Path "$PSScriptRoot\..\.." | Select-Object -ExpandProperty Path),

  # CMake generator. VS generator avoids needing VsDevCmd.
  [string]$CMakeGenerator = "Visual Studio 18 2026",
  [string]$Platform = "x64",

  [string]$BuildDir = "native\\build\\onevpl-msvc-build",
  [string]$InstallPrefix = "native\\build\\onevpl-install",

  # Prefer static build to eliminate libvpl.dll at runtime.
  [switch]$Static,

  # Prefer /MT to avoid VC++ runtime DLL dependency (vcruntime/msvcp).
  [switch]$StaticCrt,

  [switch]$Clean
)

$ErrorActionPreference = 'Stop'

function Resolve-Rel([string]$p)
{
  $full = Join-Path $Root ($p -replace '/', '\\')
  return (Resolve-Path $full | Select-Object -ExpandProperty Path)
}

$src = Resolve-Rel "native\\src\\onevpl"
if (!(Test-Path $src)) { throw "oneVPL source not found at: $src" }

# If the caller requested a static build and didn't explicitly override the
# output directories, switch to dedicated paths to avoid clobbering a shared
# build and to prevent CMake generator mismatches.
if ($Static) {
  if (!$PSBoundParameters.ContainsKey('BuildDir')) {
    $BuildDir = "native\\build\\onevpl-msvc-static-build"
  }
  if (!$PSBoundParameters.ContainsKey('InstallPrefix')) {
    $InstallPrefix = "native\\build\\onevpl-install-static"
  }
}

$build = Join-Path $Root ($BuildDir -replace '/', '\\')
$install = Join-Path $Root ($InstallPrefix -replace '/', '\\')

if ($Clean)
{
  if (Test-Path $build) { Remove-Item -Recurse -Force $build }
  if (Test-Path $install) { Remove-Item -Recurse -Force $install }
}

New-Item -ItemType Directory -Force -Path $build | Out-Null
New-Item -ItemType Directory -Force -Path $install | Out-Null

$cmakeArgs = @(
  "-S", $src,
  "-B", $build,
  "-G", $CMakeGenerator,
  "-A", $Platform,
  "-DCMAKE_INSTALL_PREFIX=$install"
)

if ($Static)
{
  $cmakeArgs += "-DBUILD_SHARED_LIBS=OFF"
}
else
{
  $cmakeArgs += "-DBUILD_SHARED_LIBS=ON"
}

if ($StaticCrt)
{
  # oneVPL has a dedicated switch for /MT (/MTd)
      $cmakeArgs += @(
          "-DCMAKE_POLICY_DEFAULT_CMP0091=NEW",
      "-DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded",
          "-DUSE_MSVC_STATIC_RUNTIME=ON"
      )

  # Avoid copying vcruntime/msvcp DLLs into the install tree.
  $cmakeArgs += "-DCMAKE_INSTALL_SYSTEM_RUNTIME_LIBS_SKIP=TRUE"
}

Write-Host "Configuring oneVPL"
Write-Host "  src:     $src"
Write-Host "  build:   $build"
Write-Host "  install: $install"
Write-Host "  static:  $($Static.IsPresent)"
Write-Host "  /MT:     $($StaticCrt.IsPresent)"

cmake @cmakeArgs

Write-Host "Building + installing oneVPL (Release)"
cmake --build $build --config Release --target INSTALL

# FFmpeg's configure checks for pkg-config package name "libvpl".
# oneVPL installs "vpl.pc" (package name "vpl"); create a compatibility alias.
$pcDir = Join-Path $install "lib\pkgconfig"
$vplPc = Join-Path $pcDir "vpl.pc"
$libvplPc = Join-Path $pcDir "libvpl.pc"
if (Test-Path $vplPc)
{
  Copy-Item -Force -Path $vplPc -Destination $libvplPc
}

Write-Host "Done. Outputs:"
Write-Host "  include: $install\\include"
Write-Host "  lib:     $install\\lib"
Write-Host "  bin:     $install\\bin"
