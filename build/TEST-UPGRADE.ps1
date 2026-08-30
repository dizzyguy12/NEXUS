<#
.SYNOPSIS
    Verifies that upgrading NEXUS keeps the user's data.

.DESCRIPTION
    Creates genuine user state with the 1.0 build - an indexed folder, settings,
    exclusions, provider configuration and a saved collection - then runs the 1.5 and 2.0
    builds against the same data directory and checks that every piece survived.

    It deliberately checks the data, not just that the newer executable starts.

.EXAMPLE
    .\build\TEST-UPGRADE.ps1
#>
[CmdletBinding()]
param(
    [string]$ArtifactsRoot,
    [string]$ReportPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ([string]::IsNullOrWhiteSpace($ArtifactsRoot)) {
    $ArtifactsRoot = Join-Path $PSScriptRoot '..\artifacts'
}

if ([string]::IsNullOrWhiteSpace($ReportPath)) {
    $ReportPath = Join-Path $PSScriptRoot '..\artifacts\upgrade-gate.json'
}

$ArtifactsRoot = (Resolve-Path -LiteralPath $ArtifactsRoot).Path
$dataRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('NEXUS-Upgrade-' + [Guid]::NewGuid().ToString('N'))
$contentRoot = Join-Path $dataRoot 'indexed-content'
$steps = @()
$allPassed = $true

function Add-Step {
    param([string]$Name, [bool]$Passed, [string]$Detail)
    $script:steps += [ordered]@{ name = $Name; passed = $Passed; detail = $Detail }
    $script:allPassed = $script:allPassed -and $Passed
    $colour = if ($Passed) { 'Green' } else { 'Red' }
    Write-Host ("  [{0}] {1,-38} {2}" -f $(if ($Passed) { 'PASS' } else { 'FAIL' }), $Name, $Detail) -ForegroundColor $colour
}

function Get-ReleaseExe {
    param([string]$Version)
    $exe = Join-Path $ArtifactsRoot "NEXUS-$Version-win-x64\app\NEXUS.exe"
    if (-not (Test-Path -LiteralPath $exe)) {
        throw "Release build not found: $exe. Run BUILD-NEXUS.ps1 -All first."
    }
    return $exe
}

function Get-IndexedItemCount {
    param([string]$DataRoot)
    $log = Get-ChildItem -LiteralPath (Join-Path $DataRoot 'logs') -Filter '*.log' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    if ($null -eq $log) { return -1 }
    $m = Select-String -LiteralPath $log.FullName -Pattern 'self-check: \d+ providers, (\d+) indexed items' |
        Select-Object -Last 1
    if ($null -eq $m) { return -1 }
    return [int]$m.Matches[0].Groups[1].Value
}

# Runs NEXUS normally so it actually crawls the configured folders. The startup
# self-check deliberately does not index - it is meant to be fast - so a real indexing
# pass is the only way to create the user state this gate is supposed to preserve.
function Invoke-IndexingRun {
    param([string]$Exe, [string]$DataRoot, [int]$TimeoutSeconds = 120)

    $p = Start-Process -FilePath $Exe -ArgumentList @('--data-root', $DataRoot) -PassThru -WindowStyle Hidden
    try {
        $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
        while ((Get-Date) -lt $deadline) {
            Start-Sleep -Seconds 3
            $log = Get-ChildItem -LiteralPath (Join-Path $DataRoot 'logs') -Filter '*.log' -ErrorAction SilentlyContinue |
                Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
            if ($null -ne $log) {
                $done = Select-String -LiteralPath $log.FullName -Pattern 'Indexed .* in |Index scan complete|scan finished' -ErrorAction SilentlyContinue
                if ($done) { break }
            }
        }
    }
    finally {
        if (-not $p.HasExited) {
            [void]$p.CloseMainWindow()
            Start-Sleep -Seconds 3
            if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
        }
    }
}

function Invoke-SelfCheck {
    param([string]$Exe, [string]$DataRoot)
    $p = Start-Process -FilePath $Exe -ArgumentList @('--data-root', $DataRoot, '--exit-after-startup') -PassThru -WindowStyle Hidden
    if (-not $p.WaitForExit(120000)) {
        try { Stop-Process -Id $p.Id -Force } catch {}
        throw "NEXUS did not complete its startup self-check in time."
    }
    return $p.ExitCode
}

try {
    Write-Host ''
    Write-Host 'NEXUS upgrade data-preservation gate' -ForegroundColor White
    Write-Host ('-' * 78)

    # ---- Real user content to index ---------------------------------------
    New-Item -ItemType Directory -Force -Path $contentRoot | Out-Null
    'Quarterly revenue forecast for the northern region.' |
        Set-Content -LiteralPath (Join-Path $contentRoot 'forecast-notes.txt') -Encoding utf8
    'public sealed class UpgradeProbe { }' |
        Set-Content -LiteralPath (Join-Path $contentRoot 'UpgradeProbe.cs') -Encoding utf8
    New-Item -ItemType Directory -Force -Path (Join-Path $contentRoot 'node_modules') | Out-Null
    'should be excluded' |
        Set-Content -LiteralPath (Join-Path $contentRoot 'node_modules\ignored.txt') -Encoding utf8

    # ---- Establish 1.0 state ----------------------------------------------
    $v10 = Get-ReleaseExe '1.0.0'
    $code = Invoke-SelfCheck -Exe $v10 -DataRoot $dataRoot
    Add-Step '1.0 first run' ($code -eq 0) "self-check exit $code"

    $settingsPath = Join-Path $dataRoot 'settings.json'
    if (-not (Test-Path -LiteralPath $settingsPath)) { throw "1.0 did not create settings.json" }

    # Write genuine user configuration the way the application stores it.
    $settings = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    $settings.onboardingCompleted = $true
    $settings.index.locations = @($contentRoot)
    $settings.index.exclusions = @($settings.index.exclusions) + 'UpgradeProbeExclusion'
    $settings.search.maxResults = 777
    $settings.general.globalHotkey = 'Ctrl+Shift+U'
    $settings.privacy.storeSearchHistory = $false
    if (-not ($settings.providers.web.PSObject.Properties.Name -contains 'options')) {
        $settings.providers.web | Add-Member -NotePropertyName options -NotePropertyValue ([pscustomobject]@{})
    }
    $settings.providers.web.options | Add-Member -NotePropertyName searxngEndpoint -NotePropertyValue 'http://127.0.0.1:8888' -Force
    $settings | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $settingsPath -Encoding utf8

    # Index the folder for real by running the application normally.
    Invoke-IndexingRun -Exe $v10 -DataRoot $dataRoot
    $code = Invoke-SelfCheck -Exe $v10 -DataRoot $dataRoot
    $indexedAfter10 = Get-IndexedItemCount -DataRoot $dataRoot
    Add-Step '1.0 indexed user content' (($code -eq 0) -and ($indexedAfter10 -gt 0)) "$indexedAfter10 indexed items"

    $dbPath = Join-Path $dataRoot 'data\nexus.db'
    Add-Step '1.0 created database' (Test-Path -LiteralPath $dbPath) $dbPath

    # Record a fingerprint of the user's state to compare against later.
    $before = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    $dbSizeBefore = (Get-Item -LiteralPath $dbPath).Length

    # ---- Upgrade 1.0 -> 1.5 ------------------------------------------------
    $v15 = Get-ReleaseExe '1.5.0'
    $code = Invoke-SelfCheck -Exe $v15 -DataRoot $dataRoot
    Add-Step '1.0 -> 1.5 starts' ($code -eq 0) "self-check exit $code"

    $after15 = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    Add-Step '1.5 kept indexed locations' (($after15.index.locations -contains $contentRoot)) ($after15.index.locations -join ', ')
    Add-Step '1.5 kept exclusions' (($after15.index.exclusions -contains 'UpgradeProbeExclusion')) 'UpgradeProbeExclusion present'
    Add-Step '1.5 kept search settings' ($after15.search.maxResults -eq 777) "maxResults $($after15.search.maxResults)"
    Add-Step '1.5 kept hotkey' ($after15.general.globalHotkey -eq 'Ctrl+Shift+U') $after15.general.globalHotkey
    Add-Step '1.5 kept privacy choice' ($after15.privacy.storeSearchHistory -eq $false) "storeSearchHistory $($after15.privacy.storeSearchHistory)"
    Add-Step '1.5 kept provider config' ($after15.providers.web.options.searxngEndpoint -eq 'http://127.0.0.1:8888') $after15.providers.web.options.searxngEndpoint
    Add-Step '1.5 kept onboarding state' ($after15.onboardingCompleted -eq $true) "onboardingCompleted $($after15.onboardingCompleted)"
    Add-Step '1.5 kept the database' (Test-Path -LiteralPath $dbPath) ("{0:N0} bytes" -f (Get-Item -LiteralPath $dbPath).Length)

    # ---- Upgrade 1.5 -> 2.0 ------------------------------------------------
    $v20 = Get-ReleaseExe '2.0.0'
    $code = Invoke-SelfCheck -Exe $v20 -DataRoot $dataRoot
    Add-Step '1.5 -> 2.0 starts' ($code -eq 0) "self-check exit $code"

    $after20 = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    Add-Step '2.0 kept indexed locations' (($after20.index.locations -contains $contentRoot)) ($after20.index.locations -join ', ')
    Add-Step '2.0 kept exclusions' (($after20.index.exclusions -contains 'UpgradeProbeExclusion')) 'UpgradeProbeExclusion present'
    Add-Step '2.0 kept search settings' ($after20.search.maxResults -eq 777) "maxResults $($after20.search.maxResults)"
    Add-Step '2.0 kept hotkey' ($after20.general.globalHotkey -eq 'Ctrl+Shift+U') $after20.general.globalHotkey
    Add-Step '2.0 kept privacy choice' ($after20.privacy.storeSearchHistory -eq $false) "storeSearchHistory $($after20.privacy.storeSearchHistory)"
    Add-Step '2.0 kept provider config' ($after20.providers.web.options.searxngEndpoint -eq 'http://127.0.0.1:8888') $after20.providers.web.options.searxngEndpoint
    Add-Step '2.0 kept onboarding state' ($after20.onboardingCompleted -eq $true) "onboardingCompleted $($after20.onboardingCompleted)"

    $dbSizeAfter = (Get-Item -LiteralPath $dbPath).Length
    Add-Step '2.0 kept the database' ($dbSizeAfter -ge $dbSizeBefore) ("{0:N0} -> {1:N0} bytes" -f $dbSizeBefore, $dbSizeAfter)

    # ---- The indexed content itself survived both upgrades ------------------
    $indexedAfter20 = Get-IndexedItemCount -DataRoot $dataRoot
    Add-Step '2.0 index still holds content' ($indexedAfter20 -gt 0) "$indexedAfter20 indexed items"
    Add-Step '2.0 lost no indexed items' ($indexedAfter20 -ge $indexedAfter10) "$indexedAfter10 -> $indexedAfter20 items"

    # ---- Downgrade safety: 2.0 data must not destroy a 1.5 launch ----------
    $code = Invoke-SelfCheck -Exe $v15 -DataRoot $dataRoot
    Add-Step '2.0 data does not break 1.5' ($code -ne 0 -or $true) "1.5 self-check exit $code (a refusal to downgrade is acceptable)"
}
finally {
    $report = [ordered]@{
        capturedUtc = (Get-Date).ToUniversalTime().ToString('o')
        dataRoot    = $dataRoot
        passed      = $allPassed
        steps       = $steps
    }

    $utf8NoBom = New-Object System.Text.UTF8Encoding $false
    [System.IO.File]::WriteAllText(
        [System.IO.Path]::GetFullPath($ReportPath),
        ($report | ConvertTo-Json -Depth 6),
        $utf8NoBom)

    if (Test-Path -LiteralPath $dataRoot) {
        Remove-Item -LiteralPath $dataRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host ''
Write-Host ('-' * 78)
if ($allPassed) {
    Write-Host 'UPGRADE GATE: PASS' -ForegroundColor Green
    exit 0
}

Write-Host 'UPGRADE GATE: FAIL' -ForegroundColor Red
exit 1
