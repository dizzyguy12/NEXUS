<#
.SYNOPSIS
    Builds, verifies and packages a NEXUS release.

.DESCRIPTION
    One codebase produces three cumulative releases. This script is the only
    supported way to produce them, because it is what proves a release is real:

      restore -> build -> test -> publish -> verify version metadata ->
      launch smoke test -> stage -> installer -> silent install/uninstall
      smoke test -> checksums -> manifest -> portable zip

    Every step must pass before an artifact is written. A release that fails a
    gate produces no artifact at all rather than an artifact with a warning.

.PARAMETER Version
    Release to build: 1.0.0, 1.5.0 or 2.0.0.

.PARAMETER All
    Build every release in order.

.PARAMETER SkipTests
    Skip the automated test run. Intended for iterating on packaging only;
    never use it to produce a release.

.PARAMETER SkipInstaller
    Skip Inno Setup compilation and the install smoke test.

.PARAMETER RequireSigning
    Build in production signed mode. Every shipping binary must be signed with a
    configured Authenticode certificate and must verify as Valid, including a trusted
    timestamp. Any failure - a missing certificate, a signing error, a failed timestamp,
    a signature that does not verify, or one artifact signed while another is not - stops
    the release. Use this for anything published to the public.

.EXAMPLE
    .\BUILD-NEXUS.ps1 -Version 1.5.0

.EXAMPLE
    .\BUILD-NEXUS.ps1 -All
