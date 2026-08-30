namespace Nexus.Tests.Unit;

using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Nexus.App.Services;
using Nexus.Core;
using Nexus.Core.Settings;
using Xunit;

[Collection(NexusPathsCollection.Name)]
public sealed class IntelligenceModelManagerTests
{
    [Fact]
    public async Task Install_verify_enable_and_uninstall_round_trips_local_file_model()
    {
        // Enabling an intelligence module is a NEXUS 2.0 action, and the settings
        // validator refuses it in earlier releases. Pin the tier so this test means the
        // same thing whichever release the run was built for.
        using var tier = new ReleaseTierScope(Nexus.Core.Release.ReleaseTier.V20);
        var root = NewRoot();
        NexusPaths.OverrideRoot(root);
        try
        {
            var bytes = Encoding.UTF8.GetBytes("demo model weights");
            var source = WriteSourceFile(root, "model.bin", bytes);
            var manifest = WriteCatalog(root, $$"""
                {
                  "schemaVersion": 1,
                  "models": [
                    {
                      "id": "demo-semantic",
                      "displayName": "Demo Semantic",
                      "module": "Semantic",
                      "purpose": "Test model",
                      "sourceUrl": "file://fixture",
                      "revision": "test",
                      "license": "MIT",
                      "approxDiskBytes": {{bytes.Length}},
                      "requiredRamBytes": 128,
                      "recommendedHardware": "CPU",
                      "runtime": "Test runtime",
                      "files": [
                        {
                          "relativePath": "weights/model.bin",
                          "url": "{{new Uri(source).AbsoluteUri}}",
                          "sizeBytes": {{bytes.Length}},
                          "sha256": "{{Sha256(bytes)}}"
                        }
                      ]
                    }
                  ]
                }
                """);

            var settings = new FakeSettingsService();
            var service = new IntelligenceModelManager(settings, new FakeHttpFactory(), manifest);

            await service.InstallAsync("demo-semantic");
            var installed = await service.GetModelAsync("demo-semantic");

            Assert.NotNull(installed);
            Assert.True(installed!.IsInstalled);
            Assert.Equal(ModelInstallStatus.Installed, installed.Status);
            Assert.True(File.Exists(Path.Combine(NexusPaths.ModelDirectory, "demo-semantic", "weights", "model.bin")));

            await service.SetEnabledAsync("demo-semantic", true);
            Assert.True(settings.Current.Intelligence.Enabled);
            Assert.True(settings.Current.Intelligence.SemanticSearch.Enabled);
            Assert.Equal("demo-semantic", settings.Current.Intelligence.SemanticSearch.ModelId);

            var enabled = await service.GetModelAsync("demo-semantic");
            Assert.Equal(ModelInstallStatus.Enabled, enabled!.Status);

            await service.VerifyAsync("demo-semantic");
            await service.UninstallAsync("demo-semantic");

            var removed = await service.GetModelAsync("demo-semantic");
            Assert.Equal(ModelInstallStatus.NotInstalled, removed!.Status);
            Assert.False(settings.Current.Intelligence.SemanticSearch.Enabled);
            Assert.False(Directory.Exists(Path.Combine(NexusPaths.ModelDirectory, "demo-semantic")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task Verify_marks_model_corrupted_when_checksum_changes()
    {
        var root = NewRoot();
        NexusPaths.OverrideRoot(root);
        try
        {
            var bytes = Encoding.UTF8.GetBytes("verified");
            var source = WriteSourceFile(root, "verified.bin", bytes);
            var manifest = WriteCatalog(root, CatalogJson("demo-corrupt", source, bytes, "weights/model.bin"));
            var service = new IntelligenceModelManager(new FakeSettingsService(), new FakeHttpFactory(), manifest);

            await service.InstallAsync("demo-corrupt");
            await File.WriteAllTextAsync(
                Path.Combine(NexusPaths.ModelDirectory, "demo-corrupt", "weights", "model.bin"),
                "tampered");

            await Assert.ThrowsAsync<InvalidDataException>(() => service.VerifyAsync("demo-corrupt"));
            var card = await service.GetModelAsync("demo-corrupt");
            Assert.Equal(ModelInstallStatus.Corrupted, card!.Status);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task Metadata_only_catalog_entries_are_not_installable()
    {
        var root = NewRoot();
        NexusPaths.OverrideRoot(root);
        try
        {
            var manifest = WriteCatalog(root, """
                {
                  "schemaVersion": 1,
                  "models": [
                    {
                      "id": "catalog-only",
                      "displayName": "Catalog Only",
                      "module": "Speech",
                      "purpose": "Metadata only",
                      "sourceUrl": "https://example.invalid/model",
                      "revision": "main",
                      "license": "MIT",
                      "approxDiskBytes": 1,
                      "requiredRamBytes": 1,
                      "recommendedHardware": "CPU",
                      "runtime": "No runtime",
                      "files": []
                    }
                  ]
                }
                """);
            var service = new IntelligenceModelManager(new FakeSettingsService(), new FakeHttpFactory(), manifest);

            var card = await service.GetModelAsync("catalog-only");

            Assert.False(card!.CanInstall);
            Assert.Equal(ModelInstallStatus.NotInstallable, card.Status);
            await Assert.ThrowsAsync<NotSupportedException>(() => service.InstallAsync("catalog-only"));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task Install_rejects_manifest_paths_that_escape_model_directory()
    {
        var root = NewRoot();
        NexusPaths.OverrideRoot(root);
        try
        {
            var bytes = Encoding.UTF8.GetBytes("demo");
            var source = WriteSourceFile(root, "escape.bin", bytes);
            var manifest = WriteCatalog(root, CatalogJson("demo-escape", source, bytes, "../escape.bin"));
            var service = new IntelligenceModelManager(new FakeSettingsService(), new FakeHttpFactory(), manifest);

            await Assert.ThrowsAsync<InvalidDataException>(() => service.InstallAsync("demo-escape"));
            Assert.False(File.Exists(Path.Combine(NexusPaths.ModelDirectory, "escape.bin")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task Install_rejects_plain_http_model_files_from_public_hosts()
    {
        var root = NewRoot();
        NexusPaths.OverrideRoot(root);
        try
        {
            var bytes = Encoding.UTF8.GetBytes("demo");
            var manifest = WriteCatalog(root, $$"""
                {
                  "schemaVersion": 1,
                  "models": [
                    {
                      "id": "demo-http",
                      "displayName": "Demo",
                      "module": "Semantic",
                      "purpose": "Test model",
                      "sourceUrl": "https://example.com/model",
                      "revision": "test",
                      "license": "MIT",
                      "approxDiskBytes": {{bytes.Length}},
                      "requiredRamBytes": 128,
                      "recommendedHardware": "CPU",
                      "runtime": "Test runtime",
                      "files": [
                        {
                          "relativePath": "weights/model.bin",
                          "url": "http://example.com/model.bin",
                          "sizeBytes": {{bytes.Length}},
                          "sha256": "{{Sha256(bytes)}}"
                        }
                      ]
                    }
                  ]
                }
                """);
            var service = new IntelligenceModelManager(new FakeSettingsService(), new FakeHttpFactory(), manifest);

            var failure = await Assert.ThrowsAsync<InvalidDataException>(() => service.InstallAsync("demo-http"));

            Assert.Contains("HTTPS", failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(Path.Combine(NexusPaths.ModelDirectory, "demo-http")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static string CatalogJson(string id, string source, byte[] bytes, string relativePath) =>
        $$"""
        {
          "schemaVersion": 1,
          "models": [
            {
              "id": "{{id}}",
              "displayName": "Demo",
              "module": "Semantic",
              "purpose": "Test model",
              "sourceUrl": "file://fixture",
              "revision": "test",
              "license": "MIT",
              "approxDiskBytes": {{bytes.Length}},
              "requiredRamBytes": 128,
              "recommendedHardware": "CPU",
              "runtime": "Test runtime",
              "files": [
                {
                  "relativePath": "{{relativePath}}",
                  "url": "{{new Uri(source).AbsoluteUri}}",
                  "sizeBytes": {{bytes.Length}},
                  "sha256": "{{Sha256(bytes)}}"
                }
              ]
            }
          ]
        }
        """;

    private static string NewRoot() =>
        Path.Combine(Path.GetTempPath(), "nexus-intelligence-tests", Guid.NewGuid().ToString("N"));

    private static string WriteSourceFile(string root, string name, byte[] bytes)
    {
        var directory = Path.Combine(root, "fixtures");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string WriteCatalog(string root, string json)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "models.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static void Cleanup(string root)
    {
        NexusPaths.OverrideRoot(null);
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        public NexusSettings Current { get; private set; } = new();

        public IReadOnlyList<SettingsIssue> LoadIssues => [];

        public event EventHandler<SettingsChangedEventArgs>? Changed;

        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SaveAsync(NexusSettings settings, CancellationToken cancellationToken = default)
        {
            SettingsValidator.Validate(settings);
            var previous = Current;
            Current = settings;
            Changed?.Invoke(this, new SettingsChangedEventArgs(previous, Current));
            return Task.CompletedTask;
        }

        public Task UpdateAsync(Action<NexusSettings> edit, CancellationToken cancellationToken = default)
        {
            var previous = Current.Clone();
            edit(Current);
            SettingsValidator.Validate(Current);
            Changed?.Invoke(this, new SettingsChangedEventArgs(previous, Current));
            return Task.CompletedTask;
        }

        public Task ResetAsync(bool keepOnboarding = true, CancellationToken cancellationToken = default)
        {
            Current = new NexusSettings { OnboardingCompleted = keepOnboarding && Current.OnboardingCompleted };
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
