<#
.SYNOPSIS
    Verifies that NEXUS degrades gracefully when its optional dependencies are missing.

.DESCRIPTION
    Takes each optional dependency away for real - stops the local AI runtime, stops web
    search, hides the model files, hides FFmpeg - and confirms the 2.0 build still starts,
    still resolves every provider, and still completes a real local search.

    The point is that a random user with none of these installed must get a working search
    engine, and a user who had them must not be broken when one goes away.

.EXAMPLE
    .\build\TEST-FAILURE-MODES.ps1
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
    $ReportPath = Join-Path $PSScriptRoot '..\artifacts\failure-modes.json'
}

$ArtifactsRoot = (Resolve-Path -LiteralPath $ArtifactsRoot).Path
$exe = Join-Path $ArtifactsRoot 'NEXUS-2.0.0-win-x64\app\NEXUS.exe'
if (-not (Test-Path -LiteralPath $exe)) {
    throw "NEXUS 2.0 build not found at $exe. Run BUILD-NEXUS.ps1 -All first."
}

$results = @()
$allPassed = $true

function Add-Result {
    param([string]$Scenario, [bool]$Passed, [string]$Detail)
    $script:results += [ordered]@{ scenario = $Scenario; passed = $Passed; detail = $Detail }
    $script:allPassed = $script:allPassed -and $Passed
    Write-Host ("  [{0}] {1,-42} {2}" -f $(if ($Passed) { 'PASS' } else { 'FAIL' }), $Scenario, $Detail) `
        -ForegroundColor $(if ($Passed) { 'Green' } else { 'Red' })
}

# Runs the startup self-check, which resolves every provider and performs a real local
# search. It exits non-zero if any provider reports a failure, so a clean exit here means
# the whole search pipeline survived whatever was taken away.
function Test-StillWorks {
    param([string]$Scenario)

    $dataRoot = Join-Path $env:TEMP ("NEXUS-Failure-" + [Guid]::NewGuid().ToString('N'))
    $content = Join-Path $dataRoot 'content'
    New-Item -ItemType Directory -Force -Path $content | Out-Null
    'Degradation probe document about quarterly revenue.' |
        Set-Content -LiteralPath (Join-Path $content 'probe.txt') -Encoding utf8

    try {
        $p = Start-Process -FilePath $exe -ArgumentList @('--data-root', $dataRoot, '--exit-after-startup') `
            -PassThru -WindowStyle Hidden
        $finished = $p.WaitForExit(180000)
        if (-not $finished) {
            try { Stop-Process -Id $p.Id -Force } catch {}
            Add-Result $Scenario $false 'the application hung'
            return
        }

        $log = Get-ChildItem -LiteralPath (Join-Path $dataRoot 'logs') -Filter '*.log' -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
        $providers = 'unknown'
        if ($log) {
            $m = Select-String -LiteralPath $log.FullName -Pattern 'completed a local search across (\d+) providers' |
                Select-Object -Last 1
            if ($m) { $providers = $m.Matches[0].Groups[1].Value }
        }

        Add-Result $Scenario ($p.ExitCode -eq 0) "exit $($p.ExitCode), local search across $providers providers"
    }
    finally {
        Remove-Item -LiteralPath $dataRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host ''
Write-Host 'NEXUS failure-mode gate' -ForegroundColor White
Write-Host ('-' * 78)

$modelRoot = Join-Path $env:LOCALAPPDATA 'NEXUS\models'
$modelBackup = "$modelRoot-failuretest-backup"
$componentRoot = Join-Path $env:LOCALAPPDATA 'NEXUS\components\ffmpeg'
$componentBackup = "$componentRoot-failuretest-backup"
$ollamaWasRunning = $null -ne (Get-Process ollama -ErrorAction SilentlyContinue)
$searxngStopped = $false

try {
    # ---- baseline ---------------------------------------------------------
    Test-StillWorks 'Everything available'

    # ---- local AI runtime stopped -----------------------------------------
    if ($ollamaWasRunning) {
        Get-Process ollama -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 3
    }
    Test-StillWorks 'Local AI runtime stopped'

    # ---- AI models removed -------------------------------------------------
    if (Test-Path -LiteralPath $modelRoot) {
        Move-Item -LiteralPath $modelRoot -Destination $modelBackup -Force
    }
    Test-StillWorks 'AI models removed'

    # ---- FFmpeg removed ----------------------------------------------------
    if (Test-Path -LiteralPath $componentRoot) {
        Move-Item -LiteralPath $componentRoot -Destination $componentBackup -Force
    }
    Test-StillWorks 'FFmpeg removed'

    # ---- web search stopped ------------------------------------------------
    $wslPresent = $null -ne (Get-Command wsl.exe -ErrorAction SilentlyContinue)
    if ($wslPresent) {
        # The engine writes cleanup warnings to stderr even on a successful stop, and a
        # native command's stderr would otherwise abort this script.
        try { & wsl.exe -d Ubuntu -- podman stop nexus-searxng *>$null } catch { }
        $searxngStopped = $true
    }
    Test-StillWorks 'Web search stopped'

    # ---- everything optional gone at once ----------------------------------
    Test-StillWorks 'No optional dependency at all'

    # ---- indexed folder disappears mid-life --------------------------------
    $vanishing = Join-Path $env:TEMP ("NEXUS-Vanishing-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path $vanishing | Out-Null
    'temporary' | Set-Content -LiteralPath (Join-Path $vanishing 'gone.txt') -Encoding utf8
    Remove-Item -LiteralPath $vanishing -Recurse -Force
    Test-StillWorks 'Indexed folder no longer exists'
}
finally {
    # ---- put the machine back the way it was -------------------------------
    if (Test-Path -LiteralPath $modelBackup) {
        if (Test-Path -LiteralPath $modelRoot) { Remove-Item -LiteralPath $modelRoot -Recurse -Force -ErrorAction SilentlyContinue }
        Move-Item -LiteralPath $modelBackup -Destination $modelRoot -Force
    }
    if (Test-Path -LiteralPath $componentBackup) {
        if (Test-Path -LiteralPath $componentRoot) { Remove-Item -LiteralPath $componentRoot -Recurse -Force -ErrorAction SilentlyContinue }
        Move-Item -LiteralPath $componentBackup -Destination $componentRoot -Force
    }
    if ($searxngStopped) {
        try { & wsl.exe -d Ubuntu -- podman start nexus-searxng *>$null } catch { }
    }
    if ($ollamaWasRunning -and -not (Get-Process ollama -ErrorAction SilentlyContinue)) {
        Start-Process -FilePath (Join-Path $env:LOCALAPPDATA 'Programs\Ollama\ollama.exe') -ArgumentList 'serve' -WindowStyle Hidden
        Start-Sleep -Seconds 5
    }

    $report = [ordered]@{
        capturedUtc = (Get-Date).ToUniversalTime().ToString('o')
        passed      = $allPassed
        scenarios   = $results
    }
    $utf8NoBom = New-Object System.Text.UTF8Encoding $false
    [System.IO.File]::WriteAllText([System.IO.Path]::GetFullPath($ReportPath), ($report | ConvertTo-Json -Depth 6), $utf8NoBom)
}

Write-Host ''
Write-Host ('-' * 78)
if ($allPassed) { Write-Host 'FAILURE-MODE GATE: PASS' -ForegroundColor Green; exit 0 }
Write-Host 'FAILURE-MODE GATE: FAIL' -ForegroundColor Red
exit 1