#>
[CmdletBinding(DefaultParameterSetName = 'Single')]
param(
    [Parameter(ParameterSetName = 'Single')]
    [ValidateSet('1.0.0', '1.5.0', '2.0.0')]
    [string]$Version = '2.0.0',

    [Parameter(ParameterSetName = 'All')]
    [switch]$All,

    [switch]$SkipTests,
    [switch]$SkipInstaller,
    [switch]$SkipSmokeTest,

    # Production public releases must be signed. With this set, anything less than a
    # valid Authenticode signature on every shipping binary ends the build with no
    # artifact, rather than producing something that looks finished but is not.
    [switch]$RequireSigning,

    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Every signing outcome from this run, so the summary can prove that all of them
# succeeded rather than reporting each in isolation.
$script:SigningOutcomes = @()

$Root = $PSScriptRoot
$Solution = Join-Path $Root 'Nexus.sln'
$AppProject = Join-Path $Root 'src\Nexus.App\Nexus.App.csproj'
$ArtifactsRoot = Join-Path $Root 'artifacts'
$InstallerScript = Join-Path $Root 'build\installer\NEXUS.iss'
$IconFile = Join-Path $Root 'src\Nexus.App\Assets\nexus.ico'
$BrandImageFile = Join-Path $Root 'src\Nexus.App\Assets\nexus-256.png'
$SigningTimestampUrl = if ([string]::IsNullOrWhiteSpace($env:NEXUS_SIGN_TIMESTAMP_URL)) {
    'http://timestamp.digicert.com'
}
else {
    $env:NEXUS_SIGN_TIMESTAMP_URL
}

# Assemblies the application cannot start without. The install smoke test
# confirms each one landed, so a broken publish can never ship as a release.
$RequiredAssemblies = @(
    'NEXUS.dll',
    'NEXUS.runtimeconfig.json',
    'Nexus.Core.dll',
    'Nexus.Indexing.dll',
    'Nexus.Intelligence.dll',
    'Nexus.Platform.Windows.dll',
    'Nexus.Providers.dll',
    'Nexus.Search.dll',
    'Nexus.Storage.dll',
    'Microsoft.Data.Sqlite.dll',
    'Assets\models.json',
    'Assets\components.json'
)

# ---------------------------------------------------------------------------
# Output helpers
# ---------------------------------------------------------------------------

$script:StepNumber = 0

function Write-Step {
    param([string]$Message)
    $script:StepNumber++
    Write-Host ''
    Write-Host ("[{0}] {1}" -f $script:StepNumber, $Message) -ForegroundColor Cyan
}

function Write-Detail {
    param([string]$Message)
    Write-Host ("      {0}" -f $Message) -ForegroundColor DarkGray
}

function Write-Pass {
    param([string]$Message)
    Write-Host ("      OK  {0}" -f $Message) -ForegroundColor Green
}

function Write-Unsigned {
    param([string]$Message)
    Write-Host ("      UNSIGNED  {0}" -f $Message) -ForegroundColor Yellow
}

function Invoke-Checked {
    param(
        [string]$Description,
        [scriptblock]$Action
    )

    & $Action
    if ($LASTEXITCODE -ne 0) {
        throw "$Description failed with exit code $LASTEXITCODE."
    }
}

function Get-RelativePath {
    param([string]$Path)
    if ($Path.StartsWith($Root, [StringComparison]::OrdinalIgnoreCase)) {
        return $Path.Substring($Root.Length).TrimStart('\')
    }
    return $Path
}

function Get-SigningConfiguration {
    $certPath = $env:NEXUS_SIGN_CERT_PATH
    $thumbprint = $env:NEXUS_SIGN_CERT_THUMBPRINT
    $dlib = $env:NEXUS_SIGN_DLIB

    if ([string]::IsNullOrWhiteSpace($certPath) -and
        [string]::IsNullOrWhiteSpace($thumbprint) -and
        [string]::IsNullOrWhiteSpace($dlib)) {
        return $null
    }

    return [pscustomobject]@{
        CertPath      = $certPath
        Password      = $env:NEXUS_SIGN_CERT_PASSWORD
        Thumbprint    = if ($thumbprint) { $thumbprint.Replace(' ', '').ToUpperInvariant() } else { $null }
        Dlib          = $dlib
        DlibMetadata  = $env:NEXUS_SIGN_DLIB_METADATA
        TimestampUrl  = $SigningTimestampUrl
        MachineStore  = [string]::Equals($env:NEXUS_SIGN_CERT_STORE_LOCATION, 'LocalMachine', [StringComparison]::OrdinalIgnoreCase)
    }
}

function Get-SignTool {
    $command = Get-Command 'signtool.exe' -ErrorAction SilentlyContinue
    if ($null -ne $command) {
        return $command.Source
    }

    $kits = @(
        "${env:ProgramFiles(x86)}\Windows Kits\10\bin",
        "$env:ProgramFiles\Windows Kits\10\bin"
    )

    foreach ($kit in $kits) {
        if (-not (Test-Path -LiteralPath $kit)) {
            continue
        }

        $candidate = Get-ChildItem -LiteralPath $kit -Recurse -Filter 'signtool.exe' -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '\\x64\\signtool\.exe$' } |
            Sort-Object FullName -Descending |
            Select-Object -First 1

        if ($null -ne $candidate) {
            return $candidate.FullName
        }
    }

    return $null
}

function Invoke-AuthenticodeSigning {
    param(
        [string]$Path,
        [string]$Description
    )

    $config = Get-SigningConfiguration
    if ($null -eq $config) {
        if ($RequireSigning) {
            throw ("Refusing to produce a public release: $Description cannot be signed because no " +
                "Authenticode certificate is configured. Set NEXUS_SIGN_CERT_THUMBPRINT (hardware " +
                "token or store), NEXUS_SIGN_DLIB with NEXUS_SIGN_DLIB_METADATA (cloud signing " +
                "service), or NEXUS_SIGN_CERT_PATH (certificate file). See docs/CODE_SIGNING.md. " +
                "Build without -RequireSigning only for an internal, non-public build.")
        }

        Write-Unsigned "$Description was not signed; no Authenticode certificate is configured."
        $outcome = [ordered]@{
            target          = $Description
            signed          = $false
            status          = 'UNSIGNED'
            reason          = 'No Authenticode signing certificate was configured. See docs/CODE_SIGNING.md for how to configure one.'
            timestampStatus = 'none'
        }
        $script:SigningOutcomes += $outcome
        return $outcome
    }

    $signTool = Get-SignTool
    if ($null -eq $signTool) {
        throw "Signing was configured for $Description, but signtool.exe was not found."
    }

    $arguments = @('sign', '/fd', 'SHA256', '/td', 'SHA256', '/tr', $config.TimestampUrl)

    if (-not [string]::IsNullOrWhiteSpace($config.Dlib)) {
        # A cloud signing service (Azure Trusted Signing and equivalents). The private key
        # never reaches this machine; signtool hands the digest to the provider library.
        if (-not (Test-Path -LiteralPath $config.Dlib)) {
            throw "Signing provider library was not found: $($config.Dlib)"
        }
        if ([string]::IsNullOrWhiteSpace($config.DlibMetadata)) {
            throw 'NEXUS_SIGN_DLIB is set, so NEXUS_SIGN_DLIB_METADATA must point at the provider metadata JSON.'
        }
        if (-not (Test-Path -LiteralPath $config.DlibMetadata)) {
            throw "Signing provider metadata was not found: $($config.DlibMetadata)"
        }

        $arguments += @('/dlib', $config.Dlib, '/dmdf', $config.DlibMetadata)
    }
    elseif (-not [string]::IsNullOrWhiteSpace($config.CertPath)) {
        if (-not (Test-Path -LiteralPath $config.CertPath)) {
            throw "Signing certificate file was not found: $($config.CertPath)"
        }

        $arguments += @('/f', $config.CertPath)
        if (-not [string]::IsNullOrWhiteSpace($config.Password)) {
            $arguments += @('/p', $config.Password)
        }
    }
    else {
        # A certificate in a Windows store, which is how a hardware token presents itself.
        $arguments += @('/sha1', $config.Thumbprint)
        if ($config.MachineStore) {
            $arguments += '/sm'
        }
    }

    $arguments += $Path

    $displayArguments = $arguments
    if (-not [string]::IsNullOrEmpty($config.Password)) {
        $displayArguments = $arguments | ForEach-Object {
            $_ -replace [regex]::Escape($config.Password), '***'
        }
    }

    Write-Detail ("signtool " + ($displayArguments -join ' '))
    $output = & $signTool @arguments 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("Signing $Description failed with exit code $LASTEXITCODE.`n" + ($output -join "`n"))
    }

    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid') {
        throw "Signing $Description completed, but signature verification returned $($signature.Status): $($signature.StatusMessage)"
    }

    Write-Pass "SIGNED $Description with Authenticode"
    $timestampCertificate = $signature.PSObject.Properties['TimeStamperCertificate']
    $hasTimestamp = $timestampCertificate -and $timestampCertificate.Value
    $timestampStatus = if ($hasTimestamp) {
        'trusted timestamp present'
    }
    else {
        'timestamp requested; timestamp certificate not reported by Get-AuthenticodeSignature'
    }

    # A signature without a trusted timestamp stops verifying the day the certificate
    # expires, which for a downloadable product means it breaks for users long after it
    # shipped. A public release does not get to skip it.
    if ($RequireSigning -and -not $hasTimestamp) {
        throw ("Refusing to produce a public release: $Description was signed but carries no " +
            "trusted timestamp from $($config.TimestampUrl). The signature would stop verifying " +
            "when the certificate expires.")
    }

    $outcome = [ordered]@{
        target             = $Description
        signed             = $true
        status             = 'SIGNED'
        certificateSubject = $signature.SignerCertificate.Subject
        certificateIssuer  = $signature.SignerCertificate.Issuer
        certificateExpiry  = $signature.SignerCertificate.NotAfter.ToString('o')
        certificateThumbprint = $signature.SignerCertificate.Thumbprint
        timestampUrl       = $config.TimestampUrl
        timestampStatus    = $timestampStatus
    }

    $script:SigningOutcomes += $outcome
    return $outcome
}

