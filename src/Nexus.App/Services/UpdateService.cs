namespace Nexus.App.Services;

using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Nexus.Core;
using Nexus.Core.Settings;

/// <summary>Update manifest served from a static HTTPS URL.</summary>
public sealed record UpdateManifest(
    string Version,
    string DownloadUrl,
    string Sha256,
    string? ReleaseNotesUrl = null,
    string? Channel = null,
    string? Architecture = null);

/// <summary>Outcome of checking the configured update manifest.</summary>
public sealed record UpdateCheckResult(
    bool IsConfigured,
    bool IsUpdateAvailable,
    string Message,
    UpdateManifest? Manifest = null);

/// <summary>Verified downloaded update package.</summary>
public sealed record VerifiedUpdatePackage(string Path, string Version, string Sha256, string Architecture = "win-x64");

/// <summary>Verified update staged with a local install plan and helper.</summary>
public sealed record StagedUpdate(string PlanPath, string HelperScriptPath, string PackagePath, string Version, string InstallDirectory);

/// <summary>Safe update checker and package verifier.</summary>
public interface IUpdateService
{
    /// <summary>Checks the configured HTTPS manifest without downloading the update package.</summary>
    Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default);

    /// <summary>Downloads and verifies an available package into the local update staging cache.</summary>
    Task<VerifiedUpdatePackage> DownloadAndVerifyAsync(UpdateManifest manifest, CancellationToken cancellationToken = default);

    /// <summary>Validates the verified package shape and writes a crash-recoverable install plan.</summary>
    Task<StagedUpdate> StageForInstallAsync(
        VerifiedUpdatePackage package,
        string? installDirectory = null,
        CancellationToken cancellationToken = default);

    /// <summary>Launches the local helper that applies a staged update after this process exits.</summary>
    Task LaunchInstallerAsync(StagedUpdate update, int currentProcessId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Update service for static manifests. It validates HTTPS, version ordering and SHA-256
/// before staging a package, and never executes downloaded content.
/// </summary>
public sealed class UpdateService : IUpdateService
{
    /// <summary>File name of the application executable inside an update package.</summary>
    private const string ExecutableName = "NEXUS.exe";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const long MaximumExpandedUpdateBytes = 2_000L * 1024 * 1024;
    private readonly IHttpClientFactory _http;
    private readonly ISettingsService _settings;

    /// <summary>Creates the service.</summary>
    public UpdateService(IHttpClientFactory http, ISettingsService settings)
    {
        _http = http;
        _settings = settings;
    }

    /// <inheritdoc />
    public async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        var url = _settings.Current.Updates.ManifestUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            return new UpdateCheckResult(false, false, "No update manifest configured.");
        }

        if (!TryHttps(url, out var manifestUri))
        {
            return new UpdateCheckResult(false, false, "Update manifest must use HTTPS.");
        }

        using var client = _http.CreateClient("updates");
        await using var stream = await client.GetStreamAsync(manifestUri, cancellationToken);
        var manifest = await JsonSerializer.DeserializeAsync<UpdateManifest>(stream, JsonOptions, cancellationToken)
            ?? throw new InvalidDataException("Update manifest was empty.");

        ValidateManifest(manifest);

        if (!string.IsNullOrWhiteSpace(manifest.Channel)
            && !manifest.Channel.Equals(_settings.Current.Updates.Channel.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            return new UpdateCheckResult(true, false, $"Manifest is for {manifest.Channel}, current channel is {_settings.Current.Updates.Channel}.");
        }

        var offered = ParseVersion(manifest.Version);
        var current = ParseVersion(AppInfo.Version);
        return offered > current
            ? new UpdateCheckResult(true, true, $"NEXUS {manifest.Version} is available.", manifest)
            : new UpdateCheckResult(true, false, "NEXUS is up to date.", manifest);
    }

    /// <inheritdoc />
    public async Task<VerifiedUpdatePackage> DownloadAndVerifyAsync(
        UpdateManifest manifest, CancellationToken cancellationToken = default)
    {
        ValidateManifest(manifest);
        if (!TryHttps(manifest.DownloadUrl, out var downloadUri))
        {
            throw new InvalidDataException("Update download URL must use HTTPS.");
        }

        var staging = Path.Combine(NexusPaths.CacheDirectory, "updates", manifest.Version);
        Directory.CreateDirectory(staging);
        var fileName = Path.GetFileName(downloadUri.LocalPath);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = "nexus-update.bin";
        }

        var target = Path.Combine(staging, SanitizeFileName(fileName));
        using var client = _http.CreateClient("updates");
        await using (var source = await client.GetStreamAsync(downloadUri, cancellationToken))
        await using (var destination = new FileStream(
                         target,
                         FileMode.Create,
                         FileAccess.Write,
                         FileShare.None,
                         bufferSize: 1024 * 128,
                         FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            await source.CopyToAsync(destination, cancellationToken);
        }

        var actual = await ComputeSha256Async(target, cancellationToken);
        if (!actual.Equals(NormalizeSha256(manifest.Sha256), StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(target);
            throw new InvalidDataException("Downloaded update did not match the manifest SHA-256.");
        }

        return new VerifiedUpdatePackage(target, manifest.Version, actual, NormalizeArchitecture(manifest.Architecture));
    }

    /// <inheritdoc />
    public async Task<StagedUpdate> StageForInstallAsync(
        VerifiedUpdatePackage package,
        string? installDirectory = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(package.Path))
        {
            throw new FileNotFoundException("Verified update package is missing.", package.Path);
        }

        var actual = await ComputeSha256Async(package.Path, cancellationToken);
        if (!actual.Equals(NormalizeSha256(package.Sha256), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Staged update package no longer matches its SHA-256.");
        }

        if (!package.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("NEXUS updates must be ZIP release packages.");
        }

        if (!string.Equals(NormalizeArchitecture(package.Architecture), "win-x64", StringComparison.OrdinalIgnoreCase)
            || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            throw new InvalidDataException("Update package architecture does not match this NEXUS build.");
        }

        ValidateUpdateZipPackage(package.Path);

        installDirectory = string.IsNullOrWhiteSpace(installDirectory)
            ? AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : Path.GetFullPath(installDirectory);

        var staging = Path.Combine(NexusPaths.CacheDirectory, "updates", package.Version);
        Directory.CreateDirectory(staging);
        var helper = Path.Combine(staging, "apply-update.ps1");
        var plan = Path.Combine(staging, "pending-update.json");

        await File.WriteAllTextAsync(helper, UpdaterHelperScript, cancellationToken);
        var payload = new PendingUpdatePlan(
            SchemaVersion: 1,
            PackagePath: package.Path,
            Version: package.Version,
            Sha256: package.Sha256,
            Architecture: package.Architecture,
            InstallDirectory: installDirectory,
            CreatedUtc: DateTimeOffset.UtcNow);
        await File.WriteAllTextAsync(plan, JsonSerializer.Serialize(payload, JsonOptions), cancellationToken);

        return new StagedUpdate(plan, helper, package.Path, package.Version, installDirectory);
    }

    /// <inheritdoc />
    public Task LaunchInstallerAsync(StagedUpdate update, int currentProcessId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(update.PlanPath) || !File.Exists(update.HelperScriptPath))
        {
            throw new FileNotFoundException("The staged update plan is incomplete.");
        }

        var info = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-ExecutionPolicy");
        info.ArgumentList.Add("Bypass");
        info.ArgumentList.Add("-File");
        info.ArgumentList.Add(update.HelperScriptPath);
        info.ArgumentList.Add("-PlanPath");
        info.ArgumentList.Add(update.PlanPath);
        info.ArgumentList.Add("-ProcessId");
        info.ArgumentList.Add(currentProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));

        using var process = Process.Start(info)
            ?? throw new InvalidOperationException("The updater helper could not be started.");
        return Task.CompletedTask;
    }

    private static void ValidateManifest(UpdateManifest manifest)
    {
        if (ParseVersion(manifest.Version) <= new Version(0, 0, 0))
        {
            throw new InvalidDataException("Update manifest version is invalid.");
        }

        if (!TryHttps(manifest.DownloadUrl, out _))
        {
            throw new InvalidDataException("Update download URL must use HTTPS.");
        }

        if (!string.IsNullOrWhiteSpace(manifest.ReleaseNotesUrl) && !TryHttps(manifest.ReleaseNotesUrl, out _))
        {
            throw new InvalidDataException("Release notes URL must use HTTPS.");
        }

        if (!string.Equals(NormalizeArchitecture(manifest.Architecture), "win-x64", StringComparison.OrdinalIgnoreCase)
            || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            throw new InvalidDataException("Update package architecture does not match this NEXUS build.");
        }

        _ = NormalizeSha256(manifest.Sha256);
    }

    private static string NormalizeArchitecture(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "win-x64" : value.Trim().ToLowerInvariant();

    private static bool TryHttps(string value, out Uri uri) =>
        Uri.TryCreate(value, UriKind.Absolute, out uri!)
        && uri.Scheme == Uri.UriSchemeHttps;

    private static Version ParseVersion(string value)
    {
        var normalized = value.Trim();
        var dash = normalized.IndexOf('-', StringComparison.Ordinal);
        if (dash >= 0)
        {
            normalized = normalized[..dash];
        }

        return Version.TryParse(normalized, out var version) ? version : new Version(0, 0, 0);
    }

    private static string NormalizeSha256(string value)
    {
        var normalized = value.Trim().Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        if (normalized.Length != 64 || normalized.Any(c => !Uri.IsHexDigit(c)))
        {
            throw new InvalidDataException("Update manifest SHA-256 is invalid.");
        }

        return normalized;
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 1024 * 128,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash);
    }

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(value.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    private static void ValidateUpdateZipPackage(string packagePath)
    {
        using var archive = ZipFile.OpenRead(packagePath);
        var hasExecutable = false;
        long expandedBytes = 0;

        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.Length == 0)
            {
                continue;
            }

            expandedBytes += entry.Length;
            if (expandedBytes > MaximumExpandedUpdateBytes)
            {
                throw new InvalidDataException("Update package expands beyond the allowed size.");
            }

            var normalized = entry.FullName.Replace('\\', '/');
            if (Path.IsPathRooted(normalized)
                || normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(part => part == ".."))
            {
                throw new InvalidDataException("Update package contains an unsafe path.");
            }

            if (IsApplicationExecutableEntry(normalized))
            {
                hasExecutable = true;
            }
        }

        if (!hasExecutable)
        {
            throw new InvalidDataException("Update package does not contain NEXUS.exe.");
        }
    }

    /// <summary>
    /// True when an archive entry is the application executable.
    ///
    /// A release archive nests it as <c>NEXUS-x.y.z-win-x64/app/NEXUS.exe</c>, and a
    /// hand-built package may place it at <c>app/NEXUS.exe</c> or at the root. All three
    /// are accepted; a NEXUS.exe buried somewhere unrelated is not, because that is a sign
    /// the package is not the layout the updater knows how to apply.
    /// </summary>
    private static bool IsApplicationExecutableEntry(string normalizedPath)
    {
        var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0
            || !segments[^1].Equals(ExecutableName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return segments.Length switch
        {
            1 => true,
            _ => segments[^2].Equals("app", StringComparison.OrdinalIgnoreCase),
        };
    }

    private sealed record PendingUpdatePlan(
        int SchemaVersion,
        string PackagePath,
        string Version,
        string Sha256,
        string Architecture,
        string InstallDirectory,
        DateTimeOffset CreatedUtc);

    private const string UpdaterHelperScript = """
param(
    [Parameter(Mandatory = $true)][string]$PlanPath,
    [Parameter(Mandatory = $true)][int]$ProcessId
)

$ErrorActionPreference = "Stop"

function Write-UpdateLog {
    param([string]$Message)
    $Log = Join-Path (Split-Path -Parent $PlanPath) "apply-update.log"
    Add-Content -LiteralPath $Log -Value ("{0:u} {1}" -f [DateTimeOffset]::UtcNow, $Message)
}

function Restore-Backup {
    param([string]$InstallDir, [string]$BackupDir)
    if ((Test-Path -LiteralPath $BackupDir) -and -not (Test-Path -LiteralPath $InstallDir)) {
        Move-Item -LiteralPath $BackupDir -Destination $InstallDir -Force
    }
}

function Assert-SafeInstallDirectory {
    param([string]$InstallDir)
    $Full = [System.IO.Path]::GetFullPath($InstallDir)
    $Root = [System.IO.Path]::GetPathRoot($Full)
    if ([string]::IsNullOrWhiteSpace($Full) -or $Full -eq $Root) {
        throw "Unsafe install directory: $Full"
    }

    if ((Test-Path -LiteralPath $Full) -and -not (Test-Path -LiteralPath (Join-Path $Full "NEXUS.exe"))) {
        throw "Refusing to update a directory that does not contain NEXUS.exe: $Full"
    }
}

$Plan = Get-Content -LiteralPath $PlanPath -Raw | ConvertFrom-Json
if ($Plan.schemaVersion -ne 1) {
    throw "Unsupported update plan schema: $($Plan.schemaVersion)"
}

Assert-SafeInstallDirectory -InstallDir $Plan.installDirectory
$ActualHash = (Get-FileHash -LiteralPath $Plan.packagePath -Algorithm SHA256).Hash.ToUpperInvariant()
if ($ActualHash -ne $Plan.sha256.ToUpperInvariant()) {
    throw "The staged update package no longer matches its SHA-256."
}

Write-UpdateLog "Waiting for NEXUS process $ProcessId to exit."
try {
    $Process = Get-Process -Id $ProcessId -ErrorAction Stop
    Wait-Process -Id $Process.Id -Timeout 90
} catch [Microsoft.PowerShell.Commands.ProcessCommandException] {
    # Already exited.
} catch [System.TimeoutException] {
    throw "NEXUS did not exit within the update timeout."
}

$StageRoot = Join-Path (Split-Path -Parent $PlanPath) ("extract-" + [Guid]::NewGuid().ToString("N"))
$BackupDir = $Plan.installDirectory + ".rollback-" + [DateTimeOffset]::UtcNow.ToString("yyyyMMddHHmmss")

try {
    New-Item -ItemType Directory -Force -Path $StageRoot | Out-Null
    Expand-Archive -LiteralPath $Plan.packagePath -DestinationPath $StageRoot -Force
    $Candidate = Get-ChildItem -LiteralPath $StageRoot -Filter "NEXUS.exe" -Recurse |
        Where-Object { $_.FullName -match "\\app\\NEXUS\.exe$|\\NEXUS\.exe$" } |
        Select-Object -First 1
    if ($null -eq $Candidate) {
        throw "The update package does not contain NEXUS.exe."
    }

    $SourceDir = Split-Path -Parent $Candidate.FullName
    $InstallParent = Split-Path -Parent $Plan.installDirectory
    New-Item -ItemType Directory -Force -Path $InstallParent | Out-Null

    if (Test-Path -LiteralPath $Plan.installDirectory) {
        Move-Item -LiteralPath $Plan.installDirectory -Destination $BackupDir -Force
    }

    Copy-Item -LiteralPath $SourceDir -Destination $Plan.installDirectory -Recurse -Force
    $NewExe = Join-Path $Plan.installDirectory "NEXUS.exe"
    if (-not (Test-Path -LiteralPath $NewExe)) {
        throw "Updated NEXUS.exe was not installed."
    }

    Start-Process -FilePath $NewExe -WorkingDirectory $Plan.installDirectory | Out-Null
    Write-UpdateLog "Installed NEXUS $($Plan.version)."
} catch {
    Write-UpdateLog ("Update failed: " + $_.Exception.Message)
    if (Test-Path -LiteralPath $Plan.installDirectory) {
        Remove-Item -LiteralPath $Plan.installDirectory -Recurse -Force
    }
    Restore-Backup -InstallDir $Plan.installDirectory -BackupDir $BackupDir
    $OldExe = Join-Path $Plan.installDirectory "NEXUS.exe"
    if (Test-Path -LiteralPath $OldExe) {
        Start-Process -FilePath $OldExe -WorkingDirectory $Plan.installDirectory | Out-Null
    }
    throw
} finally {
    if (Test-Path -LiteralPath $StageRoot) {
        Remove-Item -LiteralPath $StageRoot -Recurse -Force
    }
}
""";
}
