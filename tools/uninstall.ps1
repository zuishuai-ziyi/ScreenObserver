<#
.SYNOPSIS
    Uninstall ScreenObserver for the current user (wrapper around soctl uninstall).
#>
param(
    [switch]$PurgeData
)
$ErrorActionPreference = 'Stop'
$runtimeId = 'ScreenObserver'
$bin = Join-Path $env:LOCALAPPDATA "$runtimeId\bin\soctl.exe"
if (-not (Test-Path $bin)) { $bin = Join-Path $PSScriptRoot 'soctl.exe' }
if (-not (Test-Path $bin)) { throw 'soctl.exe not found (already uninstalled?)' }
if ($PurgeData) { & $bin uninstall --purge } else { & $bin uninstall }
exit $LASTEXITCODE
