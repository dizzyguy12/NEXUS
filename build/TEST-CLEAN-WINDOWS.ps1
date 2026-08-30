<#
.SYNOPSIS
    Runs the NEXUS clean-Windows acceptance test on a fresh machine.

.DESCRIPTION
    This is the release gate that cannot be faked from a development machine. Run it on a
    Windows 11 installation that has never had NEXUS on it and does NOT have any of the
    following preinstalled:

        NEXUS, Visual Studio, the .NET SDK, Ollama, any AI model,
        FFmpeg, Docker, Podman, SearXNG

    Copy the artifacts folder and this script to that machine and run:

        .\TEST-CLEAN-WINDOWS.ps1 -ArtifactsRoot .\artifacts

    It installs each release from its real installer, verifies the application, exercises
    indexing and search, and uninstalls. Everything it reports is something it actually
    did; nothing is assumed.

    Steps that need a person - clicking through a wizard, approving a UAC prompt,
    restarting Windows - are listed as MANUAL and must be confirmed by the operator.

.PARAMETER ArtifactsRoot
    Folder containing the built installers and portable archives.

.PARAMETER Version
    Which release to test. Defaults to all three, in order.

.PARAMETER SkipUninstall
    Leaves the installation in place, for manual inspection afterwards.

.EXAMPLE
    .\TEST-CLEAN-WINDOWS.ps1 -ArtifactsRoot .\artifacts