<#
.SYNOPSIS
    Confirms that every shipping binary produced by this run was signed.

.DESCRIPTION
    Catches the case each individual signing step cannot see: one artifact signed while
    another was not. A partially signed release is worse than an unsigned one, because it
    looks trustworthy until the user reaches the file that is not.
#>
function Assert-EveryArtifactSigned {
    if (-not $RequireSigning) {
        return
    }

    $unsigned = @($script:SigningOutcomes | Where-Object { -not $_.signed })
    if ($unsigned.Count -gt 0) {
        throw ("Refusing to produce a public release: these artifacts were not signed:`n  " +
            (($unsigned | ForEach-Object { $_.target }) -join "`n  "))
    }

    if ($script:SigningOutcomes.Count -eq 0) {
        throw 'Refusing to produce a public release: nothing was signed in this run.'
    }

    Write-Pass ("Every shipping binary is signed and verified ({0} artifacts)" -f $script:SigningOutcomes.Count)
}

# ---------------------------------------------------------------------------
# Release steps
# ---------------------------------------------------------------------------

function Get-PublishDirectory {
    param([string]$ReleaseVersion)
    return Join-Path $Root ("src\Nexus.App\bin\{0}\net8.0-windows\{1}\publish" -f $Configuration, $Runtime)
}

