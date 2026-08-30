<#
.SYNOPSIS
    Proves the Authenticode signing pipeline works, without pretending it is public signing.

.DESCRIPTION
    There is a difference between "the signing code is written" and "the signing code
    works". This script closes that gap without a production certificate.

    It creates a throwaway self-signed code-signing certificate in the current user's
    personal store, signs a COPY of a real release binary with the exact signtool
    invocation the release pipeline uses, and then checks two things:

      1. signtool actually applied a SHA-256 signature and an RFC3161 timestamp.
      2. Get-AuthenticodeSignature does NOT report Valid for it.

    The second point is the important one. A self-signed certificate is not publicly
    trusted, so the release gate must reject it. If this script ever reported Valid for a
    self-signed certificate, the gate would be broken.

    The test certificate is never installed into any trust store, never applied to a real
    artifact, and is removed again at the end.

.EXAMPLE
    .\build\VERIFY-SIGNING-PIPELINE.ps1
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
    $ReportPath = Join-Path $PSScriptRoot '..\artifacts\signing-pipeline.json'
}

$ArtifactsRoot = (Resolve-Path -LiteralPath $ArtifactsRoot).Path
$TimestampUrl = if ([string]::IsNullOrWhiteSpace($env:NEXUS_SIGN_TIMESTAMP_URL)) {
    'http://timestamp.digicert.com'
} else {
    $env:NEXUS_SIGN_TIMESTAMP_URL
}

$checks = @()
$allPassed = $true

