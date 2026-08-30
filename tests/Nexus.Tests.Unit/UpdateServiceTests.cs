namespace Nexus.Tests.Unit;

using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Nexus.App.Services;
using Nexus.Core;
using Nexus.Core.Settings;
using Xunit;

[Collection(NexusPathsCollection.Name)]
public sealed class UpdateServiceTests
{
    [Fact]
    public async Task Check_finds_newer_https_manifest_and_stages_verified_download()
    {
        var root = Path.Combine(Path.GetTempPath(), "nexus-update-tests", Guid.NewGuid().ToString("N"));
        NexusPaths.OverrideRoot(root);
        try
        {
            var packageBytes = Encoding.UTF8.GetBytes("verified package");
            var sha = Convert.ToHexString(SHA256.HashData(packageBytes));
            var manifest = $$"""
                {
                  "version": "99.0.0",
                  "downloadUrl": "https://updates.example/nexus.zip",
                  "sha256": "{{sha}}",
                  "releaseNotesUrl": "https://updates.example/notes",
                  "channel": "Stable"
                }
                """;

            var service = new UpdateService(
                new FakeHttpFactory(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
                {
                    ["https://updates.example/manifest.json"] = Encoding.UTF8.GetBytes(manifest),
                    ["https://updates.example/nexus.zip"] = packageBytes,
                }),
                new FakeSettingsService("https://updates.example/manifest.json"));

            var check = await service.CheckAsync();
            Assert.True(check.IsConfigured);
            Assert.True(check.IsUpdateAvailable);
            Assert.NotNull(check.Manifest);

            var staged = await service.DownloadAndVerifyAsync(check.Manifest!);

            Assert.Equal("99.0.0", staged.Version);
            Assert.Equal(sha, staged.Sha256);
            Assert.True(File.Exists(staged.Path));
        }
        finally
        {
            NexusPaths.OverrideRoot(null);
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
        }
    }