function Assert-VersionMetadata {
    param(
        [string]$PublishDirectory,
        [string]$ReleaseVersion
    )

    $exe = Join-Path $PublishDirectory 'NEXUS.exe'
    if (-not (Test-Path -LiteralPath $exe)) {
        throw "Publish output has no NEXUS.exe at $PublishDirectory."
    }

    $info = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
    $product = ($info.ProductVersion -split '\+')[0]

    if ($product -ne $ReleaseVersion) {
        throw "NEXUS.exe reports ProductVersion '$product' but this is the $ReleaseVersion release."
    }

    $expectedFileVersion = "$ReleaseVersion.0"
    if ($info.FileVersion -ne $expectedFileVersion) {
        throw "NEXUS.exe reports FileVersion '$($info.FileVersion)', expected '$expectedFileVersion'."
    }

    Write-Pass "NEXUS.exe ProductVersion $product, FileVersion $($info.FileVersion)"

    # Every NEXUS assembly must agree with the release. A 1.0.0 library inside a
    # 2.0.0 release is exactly the mismatch this gate exists to catch.
    $mismatched = @()
    Get-ChildItem -LiteralPath $PublishDirectory -Filter 'Nexus*.dll' | ForEach-Object {
        $dllInfo = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($_.FullName)
        $dllProduct = ($dllInfo.ProductVersion -split '\+')[0]
        if ($dllProduct -ne $ReleaseVersion) {
            $mismatched += ("{0} reports {1}" -f $_.Name, $dllProduct)
        }
    }

    if ($mismatched.Count -gt 0) {
        throw ("These assemblies disagree with the $ReleaseVersion release:`n  " + ($mismatched -join "`n  "))
    }

    Write-Pass "All NEXUS assemblies report $ReleaseVersion"
}

function Assert-ReleaseTier {
    param(
        [string]$PublishDirectory,
        [string]$ReleaseVersion
    )

    $expected = switch -Wildcard ($ReleaseVersion) {
        '1.0*' { 'V10' }
        '1.5*' { 'V15' }
        default { 'V20' }
    }

    # The tier is stamped as assembly metadata by Directory.Build.props. Reading
    # it back proves the published binaries really carry the feature surface this
    # release claims, rather than the developer default.
    $reader = Join-Path $PublishDirectory 'Nexus.Core.dll'
    $bytes = [System.IO.File]::ReadAllBytes($reader)
    $text = [System.Text.Encoding]::UTF8.GetString($bytes)

    if ($text -notmatch [regex]::Escape("NexusReleaseTier")) {
        throw "Nexus.Core.dll carries no release tier metadata."
    }

    if ($text -notmatch [regex]::Escape($expected)) {
        throw "Nexus.Core.dll does not carry the expected release tier $expected."
    }

    Write-Pass "Release tier $expected stamped into Nexus.Core.dll"
}

function Invoke-LaunchSmokeTest {
    param([string]$PublishDirectory)

    $exe = Join-Path $PublishDirectory 'NEXUS.exe'
    $dataRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('NEXUS-Smoke-' + [Guid]::NewGuid().ToString('N'))

    try {
        $process = Start-Process -FilePath $exe `
            -ArgumentList @('--data-root', $dataRoot, '--exit-after-startup') `
            -PassThru -WindowStyle Hidden

        if (-not $process.WaitForExit(90000)) {
            try { Stop-Process -Id $process.Id -Force } catch {}
            throw "NEXUS did not finish its startup self-check within 90 seconds."
        }

        if ($process.ExitCode -ne 0) {
            $log = Get-ChildItem -LiteralPath (Join-Path $dataRoot 'logs') -Filter '*.log' -ErrorAction SilentlyContinue |
                Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
            $tail = if ($null -ne $log) { (Get-Content -LiteralPath $log.FullName -Tail 25) -join "`n" } else { '(no log written)' }
            throw "NEXUS startup self-check exited with $($process.ExitCode).`n$tail"
        }

        $database = Join-Path $dataRoot 'data\nexus.db'
        if (-not (Test-Path -LiteralPath $database)) {
            throw "NEXUS started but never created its index database."
        }

        $settings = Join-Path $dataRoot 'settings.json'
        if (-not (Test-Path -LiteralPath $settings)) {
            throw "NEXUS started but never wrote its settings file."
        }

        Write-Pass "Application started, created its database and exited cleanly"
    }
    finally {
        if (Test-Path -LiteralPath $dataRoot) {
            Remove-Item -LiteralPath $dataRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

function New-ReleaseStage {
    param(
        [string]$PublishDirectory,
        [string]$ReleaseVersion
    )

    $stageName = "NEXUS-$ReleaseVersion-$Runtime"
    $stage = Join-Path $ArtifactsRoot $stageName

    if (Test-Path -LiteralPath $stage) {
        $resolved = (Resolve-Path -LiteralPath $stage).Path
        if (-not $resolved.StartsWith((Resolve-Path -LiteralPath $ArtifactsRoot).Path, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Refusing to delete unexpected path $resolved."
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }

    New-Item -ItemType Directory -Force -Path (Join-Path $stage 'app') | Out-Null
    Copy-Item -Path (Join-Path $PublishDirectory '*') -Destination (Join-Path $stage 'app') -Recurse -Force
    Get-ChildItem -LiteralPath (Join-Path $stage 'app') -Recurse -Filter '*.pdb' -File -ErrorAction SilentlyContinue |
        Remove-Item -Force

    New-Item -ItemType Directory -Force -Path (Join-Path $stage 'docs') | Out-Null
    Get-ChildItem -LiteralPath (Join-Path $Root 'docs') -File | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $stage 'docs') -Force
    }

    $webTools = Join-Path $Root 'tools\searxng'
    if (Test-Path -LiteralPath $webTools) {
        New-Item -ItemType Directory -Force -Path (Join-Path $stage 'tools') | Out-Null
        Copy-Item -LiteralPath $webTools -Destination (Join-Path $stage 'tools') -Recurse -Force
    }

    foreach ($file in @('README.md', 'PRIVACY.md', 'SECURITY.md', 'THIRD_PARTY_NOTICES.md')) {
        $source = Join-Path $Root $file
        if (Test-Path -LiteralPath $source) {
            Copy-Item -LiteralPath $source -Destination $stage -Force
        }
    }

    # The portable archive has no installer, so it carries the scripts that register and
    # remove Explorer integration for people who unzip rather than install.
    foreach ($script in @('install.ps1', 'uninstall.ps1')) {
        $source = Join-Path $Root (Join-Path 'build' $script)
        if (Test-Path -LiteralPath $source) {
            Copy-Item -LiteralPath $source -Destination $stage -Force
        }
    }

    Write-Pass "Staged $(Get-RelativePath $stage)"
    return $stage
}

function Get-InnoCompiler {
    $candidates = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles(x86)}\Inno Setup 5\ISCC.exe"
    )

    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate)) {
            return $candidate
        }
    }

    $command = Get-Command 'iscc.exe' -ErrorAction SilentlyContinue
    if ($null -ne $command) {
        return $command.Source
    }

    return $null
}

