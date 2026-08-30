namespace Nexus.App.Services;

using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nexus.Core;
using Nexus.Core.Media;

/// <summary>Whether an optional third-party tool is present and usable.</summary>
public enum ComponentState
{
    /// <summary>Not installed and not found anywhere on the machine.</summary>
    NotInstalled = 0,

    /// <summary>A download is in progress.</summary>
    Installing,

    /// <summary>Present and verified by running it.</summary>
    Installed,

    /// <summary>Present on the machine but not installed by NEXUS.</summary>
    FoundOnSystem,

    /// <summary>Installed but it could not be run.</summary>
    Error,
}

/// <summary>One optional third-party tool NEXUS can install on the user's behalf.</summary>
public sealed record ComponentManifest(
    string Id,
    string DisplayName,
    string Purpose,
    string SourceUrl,
    string License,
    string LicenseUrl,
    string Version,
    string InstallDirectory,
    string ArchiveUrl,
    long ArchiveSizeBytes,
    string ArchiveSha256,
    long ApproxInstalledBytes,
    IReadOnlyList<string> Executables);

/// <summary>Root component catalog document.</summary>
public sealed record ComponentCatalog(int SchemaVersion, IReadOnlyList<ComponentManifest> Components);

/// <summary>Live status of one optional component.</summary>
public sealed record ComponentCard(
    ComponentManifest Manifest,
    ComponentState State,
    string Message,
    string? InstalledPath,
    string? DetectedVersion,
    long InstalledBytes)
{
    /// <summary>Catalog id.</summary>
    public string Id => Manifest.Id;

    /// <summary>True when NEXUS features that need this tool will work.</summary>
    public bool IsUsable => State is ComponentState.Installed or ComponentState.FoundOnSystem;
}

/// <summary>Progress reported during a component install.</summary>
public sealed record ComponentInstallProgress(
    string ComponentId,
    string Message,
    long BytesReceived,
    long? BytesTotal);

/// <summary>Installs and reports on optional third-party tools such as FFmpeg.</summary>
public interface INexusComponentManager
{
    /// <summary>Returns every catalogued component with its live state.</summary>
    Task<IReadOnlyList<ComponentCard>> GetComponentsAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns one component by id.</summary>
    Task<ComponentCard?> GetComponentAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>Downloads, verifies and installs a component into NEXUS-owned storage.</summary>
    Task InstallAsync(
        string id,
        IProgress<ComponentInstallProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Removes a NEXUS-installed component. Tools found elsewhere are left alone.</summary>
    Task UninstallAsync(string id, CancellationToken cancellationToken = default);
}

/// <summary>
/// The component manager.
///
/// NEXUS never bundles FFmpeg: it is downloaded from the publisher's own release, verified
/// against a pinned SHA-256, and only then unpacked. A tool already present on the machine
/// is used as-is and is never overwritten or deleted.
/// </summary>
public sealed class NexusComponentManager : INexusComponentManager
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Largest archive NEXUS will unpack, as a guard against a malicious or wrong file.</summary>
    private const long MaximumArchiveBytes = 1_500L * 1024 * 1024;

    /// <summary>Largest total unpacked size, as a decompression-bomb guard.</summary>
    private const long MaximumExpandedBytes = 4_000L * 1024 * 1024;

