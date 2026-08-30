param(
    [string]$InstallDir = "$env:LOCALAPPDATA\Programs\NEXUS"
)

$ErrorActionPreference = "Stop"

$AppSource = Join-Path $PSScriptRoot "app"
if (-not (Test-Path -LiteralPath (Join-Path $AppSource "NEXUS.exe"))) {
    throw "NEXUS.exe was not found in '$AppSource'. Run this script from the packaged release folder."
}

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Copy-Item -Path (Join-Path $AppSource "*") -Destination $InstallDir -Recurse -Force

$ShortcutDir = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs"
$ShortcutPath = Join-Path $ShortcutDir "NEXUS.lnk"
$ExePath = Join-Path $InstallDir "NEXUS.exe"

$Shell = New-Object -ComObject WScript.Shell
$Shortcut = $Shell.CreateShortcut($ShortcutPath)
$Shortcut.TargetPath = $ExePath
$Shortcut.WorkingDirectory = $InstallDir
$Shortcut.IconLocation = "$ExePath,0"
$Shortcut.Description = "NEXUS Universal Search Engine"
$Shortcut.Save()

function Set-NexusExplorerEntry {
    param(
        [string]$SubKey,
        [string]$Label,
        [string]$Switch,
        [string]$Placeholder
    )

    $Key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($SubKey, $true)
    if ($null -eq $Key) {
        throw "Could not create registry key HKCU:\$SubKey"
    }

    try {
        $Key.SetValue("", $Label, [Microsoft.Win32.RegistryValueKind]::String)
        $Key.SetValue("MUIVerb", $Label, [Microsoft.Win32.RegistryValueKind]::String)
        $Key.SetValue("Icon", $ExePath, [Microsoft.Win32.RegistryValueKind]::String)
    } finally {
        $Key.Dispose()
    }

    $CommandKey = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey((Join-Path $SubKey "command"), $true)
    if ($null -eq $CommandKey) {
        throw "Could not create registry key HKCU:\$SubKey\command"
    }

    try {
        $Command = '"' + $ExePath + '" ' + $Switch + ' "' + $Placeholder + '"'
        $CommandKey.SetValue("", $Command, [Microsoft.Win32.RegistryValueKind]::String)
    } finally {
        $CommandKey.Dispose()
    }
}

Set-NexusExplorerEntry -SubKey "Software\Classes\Directory\shell\NEXUS.SearchWithNexus" -Label "Search with NEXUS" -Switch "--search-path" -Placeholder "%1"
Set-NexusExplorerEntry -SubKey "Software\Classes\Directory\Background\shell\NEXUS.SearchWithNexus" -Label "Search with NEXUS" -Switch "--search-path" -Placeholder "%V"
Set-NexusExplorerEntry -SubKey "Software\Classes\*\shell\NEXUS.OpenInNexus" -Label "Open in NEXUS" -Switch "--open-file" -Placeholder "%1"
Set-NexusExplorerEntry -SubKey "Software\Classes\*\shell\NEXUS.FindRelated" -Label "Find Related" -Switch "--find-related" -Placeholder "%1"

Write-Host "NEXUS installed to $InstallDir"
Write-Host "Start Menu shortcut created at $ShortcutPath"
Write-Host "Explorer context-menu entries registered for the current user"
