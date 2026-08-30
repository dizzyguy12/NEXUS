<#
.SYNOPSIS
    Verifies the released artifacts themselves, not the build that produced them.

.DESCRIPTION
    For every release: records size, SHA-256, version metadata and Authenticode state;
    extracts the portable archive to a temporary directory and runs the application's
    startup self-check from it; silently installs the installer, checks the installed
    executable's version, launches it, and uninstalls.

    Nothing here trusts the build log. Everything is measured from the files on disk.

.EXAMPLE
    .\build\VERIFY-ARTIFACTS.ps1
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
    $ReportPath = Join-Path $PSScriptRoot '..\artifacts\artifact-verification.json'
}

$ArtifactsRoot = (Resolve-Path -LiteralPath $ArtifactsRoot).Path
$records = @()
$checks = @()
$allPassed = $true

function Add-Check {
    param([string]$Name, [bool]$Passed, [string]$Detail)
    $script:checks += [ordered]@{ name = $Name; passed = $Passed; detail = $Detail }
    $script:allPassed = $script:allPassed -and $Passed
    Write-Host ("    [{0}] {1,-34} {2}" -f $(if ($Passed) { 'PASS' } else { 'FAIL' }), $Name, $Detail) `
        -ForegroundColor $(if ($Passed) { 'Green' } else { 'Red' })
}

function Get-SignatureState {
    param([string]$Path)
    $sig = Get-AuthenticodeSignature -LiteralPath $Path
    if ($sig.Status -eq 'Valid') {
        return "Valid ($($sig.SignerCertificate.Subject))"
    }
    return [string]$sig.Status
}

function Invoke-SelfCheck {
    param([string]$Exe)
    $dataRoot = Join-Path $env:TEMP ('NEXUS-Verify-' + [Guid]::NewGuid().ToString('N'))
    try {
        $p = Start-Process -FilePath $Exe -ArgumentList @('--data-root', $dataRoot, '--exit-after-startup') `
            -PassThru -WindowStyle Hidden
        if (-not $p.WaitForExit(180000)) {
            try { Stop-Process -Id $p.Id -Force } catch {}
            return @{ ExitCode = -1; Database = $false }
        }
        return @{
            ExitCode = $p.ExitCode
            Database = Test-Path (Join-Path $dataRoot 'data\nexus.db')
        }
    }
    finally {
        Remove-Item -LiteralPath $dataRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host ''
Write-Host 'NEXUS artifact verification' -ForegroundColor White
Write-Host ('=' * 78)

foreach ($version in @('1.0.0', '1.5.0', '2.0.0')) {
    Write-Host ''
    Write-Host "NEXUS $version" -ForegroundColor Cyan

    $setupName = if ($version -like '2.*') { "NEXUS-$version-Full-Setup.exe" } else { "NEXUS-$version-Setup.exe" }
    $zip = Join-Path $ArtifactsRoot "NEXUS-$version-win-x64.zip"
    $setup = Join-Path $ArtifactsRoot $setupName
    $stagedExe = Join-Path $ArtifactsRoot "NEXUS-$version-win-x64\app\NEXUS.exe"

    # ---- record every artifact --------------------------------------------
    foreach ($file in @($zip, $setup, $stagedExe)) {
        if (-not (Test-Path -LiteralPath $file)) {
            Add-Check "$version artifact present" $false "missing: $file"
            continue
        }

        $item = Get-Item -LiteralPath $file
        $record = [ordered]@{
            release   = $version
            path      = $item.FullName
            bytes     = $item.Length
            sha256    = (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            signature = Get-SignatureState $item.FullName
        }

        if ($item.Extension -eq '.exe') {
            $info = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($item.FullName)
            $record.productVersion = ($info.ProductVersion -split '\+')[0].Trim()
            $record.fileVersion = $info.FileVersion
        }

        $script:records += $record
        Write-Host ("    {0,-34} {1,12:N0} bytes  {2}" -f $item.Name, $item.Length, $record.sha256.Substring(0, 16))
    }

    # ---- the staged executable reports the right version -------------------
    if (Test-Path -LiteralPath $stagedExe) {
        $p = ([System.Diagnostics.FileVersionInfo]::GetVersionInfo($stagedExe).ProductVersion -split '\+')[0].Trim()
        Add-Check "$version staged exe version" ($p -eq $version) "ProductVersion $p"
    }

    # ---- portable archive: extract and actually run it ---------------------
    if (Test-Path -LiteralPath $zip) {
        $extract = Join-Path $env:TEMP ('NEXUS-Zip-' + [Guid]::NewGuid().ToString('N'))
        try {
            Expand-Archive -LiteralPath $zip -DestinationPath $extract -Force
            $zipExe = Get-ChildItem -LiteralPath $extract -Recurse -Filter 'NEXUS.exe' |
                Select-Object -First 1
            if ($null -eq $zipExe) {
                Add-Check "$version zip contains NEXUS.exe" $false 'not found in the archive'
            }
            else {
                Add-Check "$version zip contains NEXUS.exe" $true $zipExe.FullName.Substring($extract.Length + 1)

                $zipVersion = ([System.Diagnostics.FileVersionInfo]::GetVersionInfo($zipExe.FullName).ProductVersion -split '\+')[0].Trim()
                Add-Check "$version zip exe version" ($zipVersion -eq $version) "ProductVersion $zipVersion"

                $result = Invoke-SelfCheck $zipExe.FullName
                Add-Check "$version zip startup smoke" (($result.ExitCode -eq 0) -and $result.Database) `
                    "self-check exit $($result.ExitCode), database created: $($result.Database)"
            }
        }
        finally {
            Remove-Item -LiteralPath $extract -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    # ---- installer: install, verify, launch, uninstall ---------------------
    if (Test-Path -LiteralPath $setup) {
        $installDir = Join-Path $env:TEMP ('NEXUS-Verify-Install-' + [Guid]::NewGuid().ToString('N'))
        try {
            $install = Start-Process -FilePath $setup `
                -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', '/CURRENTUSER', "/DIR=$installDir", '/TASKS=') `
                -PassThru -Wait
            Add-Check "$version silent install" ($install.ExitCode -eq 0) "exit $($install.ExitCode)"

            $installedExe = Join-Path $installDir 'NEXUS.exe'
            if (Test-Path -LiteralPath $installedExe) {
                $installedVersion = ([System.Diagnostics.FileVersionInfo]::GetVersionInfo($installedExe).ProductVersion -split '\+')[0].Trim()
                Add-Check "$version installed exe version" ($installedVersion -eq $version) "ProductVersion $installedVersion"

                $result = Invoke-SelfCheck $installedExe
                Add-Check "$version installed launch" (($result.ExitCode -eq 0) -and $result.Database) `
                    "self-check exit $($result.ExitCode), database created: $($result.Database)"
            }
            else {
                Add-Check "$version installed exe version" $false 'NEXUS.exe was not installed'
            }

            $uninstaller = Get-ChildItem -LiteralPath $installDir -Filter 'unins*.exe' -ErrorAction SilentlyContinue |
                Select-Object -First 1
            if ($null -eq $uninstaller) {
                Add-Check "$version uninstall" $false 'no uninstaller present'
            }
            else {
                $u = Start-Process -FilePath $uninstaller.FullName `
                    -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART') -PassThru -Wait
                $deadline = (Get-Date).AddSeconds(30)
                while ((Test-Path -LiteralPath $installedExe) -and ((Get-Date) -lt $deadline)) {
                    Start-Sleep -Milliseconds 500
                }
                Add-Check "$version uninstall" (($u.ExitCode -eq 0) -and -not (Test-Path -LiteralPath $installedExe)) `
                    "exit $($u.ExitCode)"
            }
        }
        finally {
            Remove-Item -LiteralPath $installDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

$report = [ordered]@{
    capturedUtc = (Get-Date).ToUniversalTime().ToString('o')
    passed      = $allPassed
    artifacts   = $records
    checks      = $checks
}

$utf8NoBom = New-Object System.Text.UTF8Encoding $false
[System.IO.File]::WriteAllText([System.IO.Path]::GetFullPath($ReportPath), ($report | ConvertTo-Json -Depth 6), $utf8NoBom)

Write-Host ''
Write-Host ('=' * 78)
Write-Host ("Checks: {0} passed, {1} failed." -f `
    @($checks | Where-Object { $_.passed }).Count,
    @($checks | Where-Object { -not $_.passed }).Count)
Write-Host "Wrote $ReportPath"

if ($allPassed) { Write-Host 'ARTIFACT VERIFICATION: PASS' -ForegroundColor Green; exit 0 }
Write-Host 'ARTIFACT VERIFICATION: FAIL' -ForegroundColor Red
exit 1