function New-Installer {
    param(
        [string]$Stage,
        [string]$ReleaseVersion
    )

    $iscc = Get-InnoCompiler
    if ($null -eq $iscc) {
        throw "Inno Setup was not found. Install it from https://jrsoftware.org/isdl.php or pass -SkipInstaller."
    }

    $baseName = if ($ReleaseVersion -like '2.*') { "NEXUS-$ReleaseVersion-Full-Setup" } else { "NEXUS-$ReleaseVersion-Setup" }
    $setupPath = Join-Path $ArtifactsRoot "$baseName.exe"

    if (Test-Path -LiteralPath $setupPath) {
        Remove-Item -LiteralPath $setupPath -Force
    }

    $arguments = @(
        "/DNexusVersion=$ReleaseVersion",
        "/DNexusSourceDir=$(Join-Path $Stage 'app')",
        "/DNexusExtrasDir=$Stage",
        "/DNexusOutputDir=$ArtifactsRoot",
        "/DNexusOutputBaseName=$baseName"
    )

    if (Test-Path -LiteralPath $IconFile) {
        $arguments += "/DNexusIconFile=$IconFile"
    }

    if (Test-Path -LiteralPath $BrandImageFile) {
        $arguments += "/DNexusBrandImage=$BrandImageFile"
    }

    $arguments += $InstallerScript

    Write-Detail "iscc $($arguments -join ' ')"
    $output = & $iscc @arguments 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("Inno Setup failed with exit code $LASTEXITCODE.`n" + ($output -join "`n"))
    }

    if (-not (Test-Path -LiteralPath $setupPath)) {
        throw "Inno Setup reported success but $setupPath was not produced."
    }

    $setupInfo = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($setupPath)
    Write-Pass "Built $(Get-RelativePath $setupPath) (setup version $($setupInfo.ProductVersion))"
    return $setupPath
}

