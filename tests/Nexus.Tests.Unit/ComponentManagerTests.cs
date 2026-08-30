namespace Nexus.Tests.Unit;

using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.App.Services;
using Nexus.Core;
using Nexus.Core.Media;
using Xunit;

/// <summary>
/// FFmpeg is downloaded, not bundled. That makes the download itself a security boundary,
/// so these tests drive the paths that matter: a verified install, a tampered archive, an
/// archive missing what it promised, and a manifest trying to write outside the component
/// folder.
/// </summary>
[Collection(NexusPathsCollection.Name)]
public sealed class ComponentManagerTests
{
    [Fact]
    public async Task A_verified_archive_installs_and_the_toolchain_finds_it()
    {
        var root = NewRoot();
        NexusPaths.OverrideRoot(root);

        try
        {
            var archive = BuildArchive(root, ("faketool.exe", "tool payload"), ("readme.txt", "ignored"));
            var catalog = WriteCatalog(root, BuildCatalogJson(archive, ["faketool.exe"]));
            var manager = NewManager(catalog);

            var messages = new List<string>();
            await manager.InstallAsync(
                "testtool",
                new Progress<ComponentInstallProgress>(p => messages.Add(p.Message)),
                CancellationToken.None);

            var installed = Path.Combine(NexusPaths.ComponentDirectory, "testtool", "faketool.exe");
            Assert.True(File.Exists(installed), "The executable named by the manifest was not installed.");
            Assert.Equal("tool payload", await File.ReadAllTextAsync(installed));

            // Only what the manifest asked for is unpacked.
            Assert.False(File.Exists(Path.Combine(NexusPaths.ComponentDirectory, "testtool", "readme.txt")));
            Assert.Contains(messages, m => m.Contains("Verifying", StringComparison.OrdinalIgnoreCase));

            await manager.UninstallAsync("testtool", CancellationToken.None);
            Assert.False(Directory.Exists(Path.Combine(NexusPaths.ComponentDirectory, "testtool")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task A_tampered_archive_is_rejected_and_nothing_is_installed()
    {
        var root = NewRoot();
        NexusPaths.OverrideRoot(root);

        try
        {
            var archive = BuildArchive(root, ("faketool.exe", "tool payload"));
            var catalogJson = BuildCatalogJson(archive, ["faketool.exe"])
                .Replace(Sha256OfFile(archive), new string('a', 64), StringComparison.Ordinal);
            var manager = NewManager(WriteCatalog(root, catalogJson));

            var failure = await Assert.ThrowsAsync<InvalidDataException>(
                () => manager.InstallAsync("testtool", null, CancellationToken.None));

            Assert.Contains("SHA-256", failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(Path.Combine(NexusPaths.ComponentDirectory, "testtool")));
            Assert.Empty(Directory.GetFiles(NexusPaths.ComponentDirectory, "*.download", SearchOption.AllDirectories));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task An_archive_missing_the_promised_executable_is_rejected()
    {
        var root = NewRoot();
        NexusPaths.OverrideRoot(root);

        try
        {
            var archive = BuildArchive(root, ("something-else.exe", "wrong tool"));
            var manager = NewManager(WriteCatalog(root, BuildCatalogJson(archive, ["faketool.exe"])));

            var failure = await Assert.ThrowsAsync<InvalidDataException>(
                () => manager.InstallAsync("testtool", null, CancellationToken.None));

            Assert.Contains("faketool.exe", failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(Path.Combine(NexusPaths.ComponentDirectory, "testtool")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task An_archive_entry_with_a_traversal_path_is_written_inside_the_component_folder()
    {
        var root = NewRoot();
        NexusPaths.OverrideRoot(root);

        try
        {
            // The classic zip-slip entry name. NEXUS matches and writes entries by file
            // name alone, so the traversal segments are discarded rather than obeyed and
            // the payload can only ever land in the install directory.
            var archive = BuildArchive(root, (@"..\..\..\evil.exe", "payload"));
            var manager = NewManager(WriteCatalog(root, BuildCatalogJson(archive, ["evil.exe"])));

            await manager.InstallAsync("testtool", null, CancellationToken.None);

            var installed = Path.Combine(NexusPaths.ComponentDirectory, "testtool", "evil.exe");
            Assert.True(File.Exists(installed), "The entry should have been written inside the install directory.");

            foreach (var escapeCandidate in new[]
            {
                Path.Combine(Path.GetDirectoryName(root)!, "evil.exe"),
                Path.Combine(root, "evil.exe"),
                Path.Combine(NexusPaths.ComponentDirectory, "evil.exe"),
            })
            {
                Assert.False(File.Exists(escapeCandidate), $"An archive entry escaped to {escapeCandidate}.");
            }
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task A_manifest_install_directory_outside_the_component_folder_is_refused()
    {
        var root = NewRoot();
        NexusPaths.OverrideRoot(root);

        try
        {
            var archive = BuildArchive(root, ("faketool.exe", "tool payload"));
            var catalogJson = BuildCatalogJson(archive, ["faketool.exe"])
                .Replace("\"installDirectory\": \"testtool\"", "\"installDirectory\": \"..\\\\..\\\\escaped\"", StringComparison.Ordinal);
            var manager = NewManager(WriteCatalog(root, catalogJson));

            await Assert.ThrowsAsync<InvalidDataException>(
                () => manager.InstallAsync("testtool", null, CancellationToken.None));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task A_component_that_is_not_installed_is_reported_as_missing_not_as_an_error()
    {
        var root = NewRoot();
        NexusPaths.OverrideRoot(root);

        try
        {
            var archive = BuildArchive(root, ("faketool.exe", "tool payload"));
            var manager = NewManager(WriteCatalog(root, BuildCatalogJson(archive, ["faketool.exe"])));

            var card = await manager.GetComponentAsync("testtool", CancellationToken.None);

            Assert.NotNull(card);
            Assert.Equal(ComponentState.NotInstalled, card!.State);
            Assert.False(card.IsUsable);
            Assert.DoesNotContain("Exception", card.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void The_shipped_catalog_describes_ffmpeg_with_a_real_checksum()
    {
        // The catalog that actually ships must be installable, not a placeholder.
        var shipped = Path.Combine(AppContext.BaseDirectory, "Assets", "components.json");
        Assert.True(File.Exists(shipped), "components.json is not being copied to the output.");

        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(shipped));
        var components = document.RootElement.GetProperty("components");
        Assert.NotEqual(0, components.GetArrayLength());

        var ffmpeg = components.EnumerateArray().Single(c => c.GetProperty("id").GetString() == "ffmpeg");
        Assert.StartsWith("https://", ffmpeg.GetProperty("archiveUrl").GetString(), StringComparison.Ordinal);
        Assert.Equal(64, ffmpeg.GetProperty("archiveSha256").GetString()!.Length);
        Assert.True(ffmpeg.GetProperty("archiveSizeBytes").GetInt64() > 0);
        Assert.Contains(
            ffmpeg.GetProperty("executables").EnumerateArray().Select(e => e.GetString()),
            name => name == "ffprobe.exe");
    }

    [Fact]
    public void The_media_toolchain_prefers_a_nexus_managed_build_over_the_system_path()
    {
        var root = NewRoot();
        NexusPaths.OverrideRoot(root);
        MediaToolchain.Invalidate();

        try
        {
            var managed = MediaToolchain.ManagedDirectory;
            Directory.CreateDirectory(managed);
            File.WriteAllText(Path.Combine(managed, "ffprobe.exe"), "not a real executable");

            var tool = MediaToolchain.Resolve("ffprobe");

            Assert.True(tool.IsAvailable);
            Assert.Equal(MediaToolSource.Managed, tool.Source);
            Assert.Equal(Path.Combine(managed, "ffprobe.exe"), tool.Path);
        }
        finally
        {
            MediaToolchain.Invalidate();
            Cleanup(root);
        }
    }

    private static NexusComponentManager NewManager(string catalogPath) =>
        new(new StubHttpClientFactory(new ScriptedHttpHandler()),
            NullLogger<NexusComponentManager>.Instance,
            catalogPath);

    private static string BuildArchive(string root, params (string Name, string Content)[] entries)
    {
        var path = Path.Combine(root, "source", "component.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write(content);
            }
        }

        return path;
    }

    private static string BuildCatalogJson(string archivePath, string[] executables)
    {
        var url = new Uri(archivePath).AbsoluteUri;
        var size = new FileInfo(archivePath).Length;
        var hash = Sha256OfFile(archivePath);
        var executableList = string.Join(", ", executables.Select(e => "\"" + e + "\""));

        return $$"""
            {
              "schemaVersion": 1,
              "components": [
                {
                  "id": "testtool",
                  "displayName": "Test Tool",
                  "purpose": "Used by the component manager tests.",
                  "sourceUrl": "https://example.com",
                  "license": "MIT",
                  "licenseUrl": "https://example.com/license",
                  "version": "1.0.0",
                  "installDirectory": "testtool",
                  "archiveUrl": "{{url}}",
                  "archiveSizeBytes": {{size}},
                  "archiveSha256": "{{hash}}",
                  "approxInstalledBytes": {{size}},
                  "executables": [ {{executableList}} ]
                }
              ]
            }
            """;
    }

    private static string Sha256OfFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string WriteCatalog(string root, string json)
    {
        var path = Path.Combine(root, "components.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "nexus-component-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Cleanup(string root)
    {
        NexusPaths.OverrideRoot(null);
        MediaToolchain.Invalidate();

        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
