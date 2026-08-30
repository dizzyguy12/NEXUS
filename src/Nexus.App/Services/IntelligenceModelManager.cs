namespace Nexus.App.Services;

using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nexus.Core;
using Nexus.Core.Settings;

/// <summary>Optional local intelligence module served by a model.</summary>
public enum IntelligenceModule
{
    /// <summary>Text/code embeddings for semantic search.</summary>
    Semantic = 0,

    /// <summary>Image embeddings for visual search.</summary>
    Visual,

    /// <summary>Speech-to-text transcription.</summary>
    Speech,

    /// <summary>Natural-language query interpretation.</summary>
    QueryInterpreter,
}

/// <summary>Install and health status for one optional model.</summary>
public enum ModelInstallStatus
{
    /// <summary>The model is listed but no files are present locally.</summary>
    NotInstalled = 0,

    /// <summary>An install is in progress.</summary>
    Installing,

    /// <summary>The model is installed and passes manifest verification.</summary>
    Installed,

    /// <summary>The model is installed and its module is enabled in settings.</summary>
    Enabled,

    /// <summary>The model files are present but no longer match the manifest.</summary>
    Corrupted,

    /// <summary>The model is cataloged for reference, but no verified files can be installed yet.</summary>
    NotInstallable,

    /// <summary>The current build cannot use this model.</summary>
    Unsupported,
}

/// <summary>How a model's weights reach the machine.</summary>
public enum ModelProvisioner
{
    /// <summary>NEXUS downloads and verifies the listed files itself.</summary>
    DirectDownload = 0,

    /// <summary>The local Ollama service owns the weights; NEXUS asks it to pull them.</summary>
    Ollama,
}

/// <summary>
/// Whether a model can actually run right now.
///
/// This is deliberately separate from install status: files on disk prove only that a
/// download finished. <see cref="ModelRuntimeState.Ready"/> is reported only after real
/// local inference has succeeded.
/// </summary>
public enum ModelRuntimeState
{
    /// <summary>No readiness check has been performed yet.</summary>
    Unknown = 0,

    /// <summary>The model is not installed, so it cannot be checked.</summary>
    NotInstalled,

    /// <summary>A readiness check is running.</summary>
    Loading,

    /// <summary>Real local inference succeeded.</summary>
    Ready,

    /// <summary>The model is installed but its module is switched off.</summary>
    Disabled,

    /// <summary>The model is installed but inference failed.</summary>
    Error,
}

/// <summary>Result of a real readiness check against a model.</summary>
/// <param name="State">What the check established.</param>
/// <param name="Message">Plain-language summary for the model card.</param>
/// <param name="Detail">Technical detail, shown only under technical details.</param>
/// <param name="Latency">How long the check took, when it ran.</param>
/// <param name="CheckedUtc">When the check ran.</param>
public sealed record ModelReadiness(
    ModelRuntimeState State,
    string Message,
    string? Detail = null,
    TimeSpan? Latency = null,
    DateTimeOffset? CheckedUtc = null)
{
    /// <summary>The state of a model nothing has checked yet.</summary>
    public static ModelReadiness Unknown { get; } =
        new(ModelRuntimeState.Unknown, "Not checked yet.");
}

/// <summary>
/// The runtime side of model management: pulling Ollama-hosted models and proving that an
/// installed model can really run. Kept behind an interface so the manager stays testable
/// without a local AI runtime present.
/// </summary>
public interface IModelRuntimeGateway
{
    /// <summary>True when the local runtime already holds this model.</summary>
    Task<bool> IsPulledAsync(string ollamaModel, CancellationToken cancellationToken);

    /// <summary>Asks the local runtime to download a model it hosts.</summary>
    Task PullAsync(
        string ollamaModel,
        IProgress<ModelInstallProgress>? progress,
        CancellationToken cancellationToken);

    /// <summary>Asks the local runtime to remove a model it hosts.</summary>
    Task RemoveAsync(string ollamaModel, CancellationToken cancellationToken);

    /// <summary>Runs real local inference and reports whether the model is usable.</summary>
    Task<ModelReadiness> ProbeAsync(string modelId, CancellationToken cancellationToken);
}