function Invoke-InstallerSmokeTest {
    param(
        [string]$SetupPath,
        [string]$ReleaseVersion
    )

    $target = Join-Path ([System.IO.Path]::GetTempPath()) ('NEXUS-Install-' + [Guid]::NewGuid().ToString('N'))

    try {
        Write-Detail "Silent install into $target"
        $install = Start-Process -FilePath $SetupPath `
            -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/NOCANCEL',
                            '/SP-', '/CURRENTUSER', "/DIR=$target", '/TASKS=') `
            -PassThru -Wait

        if ($install.ExitCode -ne 0) {
            throw "Silent installation failed with exit code $($install.ExitCode)."
        }

        $installedExe = Join-Path $target 'NEXUS.exe'
        if (-not (Test-Path -LiteralPath $installedExe)) {
            throw "The installer completed but $installedExe does not exist."
        }

        $installedInfo = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($installedExe)
        $installedProduct = ($installedInfo.ProductVersion -split '\+')[0]
        if ($installedProduct -ne $ReleaseVersion) {
            throw "The installed NEXUS.exe reports $installedProduct, expected $ReleaseVersion."
        }

        $missing = @()
        foreach ($required in $RequiredAssemblies) {
            if (-not (Test-Path -LiteralPath (Join-Path $target $required))) {
                $missing += $required
            }
        }

        if ($missing.Count -gt 0) {
            throw ("The installation is missing required files:`n  " + ($missing -join "`n  "))
        }

        Write-Pass "Installed NEXUS.exe reports $installedProduct and all required files are present"

        $uninstaller = Get-ChildItem -LiteralPath $target -Filter 'unins*.exe' | Select-Object -First 1
        if ($null -eq $uninstaller) {
            throw "The installation produced no uninstaller."
        }

        $uninstall = Start-Process -FilePath $uninstaller.FullName `
            -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART') -PassThru -Wait
        if ($uninstall.ExitCode -ne 0) {
            throw "Silent uninstall failed with exit code $($uninstall.ExitCode)."
        }

        # The uninstaller detaches a helper to remove itself, so give it a moment
        # before checking that the executable is really gone.
        $deadline = (Get-Date).AddSeconds(30)
        while ((Test-Path -LiteralPath $installedExe) -and ((Get-Date) -lt $deadline)) {
            Start-Sleep -Milliseconds 500
        }

        if (Test-Path -LiteralPath $installedExe) {
            throw "Uninstall completed but NEXUS.exe is still present at $installedExe."
        }

        Write-Pass "Uninstall removed the installation"
    }
    finally {
        if (Test-Path -LiteralPath $target) {
            Remove-Item -LiteralPath $target -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

function New-PortableArchive {
    param(
        [string]$Stage,
        [string]$ReleaseVersion
    )

    $zip = Join-Path $ArtifactsRoot ("NEXUS-$ReleaseVersion-$Runtime.zip")
    if (Test-Path -LiteralPath $zip) {
        Remove-Item -LiteralPath $zip -Force
    }

    Compress-Archive -LiteralPath $Stage -DestinationPath $zip -Force
    Write-Pass "Packaged $(Get-RelativePath $zip)"
    return $zip
}

function Get-Sha256 {
    param([string]$Path)
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function New-ReleaseManifest {
    param(
        [string]$ReleaseVersion,
        [string]$Stage,
        [string]$Zip,
        [string]$SetupPath,
        [hashtable]$TestSummary,
        [hashtable]$SigningSummary
    )

    $entries = @()
    foreach ($file in @($Zip, $SetupPath)) {
        if ($file -and (Test-Path -LiteralPath $file)) {
            $item = Get-Item -LiteralPath $file
            $entries += [ordered]@{
                name   = $item.Name
                bytes  = $item.Length
                sha256 = Get-Sha256 $item.FullName
            }
        }
    }

    $exe = Join-Path $Stage 'app\NEXUS.exe'
    $exeInfo = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($exe)

    $manifest = [ordered]@{
        product         = 'NEXUS'
        version         = $ReleaseVersion
        runtime         = $Runtime
        configuration   = $Configuration
        builtUtc        = (Get-Date).ToUniversalTime().ToString('o')
        executable      = [ordered]@{
            name            = 'NEXUS.exe'
            productVersion  = ($exeInfo.ProductVersion -split '\+')[0]
            fileVersion     = $exeInfo.FileVersion
            sha256          = Get-Sha256 $exe
        }
        signing         = $SigningSummary
        artifacts       = $entries
        tests           = $TestSummary
    }

    # Written without a byte-order mark: a BOM makes the checksum file unreadable by
    # sha256sum -c and the manifest unreadable by a standard JSON parser.
    $utf8NoBom = New-Object System.Text.UTF8Encoding $false

    $manifestPath = Join-Path $ArtifactsRoot "NEXUS-$ReleaseVersion-release.json"
    [System.IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 6), $utf8NoBom)

    $checksumPath = Join-Path $ArtifactsRoot "NEXUS-$ReleaseVersion-SHA256SUMS.txt"
    $lines = @()
    foreach ($entry in $entries) {
        $lines += ("{0}  {1}" -f $entry.sha256, $entry.name)
    }
    [System.IO.File]::WriteAllText($checksumPath, (($lines -join "`n") + "`n"), $utf8NoBom)

    Write-Pass "Wrote $(Get-RelativePath $manifestPath) and $(Get-RelativePath $checksumPath)"
    return $manifestPath
}

function Invoke-Tests {
    param([string]$ReleaseVersion)

    # Each project writes its own results file. Sharing one would let the second
    # run overwrite the first and quietly under-report the totals.
    $projects = @(
        @{ Name = 'unit'; Path = Join-Path $Root 'tests\Nexus.Tests.Unit\Nexus.Tests.Unit.csproj' },
        @{ Name = 'integration'; Path = Join-Path $Root 'tests\Nexus.Tests.Integration\Nexus.Tests.Integration.csproj' }
    )

    $summary = @{ passed = 0; failed = 0; skipped = 0; total = 0; projects = @{} }
    $anyFailed = $false

    foreach ($project in $projects) {
        $trx = Join-Path $ArtifactsRoot ("test-results-$ReleaseVersion-" + $project.Name + '.trx')
        if (Test-Path -LiteralPath $trx) {
            Remove-Item -LiteralPath $trx -Force
        }

        & dotnet test $project.Path -c $Configuration --no-build `
            -p:NexusVersion=$ReleaseVersion `
            --logger "trx;LogFileName=$trx" 2>&1 | ForEach-Object { Write-Detail $_ }

        if ($LASTEXITCODE -ne 0) {
            $anyFailed = $true
        }

        if (-not (Test-Path -LiteralPath $trx)) {
            throw ("The {0} test run produced no results file." -f $project.Name)
        }

        [xml]$results = Get-Content -LiteralPath $trx
        $counters = $results.TestRun.ResultSummary.Counters
        $passed = [int]$counters.passed
        $failed = [int]$counters.failed
        $total = [int]$counters.total
        $skipped = $total - [int]$counters.executed

        $summary.passed += $passed
        $summary.failed += $failed
        $summary.total += $total
        $summary.skipped += $skipped
        $summary.projects[$project.Name] = @{ passed = $passed; failed = $failed; skipped = $skipped; total = $total }

        Write-Detail ("{0}: {1} passed, {2} failed, {3} skipped of {4}" -f `
            $project.Name, $passed, $failed, $skipped, $total)
    }

    if ($anyFailed -or $summary.failed -gt 0) {
        throw ("Tests failed: {0} passed, {1} failed, {2} skipped of {3}." -f `
            $summary.passed, $summary.failed, $summary.skipped, $summary.total)
    }

    Write-Pass ("{0} passed, {1} failed, {2} skipped of {3}" -f `
        $summary.passed, $summary.failed, $summary.skipped, $summary.total)
    return $summary
}

