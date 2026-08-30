param(
    [string]$InstallDir = "$env:LOCALAPPDATA\Programs\NEXUS",
    [switch]$RemoveUserData
)

$ErrorActionPreference = "Stop"

$ShortcutPath = Join-Path (Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs") "NEXUS.lnk"
if (Test-Path -LiteralPath $ShortcutPath) {
    Remove-Item -LiteralPath $ShortcutPath -Force
}

$ExplorerKeys = @(
    "Software\Classes\Directory\shell\NEXUS.SearchWithNexus",
    "Software\Classes\Directory\Background\shell\NEXUS.SearchWithNexus",
    "Software\Classes\*\shell\NEXUS.OpenInNexus",
    "Software\Classes\*\shell\NEXUS.FindRelated"
)

foreach ($Key in $ExplorerKeys) {
    try {
        [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree($Key, $false)
    } catch [System.ArgumentException] {
        # Missing key: already unregistered.
    }
}

if (Test-Path -LiteralPath $InstallDir) {
    Remove-Item -LiteralPath $InstallDir -Recurse -Force
}

if ($RemoveUserData) {
    $DataDir = Join-Path $env:LOCALAPPDATA "NEXUS"
    if (Test-Path -LiteralPath $DataDir) {
        Remove-Item -LiteralPath $DataDir -Recurse -Force
    }
}

Write-Host "NEXUS application files removed."
Write-Host "Explorer context-menu entries removed."
if ($RemoveUserData) {
    Write-Host "User data removed."
} else {
    Write-Host "User data kept under $env:LOCALAPPDATA\NEXUS"
}