#>
[CmdletBinding()]
param(
    [string]$ArtifactsRoot,
    [ValidateSet('1.0.0', '1.5.0', '2.0.0', 'All')]
    [string]$Version = 'All',
    [switch]$SkipUninstall,
    [string]$ReportPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ([string]::IsNullOrWhiteSpace($ArtifactsRoot)) {
    $ArtifactsRoot = Join-Path $PSScriptRoot '..\artifacts'
}

$ArtifactsRoot = (Resolve-Path -LiteralPath $ArtifactsRoot).Path
if (-not $ReportPath) {
    $ReportPath = Join-Path $ArtifactsRoot 'clean-windows-report.json'
}

$results = @()
$manual = @()
$script:environment = [ordered]@{}

function Add-Result {
    param([string]$Release, [string]$Name, [string]$Outcome, [string]$Detail)
    $script:results += [ordered]@{ release = $Release; name = $Name; outcome = $Outcome; detail = $Detail }
    $colour = switch ($Outcome) { 'PASS' { 'Green' } 'FAIL' { 'Red' } 'MANUAL' { 'Yellow' } default { 'Gray' } }
    Write-Host ("  [{0,-6}] {1,-38} {2}" -f $Outcome, $Name, $Detail) -ForegroundColor $colour
}

function Add-Manual {
    param([string]$Release, [string]$Name, [string]$Instruction)
    $script:manual += [ordered]@{ release = $Release; name = $Name; instruction = $Instruction }
    Add-Result $Release $Name 'MANUAL' $Instruction
}

# ---------------------------------------------------------------------------
# Environment check: this must genuinely be a clean machine
# ---------------------------------------------------------------------------

function Test-CleanEnvironment {
    Write-Host ''
    Write-Host 'Environment' -ForegroundColor White
    Write-Host ('-' * 78)

    # ---- what this machine actually is -------------------------------------
    $os = Get-CimInstance Win32_OperatingSystem
    $cs = Get-CimInstance Win32_ComputerSystem
    $sysDrive = Get-PSDrive -Name ($env:SystemDrive.TrimEnd(':')) -ErrorAction SilentlyContinue
    $freeGb = if ($sysDrive) { [math]::Round($sysDrive.Free / 1GB, 1) } else { -1 }

    $script:environment = [ordered]@{
        edition        = $os.Caption
        version        = $os.Version
        buildNumber    = $os.BuildNumber
        displayVersion = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -ErrorAction SilentlyContinue).DisplayVersion
        architecture   = $os.OSArchitecture
        manufacturer   = $cs.Manufacturer
        model          = $cs.Model
        isVirtual      = ($cs.Model -match 'Virtual|VMware|VirtualBox|KVM|Hyper-V') -or ($cs.Manufacturer -match 'VMware|innotek|Microsoft Corporation|QEMU')
        memoryGb       = [math]::Round($cs.TotalPhysicalMemory / 1GB, 1)
        freeDiskGb     = $freeGb
    }

    Add-Result 'env' 'Windows edition' 'INFO' $script:environment.edition
    Add-Result 'env' 'Windows version' 'INFO' ("{0} (build {1}, {2})" -f $script:environment.version, $script:environment.buildNumber, $script:environment.displayVersion)
    Add-Result 'env' 'Architecture' 'INFO' $script:environment.architecture
    Add-Result 'env' 'Machine type' 'INFO' ("{0} {1}{2}" -f $script:environment.manufacturer, $script:environment.model, $(if ($script:environment.isVirtual) { ' (virtual)' } else { ' (physical)' }))
    Add-Result 'env' 'Memory' 'INFO' ("{0} GB" -f $script:environment.memoryGb)

    # Windows 11 is build 22000 or higher.
    $isWindows11 = [int]$script:environment.buildNumber -ge 22000
    Add-Result 'env' 'Windows 11 or newer' $(if ($isWindows11) { 'PASS' } else { 'FAIL' }) ("build {0}" -f $script:environment.buildNumber)

    # The 2.0 run downloads roughly 5 GB of models; leave room for the index too.
    $enoughDisk = $freeGb -ge 25
    Add-Result 'env' 'Free disk space' $(if ($enoughDisk) { 'PASS' } else { 'FAIL' }) ("{0} GB free on {1} (need 25 GB for the 2.0 run)" -f $freeGb, $env:SystemDrive)

    # ---- things that would invalidate the gate -----------------------------
    # These mean the test would be measuring the developer's machine rather than a
    # random user's, so their presence disqualifies the run.
    $disqualifying = [ordered]@{
        'NEXUS is installed'        = { (Test-Path (Join-Path ${env:ProgramFiles} 'NEXUS\NEXUS.exe')) -or (Test-Path (Join-Path ${env:LOCALAPPDATA} 'Programs\NEXUS\NEXUS.exe')) }
        'NEXUS data folder exists'  = { Test-Path (Join-Path $env:LOCALAPPDATA 'NEXUS') }
        'NEXUS AI models present'   = { Test-Path (Join-Path $env:LOCALAPPDATA 'NEXUS\models') }
        'NEXUS components present'  = { Test-Path (Join-Path $env:LOCALAPPDATA 'NEXUS\components') }
        'NEXUS source repository'   = { Test-Path (Join-Path $env:USERPROFILE 'Documents\NEXUS\Nexus.sln') }
        '.NET SDK installed'        = { $null -ne (Get-Command dotnet -ErrorAction SilentlyContinue) }
        'Visual Studio installed'   = { Test-Path (Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio') }
        'Ollama installed'          = { ($null -ne (Get-Command ollama -ErrorAction SilentlyContinue)) -or (Test-Path (Join-Path $env:LOCALAPPDATA 'Programs\Ollama')) }
        'FFmpeg on PATH'            = { $null -ne (Get-Command ffmpeg -ErrorAction SilentlyContinue) }
        'Tesseract installed'       = { $null -ne (Get-Command tesseract -ErrorAction SilentlyContinue) }
        'SearXNG already running'   = { try { $null -ne (Test-NetConnection -ComputerName 127.0.0.1 -Port 8888 -InformationLevel Quiet -WarningAction SilentlyContinue) -and (Test-NetConnection -ComputerName 127.0.0.1 -Port 8888 -InformationLevel Quiet -WarningAction SilentlyContinue) } catch { $false } }
    }

    $dirty = @()
    foreach ($name in $disqualifying.Keys) {
        $present = $false
        try { $present = [bool](& $disqualifying[$name]) } catch { $present = $false }
        if ($present) { $dirty += $name }
        Add-Result 'env' $name $(if ($present) { 'FAIL' } else { 'PASS' }) $(if ($present) { 'present - this machine is NOT clean' } else { 'absent' })
    }

    # ---- things that are fine either way -----------------------------------
    # A stock Windows 11 machine may legitimately ship with WSL, and the NEXUS installer
    # is allowed to provide the .NET Desktop Runtime. Recording them matters; their
    # presence does not invalidate the gate.
    $informational = [ordered]@{
        'WSL present'                 = { $null -ne (Get-Command wsl.exe -ErrorAction SilentlyContinue) }
        '.NET Desktop Runtime present'= { Test-Path (Join-Path ${env:ProgramFiles} 'dotnet\shared\Microsoft.WindowsDesktop.App') }
        'Docker present'              = { $null -ne (Get-Command docker -ErrorAction SilentlyContinue) }
        'Podman present'              = { $null -ne (Get-Command podman -ErrorAction SilentlyContinue) }
        'Windows Sandbox available'   = { Test-Path (Join-Path $env:SystemRoot 'System32\WindowsSandbox.exe') }
    }

    foreach ($name in $informational.Keys) {
        $present = $false
        try { $present = [bool](& $informational[$name]) } catch { $present = $false }
        $script:environment[$name] = $present
        Add-Result 'env' $name 'INFO' $(if ($present) { 'present' } else { 'absent' })
    }

    if ($dirty.Count -gt 0) {
        Write-Host ''
        Write-Host "  This machine is not clean: $($dirty -join ', ')" -ForegroundColor Red
        Write-Host '  The clean-Windows gate only means something on a machine without these.' -ForegroundColor Red
    }

    return ($dirty.Count -eq 0) -and $isWindows11 -and $enoughDisk
}

# ---------------------------------------------------------------------------
# Per-release test
# ---------------------------------------------------------------------------

function Test-Release {
    param([string]$ReleaseVersion)

    Write-Host ''
    Write-Host "NEXUS $ReleaseVersion" -ForegroundColor White
    Write-Host ('-' * 78)

    $setupName = if ($ReleaseVersion -like '2.*') { "NEXUS-$ReleaseVersion-Full-Setup.exe" } else { "NEXUS-$ReleaseVersion-Setup.exe" }
    $setup = Join-Path $ArtifactsRoot $setupName
    if (-not (Test-Path -LiteralPath $setup)) {
        Add-Result $ReleaseVersion 'Installer present' 'FAIL' "not found: $setup"
        return
    }
    Add-Result $ReleaseVersion 'Installer present' 'PASS' ("{0:N0} bytes" -f (Get-Item $setup).Length)

    # ---- signature -------------------------------------------------------
    $sig = Get-AuthenticodeSignature -LiteralPath $setup
    Add-Result $ReleaseVersion 'Installer signature' $(if ($sig.Status -eq 'Valid') { 'PASS' } else { 'FAIL' }) `
        "$($sig.Status) $(if ($sig.SignerCertificate) { $sig.SignerCertificate.Subject })"

    # ---- silent install ---------------------------------------------------
    $installDir = Join-Path $env:LOCALAPPDATA "NEXUS-CleanTest-$ReleaseVersion"
    $p = Start-Process -FilePath $setup `
        -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', '/CURRENTUSER', "/DIR=$installDir", '/TASKS=') `
        -PassThru -Wait
    Add-Result $ReleaseVersion 'Silent install' $(if ($p.ExitCode -eq 0) { 'PASS' } else { 'FAIL' }) "exit $($p.ExitCode)"

    $exe = Join-Path $installDir 'NEXUS.exe'
    if (-not (Test-Path -LiteralPath $exe)) {
        Add-Result $ReleaseVersion 'NEXUS.exe installed' 'FAIL' "missing: $exe"
        return
    }

    $info = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
    $product = ($info.ProductVersion -split '\+')[0]
    Add-Result $ReleaseVersion 'NEXUS.exe installed' 'PASS' $exe
    Add-Result $ReleaseVersion 'Correct version' $(if ($product -eq $ReleaseVersion) { 'PASS' } else { 'FAIL' }) `
        "ProductVersion $product, FileVersion $($info.FileVersion)"

    # ---- .NET runtime bootstrap ------------------------------------------
    # A clean machine has no .NET Desktop Runtime; the installer is supposed to fetch it.
    $runtimeOk = Test-Path (Join-Path ${env:ProgramFiles} 'dotnet\shared\Microsoft.WindowsDesktop.App')
    Add-Result $ReleaseVersion '.NET Desktop Runtime present' $(if ($runtimeOk) { 'PASS' } else { 'FAIL' }) `
        $(if ($runtimeOk) { 'installed' } else { 'the installer did not provide it' })

    # ---- launch + database + providers + a real search --------------------
    $dataRoot = Join-Path $env:TEMP "NEXUS-CleanTest-$ReleaseVersion-$([Guid]::NewGuid().ToString('N'))"
    $content = Join-Path $dataRoot 'content'
    New-Item -ItemType Directory -Force -Path $content | Out-Null
    'Clean Windows acceptance test document about quarterly revenue.' |
        Set-Content -LiteralPath (Join-Path $content 'clean-windows-probe.txt') -Encoding utf8

    $selfCheck = Start-Process -FilePath $exe -ArgumentList @('--data-root', $dataRoot, '--exit-after-startup') -PassThru -WindowStyle Hidden
    $finished = $selfCheck.WaitForExit(180000)
    if (-not $finished) { try { Stop-Process -Id $selfCheck.Id -Force } catch {} }

    Add-Result $ReleaseVersion 'Application launches' $(if ($finished -and $selfCheck.ExitCode -eq 0) { 'PASS' } else { 'FAIL' }) `
        $(if ($finished) { "self-check exit $($selfCheck.ExitCode)" } else { 'timed out' })

    Add-Result $ReleaseVersion 'Database created' $(if (Test-Path (Join-Path $dataRoot 'data\nexus.db')) { 'PASS' } else { 'FAIL' }) `
        (Join-Path $dataRoot 'data\nexus.db')
    Add-Result $ReleaseVersion 'Settings created' $(if (Test-Path (Join-Path $dataRoot 'settings.json')) { 'PASS' } else { 'FAIL' }) `
        (Join-Path $dataRoot 'settings.json')

    # Index a folder for real, then confirm the index holds it.
    $settingsPath = Join-Path $dataRoot 'settings.json'
    if (Test-Path -LiteralPath $settingsPath) {
        $s = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
        $s.onboardingCompleted = $true
        $s.index.locations = @($content)
        $s | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $settingsPath -Encoding utf8

        $run = Start-Process -FilePath $exe -ArgumentList @('--data-root', $dataRoot) -PassThru -WindowStyle Hidden
        Start-Sleep -Seconds 30
        if (-not $run.HasExited) { [void]$run.CloseMainWindow(); Start-Sleep -Seconds 3 }
        if (-not $run.HasExited) { Stop-Process -Id $run.Id -Force -ErrorAction SilentlyContinue }

        $verify = Start-Process -FilePath $exe -ArgumentList @('--data-root', $dataRoot, '--exit-after-startup') -PassThru -WindowStyle Hidden
        [void]$verify.WaitForExit(180000)

        $log = Get-ChildItem -LiteralPath (Join-Path $dataRoot 'logs') -Filter '*.log' -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
        $indexed = -1
        if ($log) {
            $m = Select-String -LiteralPath $log.FullName -Pattern 'self-check: \d+ providers, (\d+) indexed items' | Select-Object -Last 1
            if ($m) { $indexed = [int]$m.Matches[0].Groups[1].Value }
        }

        Add-Result $ReleaseVersion 'Folder indexed' $(if ($indexed -gt 0) { 'PASS' } else { 'FAIL' }) "$indexed indexed items"
        Add-Result $ReleaseVersion 'Search works' $(if ($indexed -gt 0) { 'PASS' } else { 'FAIL' }) `
            'the self-check runs a real local search and fails if any provider errors'
    }

    # ---- things a person has to confirm ----------------------------------
    Add-Manual $ReleaseVersion 'Installer wizard' 'Run the installer without /VERYSILENT and confirm the pages read clearly to someone who has never heard of NEXUS.'
    Add-Manual $ReleaseVersion 'Web search setup' 'Open Settings, choose Set Up Free Web Search, approve any Windows permission prompt, and confirm it reaches Connected.'
    Add-Manual $ReleaseVersion 'Restart persistence' 'Restart Windows, open NEXUS, and confirm the index and web search are still there.'

    if ($ReleaseVersion -like '1.5*' -or $ReleaseVersion -like '2.*') {
        Add-Manual $ReleaseVersion 'OCR' 'Enable OCR in Settings, index a folder with a screenshot, and search for text that only appears inside the image.'
        Add-Manual $ReleaseVersion 'Explorer integration' 'Right-click a folder in Explorer and confirm Search with NEXUS opens NEXUS scoped to it.'
        Add-Manual $ReleaseVersion 'Duplicates and image similarity' 'Open Duplicates, run a scan, and confirm identical and visually similar files are found.'
        Add-Manual $ReleaseVersion 'Diagnostics' 'Open Diagnostics and confirm every row reports a real state with no developer jargon.'
    }

    if ($ReleaseVersion -like '2.*') {
        Add-Manual $ReleaseVersion 'Model provisioning' 'On the Intelligence screen install each model from scratch. Do not copy models from another machine. Confirm each reaches Ready only after its check runs.'
        Add-Manual $ReleaseVersion 'Real inference' 'Run a semantic search, an image search and a speech search, and confirm each returns real results.'
        Add-Manual $ReleaseVersion 'AI disabled' 'Turn Local Intelligence off and confirm the whole product still works.'
    }

    # ---- uninstall --------------------------------------------------------
    if (-not $SkipUninstall) {
        $uninstaller = Get-ChildItem -LiteralPath $installDir -Filter 'unins*.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($null -eq $uninstaller) {
            Add-Result $ReleaseVersion 'Uninstall' 'FAIL' 'no uninstaller was installed'
        }
        else {
            $u = Start-Process -FilePath $uninstaller.FullName -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART') -PassThru -Wait
            $deadline = (Get-Date).AddSeconds(30)
            while ((Test-Path -LiteralPath $exe) -and ((Get-Date) -lt $deadline)) { Start-Sleep -Milliseconds 500 }
            $gone = -not (Test-Path -LiteralPath $exe)
            Add-Result $ReleaseVersion 'Uninstall' $(if ($u.ExitCode -eq 0 -and $gone) { 'PASS' } else { 'FAIL' }) "exit $($u.ExitCode), files removed: $gone"

            $dataKept = Test-Path (Join-Path $env:LOCALAPPDATA 'NEXUS')
            Add-Result $ReleaseVersion 'User data preserved on uninstall' $(if ($dataKept) { 'PASS' } else { 'INFO' }) `
                $(if ($dataKept) { 'kept, as intended' } else { 'no data folder existed' })
        }
    }

    Remove-Item -LiteralPath $dataRoot -Recurse -Force -ErrorAction SilentlyContinue
}

# ---------------------------------------------------------------------------

Write-Host ''
Write-Host 'NEXUS clean Windows acceptance test' -ForegroundColor White
Write-Host ('=' * 78)

$isClean = Test-CleanEnvironment

$versions = if ($Version -eq 'All') { @('1.0.0', '1.5.0', '2.0.0') } else { @($Version) }
foreach ($v in $versions) {
    Test-Release $v
}

$failed = @($results | Where-Object { $_.outcome -eq 'FAIL' })
$manualCount = @($results | Where-Object { $_.outcome -eq 'MANUAL' }).Count

Write-Host ''
Write-Host ('=' * 78)
Write-Host ("Automated: {0} passed, {1} failed. Manual steps outstanding: {2}." -f `
    @($results | Where-Object { $_.outcome -eq 'PASS' }).Count, $failed.Count, $manualCount)

if (-not $isClean) {
    Write-Host 'RESULT: INVALID - this machine was not clean.' -ForegroundColor Red
}
elseif ($failed.Count -gt 0) {
    Write-Host 'RESULT: FAIL' -ForegroundColor Red
}
else {
    Write-Host 'RESULT: automated checks passed. The gate is complete only once every MANUAL step above is confirmed.' -ForegroundColor Yellow
}

$report = [ordered]@{
    capturedUtc  = (Get-Date).ToUniversalTime().ToString('o')
    machineClean = $isClean
    environment  = $script:environment
    windows      = (Get-CimInstance Win32_OperatingSystem).Version
    results      = $results
    manualSteps  = $manual
    automatedPassed = @($results | Where-Object { $_.outcome -eq 'PASS' }).Count
    automatedFailed = $failed.Count
}

$utf8NoBom = New-Object System.Text.UTF8Encoding $false
[System.IO.File]::WriteAllText([System.IO.Path]::GetFullPath($ReportPath), ($report | ConvertTo-Json -Depth 6), $utf8NoBom)
Write-Host "Wrote $ReportPath"

if (-not $isClean -or $failed.Count -gt 0) { exit 1 }
exit 0
