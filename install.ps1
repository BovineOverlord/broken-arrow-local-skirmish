#Requires -Version 5.1
[CmdletBinding()]
param(
    [string]$GameDir,
    [string]$ModDll,
    [switch]$NonInteractive
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'scripts\Find-BrokenArrow.ps1')
$game = Find-BrokenArrow -ExplicitPath $GameDir -PackageRoot $PSScriptRoot -NonInteractive:$NonInteractive

if (Get-Process -Name BrokenArrow,EACLauncher -ErrorAction SilentlyContinue) {
    throw 'Close Broken Arrow before updating the mod.'
}
if (-not (Test-Path -LiteralPath (Join-Path $game 'MelonLoader\net6\MelonLoader.dll') -PathType Leaf)) {
    throw 'Install MelonLoader 0.7.3 separately and launch the supported offline mode once before installing this mod.'
}

if (-not $ModDll) {
    $ModDll = Join-Path $PSScriptRoot 'src\bin\Release\BALocalSkirmish.dll'
}
if (-not (Test-Path -LiteralPath $ModDll -PathType Leaf)) {
    throw 'Build the Release DLL first (see docs/MODDING.md) or pass -ModDll with the path to the compatible DLL.'
}
$source = (Resolve-Path -LiteralPath $ModDll).ProviderPath
$sourceHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
$mods = Join-Path $game 'Mods'
$destination = Join-Path $mods 'BALocalSkirmish.dll'
New-Item -ItemType Directory -Path $mods -Force | Out-Null

if (Test-Path -LiteralPath $destination -PathType Leaf) {
    if ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -eq $sourceHash) {
        Write-Host 'This DLL is already installed.'
        return
    }
    $backup = Join-Path $game ('LocalSkirmishBackups\' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Path $backup | Out-Null
    Copy-Item -LiteralPath $destination -Destination $backup
    Write-Host ('Backup: ' + (Join-Path $backup 'BALocalSkirmish.dll'))
}

$staged = Join-Path $mods ('.BALocalSkirmish-' + [guid]::NewGuid().ToString('N') + '.tmp')
try {
    Copy-Item -LiteralPath $source -Destination $staged
    if ((Get-FileHash -LiteralPath $staged -Algorithm SHA256).Hash -ne $sourceHash) {
        throw 'The staged DLL does not match the package.'
    }
    if (Test-Path -LiteralPath $destination -PathType Leaf) {
        [IO.File]::Replace($staged, $destination, [NullString]::Value)
    } else {
        [IO.File]::Move($staged, $destination)
    }
}
finally {
    if (Test-Path -LiteralPath $staged) { Remove-Item -LiteralPath $staged }
}

Write-Host ('Installed: ' + $destination)
Write-Host 'Set Steam to Offline Mode, click Play and select the official Anti-Cheat Disabled option.'
Write-Host 'Open Skirmish from the offline main menu.'
if (-not $NonInteractive) { [void](Read-Host 'Press Enter to close') }
