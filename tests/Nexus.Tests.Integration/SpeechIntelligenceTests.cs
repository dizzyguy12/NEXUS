namespace Nexus.Tests.Integration;

using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Core.Indexing;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;
using Nexus.Core.Settings;
using Nexus.Intelligence.Indexing;
using Nexus.Intelligence.Models;
using Nexus.Intelligence.Providers;
using Nexus.Intelligence.Runtime;
using Nexus.Intelligence.Speech;
using Nexus.Search;
using Nexus.Storage;
using Xunit;

/// <summary>Real local Whisper pipeline tests. These require the local GGML model file.</summary>
public sealed class SpeechIntelligenceTests
{
    [WhisperFact]
    public async Task Real_whisper_runtime_loads_exact_small_model()
    {
        using var service = CreateSpeechService();
        var status = await service.GetStatusAsync();

        Assert.True(
            status.State == IntelligenceRuntimeState.Ready,
            status.Message + " " + status.Detail);
        Assert.StartsWith("small:", service.ModelVersion, StringComparison.Ordinal);
    }

    [WhisperFact]
    public async Task Real_whisper_transcribes_wav_and_transcript_provider_searches_it()
    {
        await using var db = await TempDatabase.CreateAsync();
        var locationId = await db.Store.UpsertLocationAsync(new IndexedLocation
        {
            Path = db.Directory,
            DisplayName = "Speech",
        });

        var wav = await CreateSpeechFixtureAsync(
            Path.Combine(db.Directory, "nexus-local-speech-search.wav"),
            "nexus local speech search works");
        await db.Store.UpsertFilesAsync([Write(locationId, wav)]);

        var settings = CreateSettings();
        using var speech = CreateSpeechService(settings);
        var transcripts = new SqliteTranscriptStore(db.Database);
        var indexing = new SpeechIndexingService(
            db.Store,
            speech,
            transcripts,
            NullLogger<SpeechIndexingService>.Instance);

        var indexed = await indexing.IndexBatchAsync(5, CancellationToken.None);
        Assert.True(indexed.SegmentsIndexed > 0, indexed.Message);

        var provider = new TranscriptSearchProvider(
            settings,
            indexing,
            transcripts,
            NullLogger<TranscriptSearchProvider>.Instance);
        var response = await provider.SearchAsync(new SearchRequest
        {
            Query = new QueryParser().Parse("local speech search"),
            Mode = SearchMode.Media,
            MaxResultsPerProvider = 10,
            MaxTotalResults = 10,
            ProviderTimeout = TimeSpan.FromSeconds(120),
        }, CancellationToken.None);

        Assert.Equal(ProviderOutcome.Succeeded, response.Outcome);
        var result = Assert.Single(response.Results);
        Assert.Equal(wav, result.Location);
        Assert.Equal("TRANSCRIPT MATCH", result.Meta(ResultMetadataKeys.MatchReason));
    }

    private static WhisperSpeechTranscriptionService CreateSpeechService(ISettingsService? settings = null) =>
        new(
            settings ?? CreateSettings(),
            NullLogger<WhisperSpeechTranscriptionService>.Instance);

    private static MemorySettingsService CreateSettings() =>
        new(new NexusSettings
        {
            Intelligence =
            {
                Enabled = true,
                SpeechTranscription =
                {
                    Enabled = true,
                    ModelId = IntelligenceDefaults.WhisperModelId,
                    ModelPath = IntelligenceDefaults.DefaultWhisperModelFile,
                    MaxResults = 10,
                },
            },
        });

    private static async Task<string> CreateSpeechFixtureAsync(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var escapedPath = path.Replace("'", "''", StringComparison.Ordinal);
        var escapedText = text.Replace("'", "''", StringComparison.Ordinal);
        var command =
            "Add-Type -AssemblyName System.Speech; "
            + "$s = New-Object System.Speech.Synthesis.SpeechSynthesizer; "
            + "$s.SetOutputToWaveFile('" + escapedPath + "'); "
            + "$s.Speak('" + escapedText + "'); "
            + "$s.Dispose()";

        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            ArgumentList =
            {
                "-NoProfile",
                "-Command",
                command,
            },
        }) ?? throw new InvalidOperationException("Could not start Windows PowerShell for speech synthesis.");

        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
        Assert.True(File.Exists(path), "Speech fixture was not created.");
        return path;
    }

    private static IndexedFileWrite Write(long locationId, string path)
    {
        var info = new FileInfo(path);
        var modified = info.LastWriteTimeUtc;
        var file = new IndexedFile
        {
            LocationId = locationId,
            Path = path,
            Directory = Path.GetDirectoryName(path) ?? string.Empty,
            Name = Path.GetFileName(path),
            NameWithoutExtension = Path.GetFileNameWithoutExtension(path),
            Extension = "wav",
            Kind = ResultKind.Audio,
            IsDirectory = false,
            SizeBytes = info.Length,
            CreatedUtc = info.CreationTimeUtc,
            ModifiedUtc = modified,
            IndexedUtc = DateTimeOffset.UtcNow,
            State = IndexEntryState.MetadataOnly,
            Fingerprint = IndexedFile.BuildFingerprint(info.Length, modified),
        };

        return new IndexedFileWrite
        {
            File = file,
            SearchableName = file.Name + " " + file.NameWithoutExtension,
            SearchablePath = path,
            SearchableContent = null,
        };
    }

    private sealed class MemorySettingsService : ISettingsService
    {
        public MemorySettingsService(NexusSettings settings) => Current = settings;

        public NexusSettings Current { get; private set; }

        public IReadOnlyList<SettingsIssue> LoadIssues => [];

        public event EventHandler<SettingsChangedEventArgs>? Changed;

        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SaveAsync(NexusSettings settings, CancellationToken cancellationToken = default)
        {
            var previous = Current;
            Current = settings;
            Changed?.Invoke(this, new SettingsChangedEventArgs(previous, Current));
            return Task.CompletedTask;
        }

        public Task UpdateAsync(Action<NexusSettings> edit, CancellationToken cancellationToken = default)
        {
            var clone = Current.Clone();
            edit(clone);
            return SaveAsync(clone, cancellationToken);
        }

        public Task ResetAsync(bool keepOnboarding = true, CancellationToken cancellationToken = default)
        {
            Current = new NexusSettings();
            return Task.CompletedTask;
        }
    }
}