function Add-Check {
    param([string]$Name, [bool]$Passed, [string]$Detail)
    $script:checks += [ordered]@{ name = $Name; passed = $Passed; detail = $Detail }
    $script:allPassed = $script:allPassed -and $Passed
    Write-Host ("  [{0}] {1,-44} {2}" -f $(if ($Passed) { 'PASS' } else { 'FAIL' }), $Name, $Detail) `
        -ForegroundColor $(if ($Passed) { 'Green' } else { 'Red' })
}

function Get-SignTool {
    $command = Get-Command 'signtool.exe' -ErrorAction SilentlyContinue
    if ($null -ne $command) { return $command.Source }

    foreach ($kit in @("${env:ProgramFiles(x86)}\Windows Kits\10\bin", "$env:ProgramFiles\Windows Kits\10\bin")) {
        if (-not (Test-Path -LiteralPath $kit)) { continue }
        $candidate = Get-ChildItem -LiteralPath $kit -Recurse -Filter 'signtool.exe' -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '\\x64\\signtool\.exe$' } |
            Sort-Object FullName -Descending | Select-Object -First 1
        if ($null -ne $candidate) { return $candidate.FullName }
    }
    return $null
}

Write-Host ''
Write-Host 'NEXUS signing pipeline verification (non-production)' -ForegroundColor White
Write-Host ('=' * 78)
Write-Host 'This proves the tooling works. It is NOT public code signing.' -ForegroundColor Yellow
Write-Host ''

$signTool = Get-SignTool
Add-Check 'signtool.exe located' ($null -ne $signTool) $(if ($signTool) { $signTool } else { 'not found' })
if ($null -eq $signTool) { exit 1 }

$source = Join-Path $ArtifactsRoot 'NEXUS-2.0.0-win-x64\app\NEXUS.exe'
Add-Check 'Release binary available to copy' (Test-Path -LiteralPath $source) $source
if (-not (Test-Path -LiteralPath $source)) { exit 1 }

$workspace = Join-Path $env:TEMP ('NEXUS-SignTest-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $workspace | Out-Null
$target = Join-Path $workspace 'NEXUS.exe'
Copy-Item -LiteralPath $source -Destination $target -Force

$testCert = $null
try {
    # ---- throwaway certificate, personal store only, never trusted ---------
    $testCert = New-SelfSignedCertificate `
        -Subject 'CN=NEXUS SIGNING PIPELINE TEST - NOT FOR DISTRIBUTION' `
        -Type CodeSigningCert `
        -KeyAlgorithm RSA `
        -KeyLength 3072 `
        -HashAlgorithm SHA256 `
        -CertStoreLocation 'Cert:\CurrentUser\My' `
        -NotAfter (Get-Date).AddDays(1)

    Add-Check 'Test certificate created' ($null -ne $testCert) "thumbprint $($testCert.Thumbprint)"

    # ---- the exact invocation the release pipeline uses --------------------
    $arguments = @('sign', '/fd', 'SHA256', '/td', 'SHA256', '/tr', $TimestampUrl,
                   '/sha1', $testCert.Thumbprint, $target)
    Write-Host "      signtool $($arguments -join ' ')" -ForegroundColor DarkGray
    $output = & $signTool @arguments 2>&1
    $signExit = $LASTEXITCODE

    Add-Check 'signtool applied a signature' ($signExit -eq 0) "exit $signExit"
    if ($signExit -ne 0) {
        $output | Select-Object -Last 5 | ForEach-Object { Write-Host "      $_" -ForegroundColor DarkGray }
    }

    $signature = Get-AuthenticodeSignature -LiteralPath $target

    Add-Check 'A signature is present on the file' ($signature.Status -ne 'NotSigned') "status $($signature.Status)"
    Add-Check 'Signature uses SHA-256' `
        ($null -ne $signature.SignerCertificate -and $signature.SignerCertificate.SignatureAlgorithm.FriendlyName -match '256') `
        $(if ($signature.SignerCertificate) { $signature.SignerCertificate.SignatureAlgorithm.FriendlyName } else { 'no certificate' })

    $timestamped = $null -ne $signature.TimeStamperCertificate
    Add-Check 'RFC3161 timestamp applied' $timestamped `
        $(if ($timestamped) { "timestamped by $($signature.TimeStamperCertificate.Subject)" } else { "no timestamp from $TimestampUrl" })

    # ---- the gate itself ---------------------------------------------------
    # This is the point of the whole exercise: an untrusted certificate must NOT
    # satisfy the release gate.
    Add-Check 'Untrusted certificate is REJECTED by verification' ($signature.Status -ne 'Valid') `
        "Get-AuthenticodeSignature reports $($signature.Status), which the release gate treats as a failure"

    # ---- and the real artifacts were never touched -------------------------
    $realSignature = Get-AuthenticodeSignature -LiteralPath $source
    Add-Check 'Real release binary left untouched' ($realSignature.Status -eq 'NotSigned') `
        "artifact status $($realSignature.Status)"
}
finally {
    if ($null -ne $testCert) {
        Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($testCert.Thumbprint)" -Force -ErrorAction SilentlyContinue
        $stillThere = Test-Path -LiteralPath "Cert:\CurrentUser\My\$($testCert.Thumbprint)"
        Add-Check 'Test certificate removed' (-not $stillThere) 'personal store cleaned'
    }
    Remove-Item -LiteralPath $workspace -Recurse -Force -ErrorAction SilentlyContinue

    $report = [ordered]@{
        capturedUtc  = (Get-Date).ToUniversalTime().ToString('o')
        note         = 'Non-production verification of the signing pipeline. This is NOT public code signing.'
        timestampUrl = $TimestampUrl
        signTool     = $signTool
        passed       = $allPassed
        checks       = $checks
    }
    $utf8NoBom = New-Object System.Text.UTF8Encoding $false
    [System.IO.File]::WriteAllText([System.IO.Path]::GetFullPath($ReportPath), ($report | ConvertTo-Json -Depth 6), $utf8NoBom)
}

Write-Host ''
Write-Host ('=' * 78)
if ($allPassed) {
    Write-Host 'SIGNING PIPELINE: verified working and correctly strict.' -ForegroundColor Green
    Write-Host 'The artifacts remain UNSIGNED. A trusted certificate is still required.' -ForegroundColor Yellow
    exit 0
}

Write-Host 'SIGNING PIPELINE: FAIL' -ForegroundColor Red
exit 1