    private readonly IHttpClientFactory _http;
    private readonly ILogger<NexusComponentManager> _logger;
    private readonly string _catalogPath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Creates the component manager over a catalog file.</summary>
    public NexusComponentManager(
        IHttpClientFactory http,
        ILogger<NexusComponentManager> logger,
        string catalogPath)
    {
        _http = http;
        _logger = logger;
        _catalogPath = catalogPath;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ComponentCard>> GetComponentsAsync(CancellationToken cancellationToken = default)
    {
        var catalog = await LoadCatalogAsync(cancellationToken);
        return [.. catalog.Components.Select(Describe)];
    }

    /// <inheritdoc />
    public async Task<ComponentCard?> GetComponentAsync(string id, CancellationToken cancellationToken = default)
    {
        var catalog = await LoadCatalogAsync(cancellationToken);
        var manifest = catalog.Components
            .FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        return manifest is null ? null : Describe(manifest);
    }

    /// <inheritdoc />
    public async Task InstallAsync(
        string id,
        IProgress<ComponentInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        var staging = string.Empty;
        var archive = string.Empty;

        try
        {
            var catalog = await LoadCatalogAsync(cancellationToken);
            var manifest = catalog.Components
                .FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException("No component named " + id + " is in the catalog.");

            if (manifest.ArchiveSizeBytes > MaximumArchiveBytes)
            {
                throw new InvalidDataException(
                    "The catalog declares an archive larger than NEXUS will download.");
            }

            EnsureFreeSpace(manifest.ArchiveSizeBytes + Math.Max(manifest.ApproxInstalledBytes, 0));
            Directory.CreateDirectory(NexusPaths.ComponentDirectory);
            staging = Path.Combine(NexusPaths.ComponentDirectory, ".install-" + Guid.NewGuid().ToString("N"));
            archive = staging + ".download";
            Directory.CreateDirectory(staging);

            progress?.Report(new ComponentInstallProgress(
                manifest.Id, "Downloading " + manifest.DisplayName, 0, manifest.ArchiveSizeBytes));

            await DownloadAsync(manifest, archive, progress, cancellationToken);

            progress?.Report(new ComponentInstallProgress(
                manifest.Id, "Verifying download", manifest.ArchiveSizeBytes, manifest.ArchiveSizeBytes));
            await VerifyAsync(manifest, archive, cancellationToken);

            progress?.Report(new ComponentInstallProgress(
                manifest.Id, "Unpacking", manifest.ArchiveSizeBytes, manifest.ArchiveSizeBytes));
            ExtractExecutables(manifest, archive, staging);

            var target = ResolveInstallDirectory(manifest);
            ReplaceDirectory(staging, target);
            staging = string.Empty;

            MediaToolchain.Invalidate();
            progress?.Report(new ComponentInstallProgress(
                manifest.Id, "Installed", manifest.ArchiveSizeBytes, manifest.ArchiveSizeBytes));
            _logger.LogInformation("Installed component {Component} {Version}.", manifest.Id, manifest.Version);
        }
        finally
        {
            TryDeleteFile(archive);
            TryDeleteDirectory(staging);
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task UninstallAsync(string id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var catalog = await LoadCatalogAsync(cancellationToken);
            var manifest = catalog.Components
                .FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException("No component named " + id + " is in the catalog.");

            TryDeleteDirectory(ResolveInstallDirectory(manifest));
            MediaToolchain.Invalidate();
        }
        finally
        {
            _gate.Release();
        }
    }

    private ComponentCard Describe(ComponentManifest manifest)
    {
        var directory = ResolveInstallDirectory(manifest);
        var managed = manifest.Executables.All(name => File.Exists(Path.Combine(directory, name)));

        if (managed)
        {
            var tool = MediaToolchain.Resolve(Path.GetFileNameWithoutExtension(manifest.Executables[0]));
            return tool.IsAvailable
                ? new ComponentCard(
                    manifest,
                    ComponentState.Installed,
                    "Installed by NEXUS and verified.",
                    directory,
                    tool.Version,
                    MeasureDirectory(directory))
                : new ComponentCard(
                    manifest,
                    ComponentState.Error,
                    "The files are present but the tool could not be run.",
                    directory,
                    null,
                    MeasureDirectory(directory));
        }

        var existing = MediaToolchain.Resolve(Path.GetFileNameWithoutExtension(manifest.Executables[0]));
        if (existing.IsAvailable)
        {
            return new ComponentCard(
                manifest,
                ComponentState.FoundOnSystem,
                "Already installed on this computer; NEXUS is using it.",
                Path.GetDirectoryName(existing.Path),
                existing.Version,
                0);
        }

        return new ComponentCard(
            manifest,
            ComponentState.NotInstalled,
            "Not installed. Video and audio details are unavailable until it is.",
            null,
            null,
            0);
    }

    private static string ResolveInstallDirectory(ComponentManifest manifest)
    {
        var name = manifest.InstallDirectory;
        if (name.Length == 0
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || name is "." or "..")
        {
            throw new InvalidDataException("Component install directory name is not a simple folder name.");
        }

        return Path.Combine(NexusPaths.ComponentDirectory, name);
    }

    private async Task<ComponentCatalog> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_catalogPath))
        {
            throw new FileNotFoundException("The component catalog could not be found.", _catalogPath);
        }

        await using var stream = new FileStream(
            _catalogPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        var catalog = await JsonSerializer.DeserializeAsync<ComponentCatalog>(stream, JsonOptions, cancellationToken)
            ?? throw new InvalidDataException("The component catalog was empty.");

        return catalog with
        {
            Components = [.. catalog.Components.Where(c => !string.IsNullOrWhiteSpace(c.Id))],
        };
    }

    private async Task DownloadAsync(
        ComponentManifest manifest,
        string archivePath,
        IProgress<ComponentInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(manifest.ArchiveUrl, UriKind.Absolute, out var uri)
            || !IsAllowedSource(uri))
        {
            throw new InvalidDataException(
                "Component archives must come over HTTPS, from a local address, or from a local file.");
        }

        using var client = _http.CreateClient("nexus-components");

        // Hundreds of megabytes over a slow link is normal; cancellation, not a wall
        // clock, is what ends the download.
        client.Timeout = Timeout.InfiniteTimeSpan;