/// <summary>
/// The gateway used when no local AI runtime is wired up, such as in tests and in
/// releases below 2.0. It reports honestly that nothing can be checked rather than
/// pretending a model is ready.
/// </summary>
public sealed class UnavailableModelRuntimeGateway : IModelRuntimeGateway
{
    /// <summary>The single shared instance.</summary>
    public static UnavailableModelRuntimeGateway Instance { get; } = new();

    private UnavailableModelRuntimeGateway()
    {
    }

    /// <inheritdoc />
    public Task<bool> IsPulledAsync(string ollamaModel, CancellationToken cancellationToken) =>
        Task.FromResult(false);

    /// <inheritdoc />
    public Task PullAsync(
        string ollamaModel,
        IProgress<ModelInstallProgress>? progress,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("No local model runtime is available in this build.");

    /// <inheritdoc />
    public Task RemoveAsync(string ollamaModel, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task<ModelReadiness> ProbeAsync(string modelId, CancellationToken cancellationToken) =>
        Task.FromResult(new ModelReadiness(
            ModelRuntimeState.Unknown,
            "No local model runtime is available in this build."));
}

/// <summary>One file required by a model manifest.</summary>
public sealed record ModelFileManifest(
    string RelativePath,
    string? Url,
    long SizeBytes = -1,
    string? Sha256 = null);

/// <summary>Catalog metadata for one optional local model.</summary>
public sealed record IntelligenceModelManifest(
    string Id,
    string DisplayName,
    IntelligenceModule Module,
    string Purpose,
    string SourceUrl,
    string Revision,
    string License,
    long ApproxDiskBytes,
    long RequiredRamBytes,
    string RecommendedHardware,
    string Runtime,
    IReadOnlyList<ModelFileManifest> Files)
{
    /// <summary>How this model's weights are obtained.</summary>
    public ModelProvisioner Provisioner { get; init; } = ModelProvisioner.DirectDownload;

    /// <summary>Exact Ollama model name, for entries the local runtime hosts.</summary>
    public string? OllamaModel { get; init; }
}

/// <summary>Root catalog document.</summary>
public sealed record ModelCatalogManifest(int SchemaVersion, IReadOnlyList<IntelligenceModelManifest> Models);

/// <summary>Progress reported during a model install.</summary>
public sealed record ModelInstallProgress(
    string ModelId,
    string Message,
    int FilesCompleted,
    int FilesTotal,
    long BytesReceived,
    long? BytesTotal);

/// <summary>UI-ready model card.</summary>
public sealed record IntelligenceModelCard(
    IntelligenceModelManifest Manifest,
    ModelInstallStatus Status,
    bool IsInstalled,
    bool IsEnabled,
    bool CanInstall,
    string StoragePath,
    long InstalledBytes,
    string Detail)
{
    /// <summary>Catalog id.</summary>
    public string Id => Manifest.Id;

    /// <summary>Display name.</summary>
    public string Name => Manifest.DisplayName;

    /// <summary>
    /// Whether the model can actually run. Installed files alone never make this Ready:
    /// only a successful local inference does.
    /// </summary>
    public ModelReadiness Readiness { get; init; } = ModelReadiness.Unknown;

    /// <summary>Single status word shown on the model card.</summary>
    public string StatusLabel => Readiness.State == ModelRuntimeState.Ready
        ? "Ready"
        : Status switch
        {
            ModelInstallStatus.NotInstalled => "Not installed",
            ModelInstallStatus.Installing => "Installing",
            ModelInstallStatus.Corrupted => "Error",
            ModelInstallStatus.NotInstallable => "Reference only",
            ModelInstallStatus.Unsupported => "Unsupported",
            _ => Readiness.State switch
            {
                ModelRuntimeState.Error => "Error",
                ModelRuntimeState.Loading => "Loading",
                ModelRuntimeState.Disabled => "Disabled",
                _ => "Installed",
            },
        };
}

/// <summary>Installs, verifies, enables and removes optional local intelligence models.</summary>
public interface IIntelligenceModelManager
{
    /// <summary>Returns every model in the active catalog with live install status.</summary>
    Task<IReadOnlyList<IntelligenceModelCard>> GetModelsAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns one model card by id, or null when the catalog has no match.</summary>
    Task<IntelligenceModelCard?> GetModelAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>Downloads or copies model files into NEXUS-owned local storage and verifies them.</summary>
    Task InstallAsync(
        string id,
        IProgress<ModelInstallProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes local model files and disables the owning module.</summary>
    Task UninstallAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>Enables or disables a verified model's module in settings.</summary>
    Task SetEnabledAsync(string id, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>Verifies installed files against the manifest.</summary>
    Task VerifyAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a real local inference against the model and returns what it established.
    /// This is the only thing that can move a model from Installed to Ready.
    /// </summary>
    Task<ModelReadiness> CheckReadinessAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>Total bytes owned by the optional model store.</summary>
    Task<long> GetStorageBytesAsync(CancellationToken cancellationToken = default);

    /// <summary>Clears regenerable local intelligence data without touching model weights.</summary>
    Task ClearDerivedDataAsync(CancellationToken cancellationToken = default);
}

/// <summary>File-backed local model manager.</summary>
public sealed class IntelligenceModelManager : IIntelligenceModelManager
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly ISettingsService _settings;
    private readonly IHttpClientFactory _http;
    private readonly IModelRuntimeGateway _runtime;
    private readonly string _catalogPath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Creates a model manager with no local AI runtime attached.</summary>
    public IntelligenceModelManager(ISettingsService settings, IHttpClientFactory http, string catalogPath)
        : this(settings, http, UnavailableModelRuntimeGateway.Instance, catalogPath)
    {
    }

    /// <summary>Creates a model manager over the built-in catalog path.</summary>
    public IntelligenceModelManager(
        ISettingsService settings,
        IHttpClientFactory http,
        IModelRuntimeGateway runtime,
        string catalogPath)
    {
        _settings = settings;
        _http = http;
        _runtime = runtime;
        _catalogPath = catalogPath;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IntelligenceModelCard>> GetModelsAsync(CancellationToken cancellationToken = default)
    {
        var catalog = await LoadCatalogAsync(cancellationToken);
        var state = await LoadStateAsync(cancellationToken);
        var cards = new List<IntelligenceModelCard>();
        foreach (var manifest in catalog.Models.OrderBy(m => m.Module).ThenBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            cards.Add(await CreateCardAsync(manifest, state, cancellationToken));
        }

        return cards;
    }

    /// <inheritdoc />
    public async Task<IntelligenceModelCard?> GetModelAsync(string id, CancellationToken cancellationToken = default)
    {
        var catalog = await LoadCatalogAsync(cancellationToken);
        var manifest = catalog.Models.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
        if (manifest is null)
        {
            return null;
        }

        var state = await LoadStateAsync(cancellationToken);
        return await CreateCardAsync(manifest, state, cancellationToken);
    }

    /// <inheritdoc />
    public async Task InstallAsync(
        string id,
        IProgress<ModelInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        var staging = string.Empty;
        try
        {
            var catalog = await LoadCatalogAsync(cancellationToken);
            var manifest = FindRequired(catalog, id);

            if (manifest.Provisioner == ModelProvisioner.Ollama)
            {
                await InstallFromRuntimeAsync(manifest, progress, cancellationToken);
                return;
            }

            var files = NormalizeFiles(manifest);
            if (files.Count == 0)
            {
                throw new NotSupportedException("No verified downloadable files are listed for this model manifest yet.");
            }

            EnsureFreeSpace(files.Sum(f => Math.Max(f.SizeBytes, 0)));

            var state = await LoadStateAsync(cancellationToken);
            state.Models[manifest.Id] = new ModelStateEntry
            {
                Status = ModelInstallStatus.Installing,
                Revision = manifest.Revision,
                InstalledUtc = DateTimeOffset.UtcNow,
            };
            await SaveStateAsync(state, cancellationToken);

            staging = Path.Combine(NexusPaths.ModelDirectory, ".install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);

            var completed = 0;
            long received = 0;
            long? total = files.Any(f => f.SizeBytes < 0) ? null : files.Sum(f => f.SizeBytes);
            progress?.Report(new ModelInstallProgress(manifest.Id, "Preparing install", completed, files.Count, received, total));

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var target = Path.Combine(staging, ValidateRelativePath(file.RelativePath));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await DownloadFileAsync(file, target, bytes =>
                {
                    progress?.Report(new ModelInstallProgress(
                        manifest.Id,
                        "Installing " + file.RelativePath,
                        completed,
                        files.Count,
                        received + bytes,
                        total));
                }, cancellationToken);

                var length = new FileInfo(target).Length;
                if (file.SizeBytes >= 0 && length != file.SizeBytes)
                {
                    throw new InvalidDataException($"Model file {file.RelativePath} had {length} bytes, expected {file.SizeBytes}.");
                }

                await VerifyFileAsync(target, file, cancellationToken);
                received += length;
                completed++;
                progress?.Report(new ModelInstallProgress(manifest.Id, "Verified " + file.RelativePath, completed, files.Count, received, total));
            }

            var targetDirectory = GetModelDirectory(manifest.Id);
            DeleteDirectoryInsideModelRoot(targetDirectory);
            Directory.Move(staging, targetDirectory);
            staging = string.Empty;

            var bytes = MeasureDirectory(targetDirectory);
            state.Models[manifest.Id] = new ModelStateEntry
            {
                Status = ModelInstallStatus.Installed,
                Revision = manifest.Revision,
                InstalledUtc = DateTimeOffset.UtcNow,
                Bytes = bytes,
            };
            await SaveStateAsync(state, cancellationToken);
            progress?.Report(new ModelInstallProgress(manifest.Id, "Installed", completed, files.Count, bytes, bytes));
        }
        catch (OperationCanceledException)
        {
            if (!string.IsNullOrEmpty(staging))
            {
                TryDeleteDirectoryInsideModelRoot(staging);
            }

            await ClearInstallingStateAsync(id);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NotSupportedException and not KeyNotFoundException)
        {
            await MarkCorruptedAsync(id, ex.Message, cancellationToken);
            if (!string.IsNullOrEmpty(staging))
            {
                TryDeleteDirectoryInsideModelRoot(staging);
            }

            throw;
        }
        finally
        {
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
            var manifest = FindRequired(catalog, id);

            if (manifest.Provisioner == ModelProvisioner.Ollama)
            {
                if (RequireOllamaName(manifest) is { Length: > 0 } ollamaModel)
                {
                    await _runtime.RemoveAsync(ollamaModel, cancellationToken);
                }
            }
            else
            {
                DeleteDirectoryInsideModelRoot(GetModelDirectory(manifest.Id));
            }

            var state = await LoadStateAsync(cancellationToken);
            state.Models.Remove(manifest.Id);
            await SaveStateAsync(state, cancellationToken);

            await SetModuleEnabledAsync(manifest.Module, manifest.Id, false, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task SetEnabledAsync(string id, bool enabled, CancellationToken cancellationToken = default)
    {
        var catalog = await LoadCatalogAsync(cancellationToken);
        var manifest = FindRequired(catalog, id);
        if (enabled)
        {
            await VerifyAsync(id, cancellationToken);
        }

        await SetModuleEnabledAsync(manifest.Module, manifest.Id, enabled, cancellationToken);
    }

    /// <inheritdoc />
    public async Task VerifyAsync(string id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var catalog = await LoadCatalogAsync(cancellationToken);
            var manifest = FindRequired(catalog, id);

            if (manifest.Provisioner == ModelProvisioner.Ollama)
            {
                var ollamaModel = RequireOllamaName(manifest);
                if (!await _runtime.IsPulledAsync(ollamaModel, cancellationToken))
                {
                    throw new FileNotFoundException(
                        "The local runtime does not hold " + ollamaModel + ".", ollamaModel);
                }

                return;
            }

            var files = NormalizeFiles(manifest);
            if (files.Count == 0)
            {
                throw new NotSupportedException("This catalog entry has no verified model files to inspect.");
            }

            var directory = GetModelDirectory(manifest.Id);
            if (!Directory.Exists(directory))
            {
                throw new FileNotFoundException("Model files are not installed.", directory);
            }

            foreach (var file in files)
            {
                var path = Path.Combine(directory, ValidateRelativePath(file.RelativePath));
                await VerifyFileAsync(path, file, cancellationToken);
            }

            var state = await LoadStateAsync(cancellationToken);
            state.Models[manifest.Id] = new ModelStateEntry
            {
                Status = ModelInstallStatus.Installed,
                Revision = manifest.Revision,
                InstalledUtc = state.Models.TryGetValue(manifest.Id, out var previous)
                    ? previous.InstalledUtc
                    : DateTimeOffset.UtcNow,
                Bytes = MeasureDirectory(directory),
            };
            await SaveStateAsync(state, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NotSupportedException and not KeyNotFoundException)
        {
            await MarkCorruptedAsync(id, ex.Message, cancellationToken);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public Task<long> GetStorageBytesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(MeasureDirectory(NexusPaths.ModelDirectory));

    /// <inheritdoc />
    public Task ClearDerivedDataAsync(CancellationToken cancellationToken = default)
    {
        DeleteDirectoryInsideIntelligenceRoot(NexusPaths.EmbeddingsDirectory);
        DeleteDirectoryInsideIntelligenceRoot(NexusPaths.TranscriptsDirectory);
        Directory.CreateDirectory(NexusPaths.EmbeddingsDirectory);
        Directory.CreateDirectory(NexusPaths.TranscriptsDirectory);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task<ModelReadiness> CheckReadinessAsync(string id, CancellationToken cancellationToken = default)
    {
        var catalog = await LoadCatalogAsync(cancellationToken);
        var manifest = FindRequired(catalog, id);

        if (!await IsPresentAsync(manifest, cancellationToken))
        {
            return new ModelReadiness(
                ModelRuntimeState.NotInstalled,
                "Install this model before it can be checked.",
                CheckedUtc: DateTimeOffset.UtcNow);
        }

        return await _runtime.ProbeAsync(manifest.Id, cancellationToken);
    }

    /// <summary>Asks the local runtime to download a model it hosts, then confirms it landed.</summary>
    private async Task InstallFromRuntimeAsync(
        IntelligenceModelManifest manifest,
        IProgress<ModelInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var ollamaModel = RequireOllamaName(manifest);
        EnsureFreeSpace(manifest.ApproxDiskBytes);

        var state = await LoadStateAsync(cancellationToken);
        state.Models[manifest.Id] = new ModelStateEntry
        {
            Status = ModelInstallStatus.Installing,
            Revision = manifest.Revision,
            InstalledUtc = DateTimeOffset.UtcNow,
        };
        await SaveStateAsync(state, cancellationToken);

        try
        {
            await _runtime.PullAsync(ollamaModel, progress, cancellationToken);

            if (!await _runtime.IsPulledAsync(ollamaModel, cancellationToken))
            {
                throw new InvalidDataException(
                    "The local runtime reported success but does not list " + ollamaModel + ".");
            }

            state = await LoadStateAsync(cancellationToken);
            state.Models[manifest.Id] = new ModelStateEntry
            {
                Status = ModelInstallStatus.Installed,
                Revision = manifest.Revision,
                InstalledUtc = DateTimeOffset.UtcNow,
                Bytes = manifest.ApproxDiskBytes,
            };
            await SaveStateAsync(state, cancellationToken);
            progress?.Report(new ModelInstallProgress(
                manifest.Id, "Installed", 1, 1, manifest.ApproxDiskBytes, manifest.ApproxDiskBytes));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await MarkCorruptedAsync(manifest.Id, ex.Message, cancellationToken);
            throw;
        }
    }

    private static string RequireOllamaName(IntelligenceModelManifest manifest) =>
        manifest.OllamaModel is { Length: > 0 } name
            ? name
            : throw new InvalidDataException(
                "Catalog entry " + manifest.Id + " is runtime-hosted but names no runtime model.");

    /// <summary>True when the model's weights are present, however they were provisioned.</summary>
    private async Task<bool> IsPresentAsync(
        IntelligenceModelManifest manifest,
        CancellationToken cancellationToken)
    {
        if (manifest.Provisioner == ModelProvisioner.Ollama)
        {
            return manifest.OllamaModel is { Length: > 0 } name
                && await _runtime.IsPulledAsync(name, cancellationToken);
        }

        return Directory.Exists(GetModelDirectory(manifest.Id));
    }

    private async Task<IntelligenceModelCard> CreateCardAsync(
        IntelligenceModelManifest manifest,
        ModelStateDocument state,
        CancellationToken cancellationToken)
    {
        state.Models.TryGetValue(manifest.Id, out var entry);

        if (manifest.Provisioner == ModelProvisioner.Ollama)
        {
            return await CreateRuntimeHostedCardAsync(manifest, entry, cancellationToken);
        }

        var files = NormalizeFiles(manifest);
        var modelDirectory = GetModelDirectory(manifest.Id);

        if (files.Count == 0)
        {
            return new IntelligenceModelCard(
                manifest,
                ModelInstallStatus.NotInstallable,
                IsInstalled: false,
                IsEnabled: false,
                CanInstall: false,
                modelDirectory,
                0,
                "Catalog metadata is present; verified per-file download entries are not enabled in this build.");
        }

        var status = ModelInstallStatus.NotInstalled;
        var detail = "Not installed.";
        var installed = Directory.Exists(modelDirectory) && entry is not null;
        var installedBytes = installed ? entry!.Bytes : 0;

        if (installed)
        {
            var verify = await TryVerifyManifestAsync(manifest, cancellationToken);
            if (verify is null)
            {
                var enabled = IsModuleEnabled(manifest.Module, manifest.Id);
                status = enabled ? ModelInstallStatus.Enabled : ModelInstallStatus.Installed;
                detail = enabled ? "Installed, verified and enabled." : "Installed and verified.";
                installedBytes = MeasureDirectory(modelDirectory);
            }
            else
            {
                status = ModelInstallStatus.Corrupted;
                detail = verify;
                installedBytes = MeasureDirectory(modelDirectory);
            }
        }

        return new IntelligenceModelCard(
            manifest,
            entry?.Status == ModelInstallStatus.Installing ? ModelInstallStatus.Installing : status,
            installed,
            status == ModelInstallStatus.Enabled,
            CanInstall: true,
            modelDirectory,
            installedBytes,
            entry?.Error ?? detail)
        {
            Readiness = installed && status != ModelInstallStatus.Corrupted
                ? await _runtime.ProbeAsync(manifest.Id, cancellationToken)
                : new ModelReadiness(
                    status == ModelInstallStatus.Corrupted ? ModelRuntimeState.Error : ModelRuntimeState.NotInstalled,
                    status == ModelInstallStatus.Corrupted ? detail : "Not installed."),
        };
    }

    /// <summary>
    /// Builds the card for a model the local runtime hosts. "Installed" means the runtime
    /// lists it; only a probe can make it Ready.
    /// </summary>
    private async Task<IntelligenceModelCard> CreateRuntimeHostedCardAsync(
        IntelligenceModelManifest manifest,
        ModelStateEntry? entry,
        CancellationToken cancellationToken)
    {
        var ollamaModel = manifest.OllamaModel ?? string.Empty;
        var installed = ollamaModel.Length > 0
            && await _runtime.IsPulledAsync(ollamaModel, cancellationToken);
        var enabled = installed && IsModuleEnabled(manifest.Module, manifest.Id);

        var readiness = installed
            ? await _runtime.ProbeAsync(manifest.Id, cancellationToken)
            : new ModelReadiness(ModelRuntimeState.NotInstalled, "Not downloaded by the local runtime yet.");

        var status = entry?.Status == ModelInstallStatus.Installing
            ? ModelInstallStatus.Installing
            : installed
                ? enabled ? ModelInstallStatus.Enabled : ModelInstallStatus.Installed
                : ModelInstallStatus.NotInstalled;

        return new IntelligenceModelCard(
            manifest,
            status,
            installed,
            enabled,
            CanInstall: ollamaModel.Length > 0,
            "Managed by the local Ollama service (" + ollamaModel + ")",
            installed ? manifest.ApproxDiskBytes : 0,
            readiness.Message)
        {
            Readiness = readiness,
        };
    }

    private async Task<ModelCatalogManifest> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        var path = ResolveCatalogPath();
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("The model catalog could not be found.", path);
        }

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        var catalog = await JsonSerializer.DeserializeAsync<ModelCatalogManifest>(stream, JsonOptions, cancellationToken)
            ?? throw new InvalidDataException("The model catalog was empty.");

        if (catalog.SchemaVersion <= 0)
        {
            throw new InvalidDataException("The model catalog schema version is invalid.");
        }

        return catalog with
        {
            Models = [.. catalog.Models.Where(m => !string.IsNullOrWhiteSpace(m.Id))],
        };
    }

    private string ResolveCatalogPath()
    {
        var configured = _settings.Current.Intelligence.ManifestPath;
        return !string.IsNullOrWhiteSpace(configured) && File.Exists(configured)
            ? configured
            : _catalogPath;
    }

    private async Task<ModelStateDocument> LoadStateAsync(CancellationToken cancellationToken)
    {
        var path = StateFile;
        if (!File.Exists(path))
        {
            return new ModelStateDocument();
        }

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, useAsync: true);
        var state = await JsonSerializer.DeserializeAsync<ModelStateDocument>(stream, JsonOptions, cancellationToken)
            ?? new ModelStateDocument();
        state.Models = new Dictionary<string, ModelStateEntry>(state.Models, StringComparer.OrdinalIgnoreCase);
        return state;
    }

    private async Task SaveStateAsync(ModelStateDocument state, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(NexusPaths.ModelDirectory);
        var temp = StateFile + ".tmp";
        await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
        {
            await JsonSerializer.SerializeAsync(stream, state, JsonOptions, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }

        if (File.Exists(StateFile))
        {
            File.Replace(temp, StateFile, destinationBackupFileName: null, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(temp, StateFile);
        }
    }

    private async Task MarkCorruptedAsync(string id, string error, CancellationToken cancellationToken)
    {
        var state = await LoadStateAsync(cancellationToken);
        state.Models[id] = new ModelStateEntry
        {
            Status = ModelInstallStatus.Corrupted,
            Error = error,
        };
        await SaveStateAsync(state, cancellationToken);
    }

    private async Task DownloadFileAsync(
        ModelFileManifest file,
        string target,
        Action<long> progress,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(file.Url, UriKind.Absolute, out var uri))
        {
            throw new InvalidDataException($"Model file {file.RelativePath} does not have an absolute URL.");
        }

        var temp = target + ".download";
        var completed = false;
        try
        {
            if (uri.Scheme == Uri.UriSchemeFile)
            {
                var sourcePath = uri.LocalPath;
                await using var source = new FileStream(
                    sourcePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 1024 * 128,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                await CopyToFileAsync(source, temp, progress, cancellationToken);
            }
            else if (uri.Scheme == Uri.UriSchemeHttps
                     || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            {
                using var client = _http.CreateClient("intelligence-models");

                // Model files run to gigabytes. The caller's cancellation token, not a wall
                // clock, is what ends a download.
                client.Timeout = Timeout.InfiniteTimeSpan;
                using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                await CopyToFileAsync(stream, temp, progress, cancellationToken);
            }
            else
            {
                throw new InvalidDataException(
                    "Model file URLs must use HTTPS, a local file, or loopback HTTP for offline mirrors.");
            }

            File.Move(temp, target, overwrite: true);
            completed = true;
        }
        finally
        {
            if (!completed)
            {
                TryDeleteFile(temp);
            }
        }
    }

    private static async Task CopyToFileAsync(
        Stream source,
        string target,
        Action<long> progress,
        CancellationToken cancellationToken)
    {
        await using var destination = new FileStream(
            target,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 1024 * 128,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[1024 * 128];
        long total = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            total += read;
            progress(total);
        }
    }

    private static async Task VerifyFileAsync(
        string path,
        ModelFileManifest file,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("A required model file is missing.", path);
        }

        if (file.SizeBytes >= 0)
        {
            var length = new FileInfo(path).Length;
            if (length != file.SizeBytes)
            {
                throw new InvalidDataException($"Model file {file.RelativePath} had {length} bytes, expected {file.SizeBytes}.");
            }
        }

        if (string.IsNullOrWhiteSpace(file.Sha256))
        {
            return;
        }

        var expected = NormalizeSha256(file.Sha256);
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 1024 * 128,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Model file {file.RelativePath} did not match its SHA-256.");
        }
    }

    private async Task<string?> TryVerifyManifestAsync(
        IntelligenceModelManifest manifest,
        CancellationToken cancellationToken)
    {
        try
        {
            foreach (var file in NormalizeFiles(manifest))
            {
                await VerifyFileAsync(
                    Path.Combine(GetModelDirectory(manifest.Id), ValidateRelativePath(file.RelativePath)),
                    file,
                    cancellationToken);
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return ex.Message;
        }
    }

    private async Task SetModuleEnabledAsync(
        IntelligenceModule module,
        string modelId,
        bool enabled,
        CancellationToken cancellationToken)
    {
        await _settings.UpdateAsync(s =>
        {
            s.Intelligence.Enabled = enabled || s.Intelligence.Enabled;
            var target = GetSettingsModule(s.Intelligence, module);
            target.ModelId = modelId;
            target.Enabled = enabled;
        }, cancellationToken);
    }

    private bool IsModuleEnabled(IntelligenceModule module, string modelId)
    {
        var target = GetSettingsModule(_settings.Current.Intelligence, module);
        return _settings.Current.Intelligence.Enabled
            && target.Enabled
            && string.Equals(target.ModelId, modelId, StringComparison.OrdinalIgnoreCase);
    }

    private static IntelligenceModuleSettings GetSettingsModule(IntelligenceSettings settings, IntelligenceModule module) =>
        module switch
        {
            IntelligenceModule.Semantic => settings.SemanticSearch,
            IntelligenceModule.Visual => settings.VisualSearch,
            IntelligenceModule.Speech => settings.SpeechTranscription,
            IntelligenceModule.QueryInterpreter => settings.QueryInterpreter,
            _ => settings.SemanticSearch,
        };

    private static IntelligenceModelManifest FindRequired(ModelCatalogManifest catalog, string id) =>
        catalog.Models.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? throw new KeyNotFoundException("The requested model is not listed in the active catalog.");

    private static List<ModelFileManifest> NormalizeFiles(IntelligenceModelManifest manifest) =>
        manifest.Files?
            .Where(f => !string.IsNullOrWhiteSpace(f.RelativePath))
            .ToList() ?? [];

    private static void EnsureFreeSpace(long requiredBytes)
    {
        if (requiredBytes <= 0)
        {
            return;
        }

        Directory.CreateDirectory(NexusPaths.ModelDirectory);
        var root = Path.GetPathRoot(NexusPaths.ModelDirectory);
        if (string.IsNullOrEmpty(root))
        {
            return;
        }

        var drive = new DriveInfo(root);
        var cushion = Math.Max(512L * 1024 * 1024, requiredBytes / 10);
        if (drive.AvailableFreeSpace < requiredBytes + cushion)
        {
            throw new IOException("Not enough free disk space for the selected model.");
        }
    }

    private static string ValidateRelativePath(string relativePath)
    {
        var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(normalized)
            || normalized.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Any(p => p == ".."))
        {
            throw new InvalidDataException("Model manifest file paths must stay inside the model directory.");
        }

        return normalized;
    }

    private static string GetModelDirectory(string id) =>
        Path.Combine(NexusPaths.ModelDirectory, SanitizeSegment(id));

    private static string SanitizeSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(value.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        if (sanitized.Length == 0 || sanitized is "." or "..")
        {
            throw new InvalidDataException("Model id cannot be used as a storage folder.");
        }

        return sanitized;
    }

    private static void DeleteDirectoryInsideModelRoot(string directory) =>
        DeleteDirectoryInsideRoot(directory, NexusPaths.ModelDirectory);

    private static void TryDeleteDirectoryInsideModelRoot(string directory)
    {
        try
        {
            DeleteDirectoryInsideModelRoot(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void DeleteDirectoryInsideIntelligenceRoot(string directory) =>
        DeleteDirectoryInsideRoot(directory, NexusPaths.IntelligenceDataDirectory);

    private static void DeleteDirectoryInsideRoot(string directory, string root)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var fullDirectory = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!fullDirectory.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Refusing to delete outside the NEXUS-owned storage root.");
        }

        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void TryDeleteFile(string path)
    {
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

    private async Task ClearInstallingStateAsync(string id)
    {
        try
        {
            var state = await LoadStateAsync(CancellationToken.None);
            if (state.Models.TryGetValue(id, out var entry)
                && entry.Status == ModelInstallStatus.Installing)
            {
                state.Models.Remove(id);
                await SaveStateAsync(state, CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
        }
    }

    private static long MeasureDirectory(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        try
        {
            return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Sum(file => new FileInfo(file).Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static string NormalizeSha256(string value)
    {
        var normalized = value.Trim().Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        if (normalized.Length != 64 || normalized.Any(c => !Uri.IsHexDigit(c)))
        {
            throw new InvalidDataException("Model manifest SHA-256 is invalid.");
        }

        return normalized;
    }

    private static string StateFile => Path.Combine(NexusPaths.ModelDirectory, "model-state.json");

    private sealed class ModelStateDocument
    {
        public Dictionary<string, ModelStateEntry> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class ModelStateEntry
    {
        public ModelInstallStatus Status { get; set; }

        public string Revision { get; set; } = string.Empty;

        public DateTimeOffset? InstalledUtc { get; set; }

        public long Bytes { get; set; }

        public string? Error { get; set; }
    }
}
