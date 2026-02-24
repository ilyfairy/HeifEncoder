#requires -Version 7.0

param(
  [ValidateSet('Release', 'Debug')][string]$Configuration = 'Release',
  [string]$Rid = 'win-x64',
  [switch]$Clean
)

$ErrorActionPreference = 'Stop'

$scriptDir = (Resolve-Path $PSScriptRoot | Select-Object -ExpandProperty Path)
$projectFile = Join-Path $scriptDir 'HeifEncoder.NativeLib.csproj'

if (!(Test-Path $projectFile))
{
  throw "Project not found: $projectFile"
}

Write-Host "[1/2] dotnet publish(NativeAOT)..."

$publishArgs = @(
  'publish',
  $projectFile,
  '-c', $Configuration,
  '-r', $Rid,
  '--self-contained', 'true'
)

if ($Clean)
{
  $publishArgs += @('--no-incremental')
}

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

$publishDir = Join-Path $scriptDir (Join-Path 'bin' (Join-Path $Configuration (Join-Path 'net10.0' (Join-Path $Rid 'publish'))))
$srcDll = Join-Path $publishDir 'HeifEncoder.dll'

if (!(Test-Path $srcDll))
{
  throw "Publish output not found: $srcDll"
}

$destDir = Resolve-Path (Join-Path $scriptDir (Join-Path '..' (Join-Path 'HeifEncoder.Managed' (Join-Path 'native' $Rid)))) -ErrorAction SilentlyContinue
if (-not $destDir)
{
  $destDir = (Join-Path $scriptDir (Join-Path '..' (Join-Path 'HeifEncoder.Managed' (Join-Path 'native' $Rid))))
  New-Item -ItemType Directory -Force -Path $destDir | Out-Null
}
else
{
  $destDir = $destDir | Select-Object -ExpandProperty Path
}

Write-Host "[2/2] 复制原生 DLL -> $(Join-Path $destDir 'HeifEncoder.dll')"
Copy-Item -Force -Path $srcDll -Destination (Join-Path $destDir 'HeifEncoder.dll')

Write-Host "[完成] DLL：$(Join-Path $destDir 'HeifEncoder.dll')"