        Stream source;
        if (uri.IsFile)
        {
            source = new FileStream(
                uri.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 1024 * 128, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        else
        {
            var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            source = await response.Content.ReadAsStreamAsync(cancellationToken);
        }

        await using var _ = source;
        await using var destination = new FileStream(
            archivePath, FileMode.Create, FileAccess.Write, FileShare.None,
            bufferSize: 1024 * 128, FileOptions.Asynchronous | FileOptions.SequentialScan);

        var buffer = new byte[1024 * 128];
        long received = 0;
        int read;

        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            received += read;

            if (received > MaximumArchiveBytes)
            {
                throw new InvalidDataException("The component archive exceeded the maximum allowed size.");
            }

            progress?.Report(new ComponentInstallProgress(
                manifest.Id, "Downloading " + manifest.DisplayName, received, manifest.ArchiveSizeBytes));
        }
    }

    /// <summary>
    /// Where a component archive may come from.
    ///
    /// Remote downloads must be HTTPS: the checksum proves the bytes, but only TLS keeps
    /// the URL itself from being redirected. Plain HTTP is accepted only for a loopback
    /// mirror, and local files for offline installs, because neither crosses a network.
    /// </summary>
    private static bool IsAllowedSource(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps
        || uri.IsFile
        || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);

    private static async Task VerifyAsync(
        ComponentManifest manifest,
        string archivePath,
        CancellationToken cancellationToken)
    {
        var length = new FileInfo(archivePath).Length;
        if (manifest.ArchiveSizeBytes > 0 && length != manifest.ArchiveSizeBytes)
        {
            throw new InvalidDataException(
                $"Downloaded {length:N0} bytes but the catalog expects {manifest.ArchiveSizeBytes:N0}.");
        }

        await using var stream = new FileStream(
            archivePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1024 * 128, FileOptions.Asynchronous | FileOptions.SequentialScan);

        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
        if (!string.Equals(hash, manifest.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "The download did not match the expected SHA-256 and was discarded.");
        }
    }

    /// <summary>
    /// Copies only the executables the manifest names out of the archive.
    ///
    /// Entry paths inside an archive are untrusted: each one is matched by file name
    /// alone and written to a fixed destination, so a crafted entry cannot escape the
    /// install directory.
    /// </summary>
    private static void ExtractExecutables(ComponentManifest manifest, string archivePath, string staging)
    {
        var wanted = new HashSet<string>(manifest.Executables, StringComparer.OrdinalIgnoreCase);
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long expanded = 0;

        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var entry in archive.Entries)
        {
            if (entry.Name.Length == 0 || !wanted.Contains(entry.Name))
            {
                continue;
            }

            expanded += entry.Length;
            if (expanded > MaximumExpandedBytes)
            {
                throw new InvalidDataException("The component archive expands beyond the allowed size.");
            }

            var destination = Path.Combine(staging, entry.Name);
            entry.ExtractToFile(destination, overwrite: true);
            found.Add(entry.Name);
        }

        var missing = wanted.Except(found, StringComparer.OrdinalIgnoreCase).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidDataException(
                "The archive did not contain: " + string.Join(", ", missing) + ".");
        }
    }

    private static void ReplaceDirectory(string staging, string target)
    {
        TryDeleteDirectory(target);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Directory.Move(staging, target);
    }

    private static long MeasureDirectory(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        try
        {
            return new DirectoryInfo(directory)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .Sum(file => file.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static void EnsureFreeSpace(long requiredBytes)
    {
        if (requiredBytes <= 0)
        {
            return;
        }

        Directory.CreateDirectory(NexusPaths.ComponentDirectory);
        var root = Path.GetPathRoot(NexusPaths.ComponentDirectory);
        if (string.IsNullOrEmpty(root))
        {
            return;
        }

        var drive = new DriveInfo(root);
        var cushion = Math.Max(256L * 1024 * 1024, requiredBytes / 10);
        if (drive.AvailableFreeSpace < requiredBytes + cushion)
        {
            throw new IOException("Not enough free disk space for the selected component.");
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        if (directory.Length == 0 || !Directory.Exists(directory))
        {
            return;
        }

        // Deleting is confined to the NEXUS component root so a bad manifest can never
        // remove anything else on the machine.
        var full = Path.GetFullPath(directory);
        var root = Path.GetFullPath(NexusPaths.ComponentDirectory);
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Refusing to delete " + full + " outside the component directory.");
        }

        try
        {
            Directory.Delete(full, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A locked file leaves the old copy behind; the next install replaces it.
        }
    }

    private static void TryDeleteFile(string path)
    {
        if (path.Length == 0)
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Formats a byte count the way the component cards show it.</summary>
    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => (bytes / (1024.0 * 1024 * 1024)).ToString("0.0", CultureInfo.CurrentCulture) + " GB",
        >= 1024L * 1024 => (bytes / (1024.0 * 1024)).ToString("0", CultureInfo.CurrentCulture) + " MB",
        >= 1024 => (bytes / 1024.0).ToString("0", CultureInfo.CurrentCulture) + " KB",
        _ => bytes.ToString(CultureInfo.CurrentCulture) + " B",
    };
}
