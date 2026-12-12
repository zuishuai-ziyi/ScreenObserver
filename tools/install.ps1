<#
.SYNOPSIS
    Install ScreenObserver for the current user (wrapper around soctl install).
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$PackageDir,
    [string]$Identity = 'ScreenObserver'
)
$ErrorActionPreference = 'Stop'
$soctl = Join-Path $PackageDir 'soctl.exe'
if (-not (Test-Path $soctl)) { throw "soctl.exe not found in $PackageDir" }
& $soctl install --source $PackageDir --identity $Identity
exit $LASTEXITCODE