    [Fact]
    public async Task Download_deletes_package_when_checksum_does_not_match()
    {
        var root = Path.Combine(Path.GetTempPath(), "nexus-update-tests", Guid.NewGuid().ToString("N"));
        NexusPaths.OverrideRoot(root);
        try
        {
            var service = new UpdateService(
                new FakeHttpFactory(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
                {
                    ["https://updates.example/nexus.zip"] = Encoding.UTF8.GetBytes("tampered"),
                }),
                new FakeSettingsService("https://updates.example/manifest.json"));

            var manifest = new UpdateManifest(
                "99.0.0",
                "https://updates.example/nexus.zip",
                new string('0', 64));

            await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadAndVerifyAsync(manifest));
            Assert.Empty(Directory.Exists(root) ? Directory.GetFiles(root, "*", SearchOption.AllDirectories) : []);
        }
        finally
        {
            NexusPaths.OverrideRoot(null);
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
        }
    }

    [Fact]
    public async Task Check_rejects_plain_http_manifest_without_network_access()
    {
        var service = new UpdateService(
            new FakeHttpFactory(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)),
            new FakeSettingsService("http://updates.example/manifest.json"));

        var result = await service.CheckAsync();

        Assert.False(result.IsConfigured);
        Assert.False(result.IsUpdateAvailable);
        Assert.Contains("HTTPS", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Check_rejects_invalid_json_manifest()
    {
        var service = new UpdateService(
            new FakeHttpFactory(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["https://updates.example/manifest.json"] = Encoding.UTF8.GetBytes("{ this is not json"),
            }),
            new FakeSettingsService("https://updates.example/manifest.json"));

        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => service.CheckAsync());
    }

    [Fact]
    public async Task Check_treats_older_release_as_up_to_date()
    {
        var manifest = """
            {
              "version": "0.1.0",
              "downloadUrl": "https://updates.example/nexus.zip",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000",
              "channel": "Stable"
            }
            """;

        var service = new UpdateService(
            new FakeHttpFactory(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["https://updates.example/manifest.json"] = Encoding.UTF8.GetBytes(manifest),
            }),
            new FakeSettingsService("https://updates.example/manifest.json"));

        var result = await service.CheckAsync();

        Assert.True(result.IsConfigured);
        Assert.False(result.IsUpdateAvailable);
        Assert.Equal("NEXUS is up to date.", result.Message);
    }

    [Fact]
    public async Task StageForInstall_writes_crash_recoverable_plan_and_safe_helper()
    {
        var root = Path.Combine(Path.GetTempPath(), "nexus-update-tests", Guid.NewGuid().ToString("N"));
        NexusPaths.OverrideRoot(root);
        try
        {
            Directory.CreateDirectory(root);
            var packagePath = Path.Combine(root, "NEXUS-99.0.0-win-x64.zip");
            using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("app/NEXUS.exe");
                await using var stream = entry.Open();
                await stream.WriteAsync(Encoding.UTF8.GetBytes("placeholder exe"));
            }

            var sha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(packagePath)));
            var service = new UpdateService(
                new FakeHttpFactory(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)),
                new FakeSettingsService("https://updates.example/manifest.json"));

            var staged = await service.StageForInstallAsync(
                new VerifiedUpdatePackage(packagePath, "99.0.0", sha, "win-x64"),
                Path.Combine(root, "install"));

            Assert.True(File.Exists(staged.PlanPath));
            Assert.True(File.Exists(staged.HelperScriptPath));
            Assert.Contains("Assert-SafeInstallDirectory", await File.ReadAllTextAsync(staged.HelperScriptPath));
            Assert.Contains("Get-FileHash", await File.ReadAllTextAsync(staged.HelperScriptPath));
            Assert.Contains("99.0.0", await File.ReadAllTextAsync(staged.PlanPath));
            Assert.Equal(Path.Combine(root, "install"), staged.InstallDirectory);
        }
        finally
        {
            NexusPaths.OverrideRoot(null);
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
        }
    }

    [Fact]
    public async Task StageForInstall_rejects_package_if_hash_changes_after_verification()
    {
        var root = Path.Combine(Path.GetTempPath(), "nexus-update-tests", Guid.NewGuid().ToString("N"));
        NexusPaths.OverrideRoot(root);
        try
        {
            Directory.CreateDirectory(root);
            var packagePath = Path.Combine(root, "NEXUS-99.0.0-win-x64.zip");
            using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("app/NEXUS.exe");
                await using var stream = entry.Open();
                await stream.WriteAsync(Encoding.UTF8.GetBytes("placeholder exe"));
            }

            var sha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(packagePath)));
            await File.AppendAllTextAsync(packagePath, "tampered");

            var service = new UpdateService(
                new FakeHttpFactory(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)),
                new FakeSettingsService("https://updates.example/manifest.json"));

            await Assert.ThrowsAsync<InvalidDataException>(() => service.StageForInstallAsync(
                new VerifiedUpdatePackage(packagePath, "99.0.0", sha, "win-x64"),
                Path.Combine(root, "install")));
        }
        finally
        {
            NexusPaths.OverrideRoot(null);
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
        }
    }

    [Fact]
    public async Task StageForInstall_rejects_zip_without_nexus_exe()
    {
        var root = Path.Combine(Path.GetTempPath(), "nexus-update-tests", Guid.NewGuid().ToString("N"));
        NexusPaths.OverrideRoot(root);
        try
        {
            Directory.CreateDirectory(root);
            var packagePath = Path.Combine(root, "NEXUS-99.0.0-win-x64.zip");
            using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("readme.txt");
                await using var stream = entry.Open();
                await stream.WriteAsync(Encoding.UTF8.GetBytes("no executable here"));
            }

            var sha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(packagePath)));
            var service = new UpdateService(
                new FakeHttpFactory(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)),
                new FakeSettingsService("https://updates.example/manifest.json"));

            var failure = await Assert.ThrowsAsync<InvalidDataException>(() => service.StageForInstallAsync(
                new VerifiedUpdatePackage(packagePath, "99.0.0", sha, "win-x64"),
                Path.Combine(root, "install")));

            Assert.Contains("NEXUS.exe", failure.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            NexusPaths.OverrideRoot(null);
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
        }
    }

    [Fact]
    public async Task StageForInstall_rejects_update_zip_path_traversal()
    {
        var root = Path.Combine(Path.GetTempPath(), "nexus-update-tests", Guid.NewGuid().ToString("N"));
        NexusPaths.OverrideRoot(root);
        try
        {
            Directory.CreateDirectory(root);
            var packagePath = Path.Combine(root, "NEXUS-99.0.0-win-x64.zip");
            using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
            {
                var bad = archive.CreateEntry("../outside.txt");
                await using (var stream = bad.Open())
                {
                    await stream.WriteAsync(Encoding.UTF8.GetBytes("escape"));
                }

                var exe = archive.CreateEntry("app/NEXUS.exe");
                await using (var stream = exe.Open())
                {
                    await stream.WriteAsync(Encoding.UTF8.GetBytes("placeholder exe"));
                }
            }

            var sha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(packagePath)));
            var service = new UpdateService(
                new FakeHttpFactory(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)),
                new FakeSettingsService("https://updates.example/manifest.json"));

            await Assert.ThrowsAsync<InvalidDataException>(() => service.StageForInstallAsync(
                new VerifiedUpdatePackage(packagePath, "99.0.0", sha, "win-x64"),
                Path.Combine(root, "install")));
        }
        finally
        {
            NexusPaths.OverrideRoot(null);
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
        }
    }

    [Fact]
    public async Task StageForInstall_rejects_architecture_mismatches()
    {
        var root = Path.Combine(Path.GetTempPath(), "nexus-update-tests", Guid.NewGuid().ToString("N"));
        NexusPaths.OverrideRoot(root);
        try
        {
            Directory.CreateDirectory(root);
            var packagePath = Path.Combine(root, "NEXUS-99.0.0-win-arm64.zip");
            await File.WriteAllTextAsync(packagePath, "not a real zip");
            var sha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(packagePath)));
            var service = new UpdateService(
                new FakeHttpFactory(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)),
                new FakeSettingsService("https://updates.example/manifest.json"));

            await Assert.ThrowsAsync<InvalidDataException>(() => service.StageForInstallAsync(
                new VerifiedUpdatePackage(packagePath, "99.0.0", sha, "win-arm64"),
                Path.Combine(root, "install")));
        }
        finally
        {
            NexusPaths.OverrideRoot(null);
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
        }
    }

    private sealed class FakeHttpFactory : IHttpClientFactory
    {
        private readonly IReadOnlyDictionary<string, byte[]> _responses;

        public FakeHttpFactory(IReadOnlyDictionary<string, byte[]> responses) => _responses = responses;

        public HttpClient CreateClient(string name) => new(new FakeHandler(_responses))
        {
            BaseAddress = new Uri("https://updates.example"),
        };
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly IReadOnlyDictionary<string, byte[]> _responses;

        public FakeHandler(IReadOnlyDictionary<string, byte[]> responses) => _responses = responses;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is not null
                && _responses.TryGetValue(request.RequestUri.ToString(), out var bytes))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        public FakeSettingsService(string manifestUrl)
        {
            Current = new NexusSettings
            {
                Updates = new UpdateSettings
                {
                    ManifestUrl = manifestUrl,
                    Channel = ReleaseChannel.Stable,
                },
            };
        }

        public NexusSettings Current { get; }

        public IReadOnlyList<SettingsIssue> LoadIssues => [];

        public event EventHandler<SettingsChangedEventArgs>? Changed;

        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SaveAsync(NexusSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpdateAsync(Action<NexusSettings> edit, CancellationToken cancellationToken = default)
        {
            edit(Current);
            Changed?.Invoke(this, new SettingsChangedEventArgs(Current, Current));
            return Task.CompletedTask;
        }

        public Task ResetAsync(bool keepOnboarding = true, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
