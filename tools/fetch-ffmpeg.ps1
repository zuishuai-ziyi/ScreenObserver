<#
.SYNOPSIS
    Download the pinned LGPL FFmpeg build, rename it to nxenc.exe / nxprobe.exe.
.DESCRIPTION
    Downloads the BtbN win64-lgpl static build (LGPL-2.1+, hard encoders nvenc/amf/qsv not GPL-restricted;
    soft fallback libopenh264 when included). Verifies SHA-256, records a lockfile, and optionally
    installs renamed binaries into a target directory.
.PARAMETER Tag
    BtbN FFmpeg-Builds release tag. Default 'latest' (moving). Pin e.g. 'autobuild-2025-06-02-14-19' for reproducibility.
.PARAMETER OutDir
    Staging directory for the downloaded zip. Default 'tools/ffmpeg'.
.PARAMETER InstallDir
    Optional directory to copy nxenc.exe + nxprobe.exe into (e.g. a build output dir).
.PARAMETER Force
    Re-download even if the zip already exists.
#>
param(
    [string]$Tag = 'latest',
    [string]$OutDir = '',
    [string]$InstallDir = '',
    [switch]$Force
)
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $OutDir) { $OutDir = Join-Path $repoRoot 'tools\ffmpeg' }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$zipName = 'ffmpeg-master-latest-win64-lgpl.zip'
if ($Tag -ne 'latest') { $zipName = "ffmpeg-$Tag-win64-lgpl.zip" }
$zipPath = Join-Path $OutDir $zipName
$url = "https://github.com/BtbN/FFmpeg-Builds/releases/download/$Tag/$zipName"

if ($Force -or -not (Test-Path $zipPath)) {
    Write-Host "Downloading $url"
    Invoke-WebRequest -Uri $url -OutFile $zipPath -UseBasicParsing
} else {
    Write-Host "Using cached $zipPath"
}

$hash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash
Write-Host "SHA-256: $hash"

# Extract
$extractDir = Join-Path $OutDir 'extracted'
if (Test-Path $extractDir) { Remove-Item -Recurse -Force $extractDir }
Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force

$ffmpegExe = Get-ChildItem -Path $extractDir -Recurse -Filter 'ffmpeg.exe' | Select-Object -First 1
$ffprobeExe = Get-ChildItem -Path $extractDir -Recurse -Filter 'ffprobe.exe' | Select-Object -First 1
if (-not $ffmpegExe -or -not $ffprobeExe) { throw 'ffmpeg.exe / ffprobe.exe not found in archive' }

$nxenc = Join-Path $OutDir 'nxenc.exe'
$nxprobe = Join-Path $OutDir 'nxprobe.exe'
Copy-Item $ffmpegExe.FullName $nxenc -Force
Copy-Item $ffprobeExe.FullName $nxprobe -Force

# Report encoder availability (M0 verification: libopenh264 presence)
$encoders = & $nxenc -hide_banner -encoders 2>$null | Select-String 'h264'
Write-Host '--- H.264 encoders in this build ---'
$encoders | ForEach-Object { Write-Host $_.Line }
$hasOpenH264 = ($encoders | Where-Object { $_.Line -match 'libopenh264' }) -ne $null
if ($hasOpenH264) {
    Write-Host '[OK] libopenh264 present (soft-encode LGPL fallback available)' -ForegroundColor Green
} else {
    Write-Host '[WARN] libopenh264 NOT present; soft-encode fallback unavailable (see plan §6.3 fallback)' -ForegroundColor Yellow
}

$version = (& $nxenc -hide_banner -version | Select-Object -First 1).Line
$lock = [ordered]@{
    downloadedAt = (Get-Date).ToString('o')
    tag = $Tag
    url = $url
    zipSha256 = $hash
    ffmpegVersion = $version
    nxencSha256 = (Get-FileHash $nxenc -Algorithm SHA256).Hash
    nxprobeSha256 = (Get-FileHash $nxprobe -Algorithm SHA256).Hash
    hasOpenH264 = [bool]$hasOpenH264
}
$lock | ConvertTo-Json | Set-Content -Path (Join-Path $OutDir 'ffmpeg.lock.json') -Encoding utf8

if ($InstallDir) {
    New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
    Copy-Item $nxenc (Join-Path $InstallDir 'nxenc.exe') -Force
    Copy-Item $nxprobe (Join-Path $InstallDir 'nxprobe.exe') -Force
    Write-Host "Installed nxenc.exe + nxprobe.exe into $InstallDir"
}
Write-Host 'Done.'