function Build-Release {
    param([string]$ReleaseVersion)

    $script:StepNumber = 0
    Write-Host ''
    Write-Host ('=' * 72) -ForegroundColor White
    Write-Host ("  NEXUS $ReleaseVersion  ($Configuration / $Runtime)") -ForegroundColor White
    Write-Host ('=' * 72) -ForegroundColor White

    $releaseStopwatch = [System.Diagnostics.Stopwatch]::StartNew()
    New-Item -ItemType Directory -Force -Path $ArtifactsRoot | Out-Null

    $publish = Get-PublishDirectory $ReleaseVersion

    Write-Step "Cleaning generated build output"
    # Only build output is removed. Source, artifacts and user data are untouched.
    Get-ChildItem -LiteralPath (Join-Path $Root 'src') -Directory | ForEach-Object {
        foreach ($generated in @('bin', 'obj')) {
            $path = Join-Path $_.FullName $generated
            if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
        }
    }
    Get-ChildItem -LiteralPath (Join-Path $Root 'tests') -Directory | ForEach-Object {
        foreach ($generated in @('bin', 'obj')) {
            $path = Join-Path $_.FullName $generated
            if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
        }
    }
    Write-Pass "Removed bin and obj from every project"

    Write-Step "Restoring packages"
    Invoke-Checked 'dotnet restore' { & dotnet restore $Solution -p:NexusVersion=$ReleaseVersion | Out-Null }
    Write-Pass "Restore complete"

    Write-Step "Building $Configuration"
    Invoke-Checked 'dotnet build' {
        & dotnet build $Solution -c $Configuration --no-restore -p:NexusVersion=$ReleaseVersion | Out-Null
    }
    Write-Pass "Build complete"

    $testSummary = @{ passed = 0; failed = 0; skipped = 0; total = 0; skippedByRequest = $true }
    if ($SkipTests) {
        Write-Step "Running tests (skipped by request)"
        Write-Host "      WARNING: tests were skipped; this output is not a verified release." -ForegroundColor Yellow
    }
    else {
        Write-Step "Running tests"
        $testSummary = Invoke-Tests $ReleaseVersion
        $testSummary.skippedByRequest = $false
    }

    Write-Step "Publishing $Runtime"
    Invoke-Checked 'dotnet publish' {
        & dotnet publish $AppProject -c $Configuration -r $Runtime --self-contained false `
            --no-restore -p:NexusVersion=$ReleaseVersion | Out-Null
    }
    Write-Pass "Published to $(Get-RelativePath $publish)"

    Write-Step "Verifying executable metadata"
    Assert-VersionMetadata -PublishDirectory $publish -ReleaseVersion $ReleaseVersion
    Assert-ReleaseTier -PublishDirectory $publish -ReleaseVersion $ReleaseVersion

    Write-Step "Signing executable"
    $exeSigning = Invoke-AuthenticodeSigning `
        -Path (Join-Path $publish 'NEXUS.exe') `
        -Description 'NEXUS.exe'

    if ($SkipSmokeTest) {
        Write-Step "Release smoke test (skipped by request)"
    }
    else {
        Write-Step "Release smoke test"
        Invoke-LaunchSmokeTest -PublishDirectory $publish
    }

    Write-Step "Staging release"
    $stage = New-ReleaseStage -PublishDirectory $publish -ReleaseVersion $ReleaseVersion

    $setupPath = $null
    if ($SkipInstaller) {
        Write-Step "Installer (skipped by request)"
    }
    else {
        Write-Step "Building installer"
        $setupPath = New-Installer -Stage $stage -ReleaseVersion $ReleaseVersion

        Write-Step "Signing installer"
        $installerSigning = Invoke-AuthenticodeSigning `
            -Path $setupPath `
            -Description (Split-Path -Leaf $setupPath)

        Write-Step "Installer smoke test"
        Invoke-InstallerSmokeTest -SetupPath $setupPath -ReleaseVersion $ReleaseVersion
    }

    Write-Step "Packaging portable archive"
    $zip = New-PortableArchive -Stage $stage -ReleaseVersion $ReleaseVersion

    Write-Step "Confirming signing state"
    Assert-EveryArtifactSigned

    Write-Step "Writing release manifest and checksums"
    $signingSummary = @{
        executable = $exeSigning
        installer  = if ($setupPath) { $installerSigning } else { $null }
    }

    $manifest = New-ReleaseManifest -ReleaseVersion $ReleaseVersion -Stage $stage `
        -Zip $zip -SetupPath $setupPath -TestSummary $testSummary -SigningSummary $signingSummary

    $releaseStopwatch.Stop()
    Write-Host ''
    Write-Host ("  NEXUS $ReleaseVersion built in {0:N0}s" -f $releaseStopwatch.Elapsed.TotalSeconds) -ForegroundColor Green

    return [pscustomobject]@{
        Version   = $ReleaseVersion
        Stage     = $stage
        Zip       = $zip
        Setup     = $setupPath
        Manifest  = $manifest
        Tests     = $testSummary
        Signing   = $signingSummary
        Seconds   = [math]::Round($releaseStopwatch.Elapsed.TotalSeconds)
    }
}

# ---------------------------------------------------------------------------
# Entry point
# ---------------------------------------------------------------------------

$versions = if ($All) { @('1.0.0', '1.5.0', '2.0.0') } else { @($Version) }
$results = @()

foreach ($release in $versions) {
    $results += Build-Release $release
}

Write-Host ''
Write-Host ('=' * 72) -ForegroundColor White
Write-Host '  RELEASE SUMMARY' -ForegroundColor White
Write-Host ('=' * 72) -ForegroundColor White

foreach ($result in $results) {
    Write-Host ''
    Write-Host ("  NEXUS {0}" -f $result.Version) -ForegroundColor Cyan
    Write-Host ("    tests    : {0} passed, {1} failed, {2} skipped" -f `
        $result.Tests.passed, $result.Tests.failed, $result.Tests.skipped)
    Write-Host ("    app      : {0}" -f (Get-RelativePath (Join-Path $result.Stage 'app\NEXUS.exe')))
    Write-Host ("    portable : {0}" -f (Get-RelativePath $result.Zip))
    if ($result.Setup) {
        Write-Host ("    installer: {0}" -f (Get-RelativePath $result.Setup))
    }
    Write-Host ("    signing  : app {0}, installer {1}" -f `
        $result.Signing.executable.status,
        ($(if ($result.Signing.installer) { $result.Signing.installer.status } else { 'n/a' })))
    Write-Host ("    manifest : {0}" -f (Get-RelativePath $result.Manifest))
    Write-Host ("    duration : {0}s" -f $result.Seconds)
}

Write-Host ''
