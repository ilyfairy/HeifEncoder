param(
  [string]$Root = (Resolve-Path "$PSScriptRoot\.." | Select-Object -ExpandProperty Path),
  [string]$FfmpegRepo = "https://github.com/FFmpeg/FFmpeg.git",
  [string]$NvCodecHeadersRepo = "https://github.com/FFmpeg/nv-codec-headers.git",
  [string]$LibJpegTurboRepo = "https://github.com/libjpeg-turbo/libjpeg-turbo.git",
  # Optional: Intel oneVPL (libvpl) sources for QSV builds
  [switch]$FetchOneVpl,
  [string]$OneVplRepo = "https://github.com/intel/libvpl.git"
)

$ErrorActionPreference = 'Stop'

function Write-MissingTool([string]$tool, [string]$why, [string[]]$howTo)
{
  Write-Host "[错误] 缺少工具：$tool" -ForegroundColor Red
  if ($why) { Write-Host "        用途：$why" }
  foreach ($h in $howTo) { if ($h) { Write-Host "        $h" } }
}

if (-not (Get-Command git -ErrorAction SilentlyContinue))
{
  Write-MissingTool -tool "git" -why "Used to clone FFmpeg sources" -howTo @(
    "请安装 Git for Windows：",
    "  https://git-scm.com/download/win",
    "安装后请重启终端(让 PATH 生效)。"
  )
  throw "未找到 git"
}

$src = Join-Path $Root 'src'
New-Item -ItemType Directory -Force -Path $src | Out-Null

function Ensure-Repo([string]$url, [string]$dir)
{
  if (Test-Path $dir)
  {
    # If it's already a git repo, treat it as ready.
    if (Test-Path (Join-Path $dir '.git'))
    {
      Write-Host "已存在：$dir"
      return
    }

    # Directory exists but is not a repo (likely an incomplete clone); remove it so we can retry.
    Write-Host "[警告] 发现残留目录(不是 git repo)，将清理后重试：$dir" -ForegroundColor Yellow
    try { Remove-Item -Recurse -Force $dir } catch { }
  }

  Write-Host "克隆 $url -> $dir"
  git clone --depth 1 --single-branch --no-tags $url $dir
  if ($LASTEXITCODE -ne 0)
  {
    # git clone creates the target directory even when it fails.
    try { if (Test-Path $dir) { Remove-Item -Recurse -Force $dir } } catch { }
    Write-Host "[错误] git clone 失败(exit=$LASTEXITCODE)：$url" -ForegroundColor Red
    throw "git clone failed: $url"
  }
}

Ensure-Repo $FfmpegRepo (Join-Path $src 'ffmpeg')
Ensure-Repo $NvCodecHeadersRepo (Join-Path $src 'nv-codec-headers')
Ensure-Repo $LibJpegTurboRepo (Join-Path $src 'libjpeg-turbo')

if ($FetchOneVpl)
{
  Ensure-Repo $OneVplRepo (Join-Path $src 'onevpl')
}

Write-Host "完成。下一步：先安装 nv-codec-headers，然后编译 FFmpeg。"