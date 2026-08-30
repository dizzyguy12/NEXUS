namespace Nexus.Tests.Integration;

using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Core.Model;
using Nexus.Core.Projects;
using Nexus.Core.Release;
using Nexus.Core.Settings;
using Nexus.Indexing;
using Nexus.Storage;
using Xunit;

/// <summary>
/// End-to-end tests over real files: crawl a temporary tree, then search it through the
/// same orchestrator, provider and ranker the application uses.
/// </summary>
[Collection(ReleaseTierCollection.Name)]
public sealed class IndexingTests
{
    [Fact]
    public async Task Indexes_real_files_and_finds_them_by_name()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        workspace.WriteFile(@"animation\WebSwing_03.fbx", "binary-ish asset bytes");
        workspace.WriteFile(@"animation\HeroTraversal.blend", "blend asset bytes");
        workspace.WriteFile(@"docs\unrelated.txt", "nothing to see");

        var summary = await workspace.IndexAsync();
        Assert.True(summary.Written >= 3, $"Expected at least 3 written entries, got {summary.Written}.");

        var results = await workspace.SearchAsync("swing");

        Assert.Contains(results, r => r.Title == "WebSwing_03.fbx");
        Assert.DoesNotContain(results, r => r.Title == "unrelated.txt");
    }

    [Fact]
    public async Task Startup_scans_configured_locations_that_have_never_completed_a_full_crawl()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        workspace.WriteFile("startup-probe.txt", "startup scan probe");

        await workspace.Indexing.StartAsync();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while ((await workspace.Store.GetStatisticsAsync()).TotalItems == 0
               && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100);
        }

        var results = await workspace.SearchAsync("startup probe");

        Assert.Contains(results, result => result.Title == "startup-probe.txt");
        var location = Assert.Single(await workspace.Store.GetLocationsAsync());
        Assert.NotNull(location.LastScanUtc);
    }

    [Fact]
    public async Task Plain_language_query_matches_compound_file_names()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        workspace.WriteFile(@"refs\spider_man_animations.mp4", "x");
        workspace.WriteFile(@"refs\SpiderManSwingReference.mp4", "x");
        workspace.WriteFile(@"refs\cooking_show.mp4", "x");

        await workspace.IndexAsync();

        // The exact query from the product brief must work against both snake_case and
        // PascalCase names without the user knowing how the files were named.
        var results = await workspace.SearchAsync("spider man animations");

        Assert.Contains(results, r => r.Title == "spider_man_animations.mp4");
        Assert.DoesNotContain(results, r => r.Title == "cooking_show.mp4");
    }

    [Fact]
    public async Task Finds_files_by_their_text_contents()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        workspace.WriteFile(@"src\WebTraversalSystem.cs", """
            public sealed class WebTraversalSystem
            {
                public float ComputeSwingVelocity(Vector3 anchor) => anchor.magnitude * 2f;
            }
            """);
        workspace.WriteFile(@"src\Unrelated.cs", "public class Unrelated { }");

        await workspace.IndexAsync();

        var results = await workspace.SearchAsync("ComputeSwingVelocity");

        var hit = Assert.Single(results, r => r.Title == "WebTraversalSystem.cs");
        Assert.Equal(ResultKind.Code, hit.Kind);
    }

    [Fact]
    public async Task Ocr_is_disabled_by_default_for_images()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        SaveTextImage(Path.Combine(workspace.ContentRoot, "scan.png"), "NEXUS OCR TEST 4821");

        await workspace.IndexAsync();
        var results = await workspace.SearchAsync("NEXUS OCR TEST");

        Assert.DoesNotContain(results, r =>
            r.Title == "scan.png" && r.Metadata.ContainsKey(ResultMetadataKeys.OcrMatch));
        Assert.Equal(new OcrIndexSummary(0, 0, 0, 0, null), await workspace.Store.GetOcrSummaryAsync());
    }

    [Fact]
    public async Task Ocr_indexes_text_from_images_when_enabled()
    {
        // Local OCR is a NEXUS 1.5 module, so the tier is pinned rather than inherited
        // from whichever release this test run was built for.
        using var tier = new ReleaseTierScope(ReleaseTier.V15);
        await using var workspace = await TempWorkspace.CreateAsync();
        await workspace.SettingsService.UpdateAsync(s =>
        {
            s.Index.Ocr.Policy = OcrProcessingPolicy.SelectedFolders;
            s.Index.Ocr.SelectedFolders.Add(workspace.ContentRoot);
            s.Index.Ocr.MaxImageFileSizeMb = 16;
        });
        SaveTextImage(Path.Combine(workspace.ContentRoot, "scan.png"), "NEXUS OCR TEST 4821");

        await workspace.IndexAsync();

        var summary = await workspace.Store.GetOcrSummaryAsync();
        var results = await workspace.SearchAsync("NEXUS OCR TEST");

        Assert.Equal(1, summary.Indexed);
        var hit = Assert.Single(results, r => r.Title == "scan.png");
        Assert.Equal(ResultKind.Image, hit.Kind);
        Assert.Equal("OCR MATCH", hit.Metadata[ResultMetadataKeys.OcrMatch]);
        Assert.Contains("OCR MATCH", hit.Snippet, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Corrupt_ocr_image_is_recorded_without_stopping_the_scan()
    {
        // Local OCR is a NEXUS 1.5 module, so the tier is pinned rather than inherited
        // from whichever release this test run was built for.
        using var tier = new ReleaseTierScope(ReleaseTier.V15);
        await using var workspace = await TempWorkspace.CreateAsync();
        await workspace.SettingsService.UpdateAsync(s =>
        {
            s.Index.Ocr.Policy = OcrProcessingPolicy.SelectedFolders;
            s.Index.Ocr.SelectedFolders.Add(workspace.ContentRoot);
        });
        await File.WriteAllTextAsync(Path.Combine(workspace.ContentRoot, "broken.png"), "this is not an image");
        workspace.WriteFile("after.txt", "the scan kept going");

        var crawl = await workspace.IndexAsync();
        var summary = await workspace.Store.GetOcrSummaryAsync();

        Assert.True(crawl.Written >= 2);
        Assert.Equal(1, summary.Failed);
        Assert.Contains(await workspace.SearchAsync("kept going"), r => r.Title == "after.txt");
    }

    [Fact]
    public async Task Unsupported_image_formats_are_not_sent_to_ocr()
    {
        // Local OCR is a NEXUS 1.5 module, so the tier is pinned rather than inherited
        // from whichever release this test run was built for.
        using var tier = new ReleaseTierScope(ReleaseTier.V15);
        await using var workspace = await TempWorkspace.CreateAsync();
        await workspace.SettingsService.UpdateAsync(s =>
        {
            s.Index.Ocr.Policy = OcrProcessingPolicy.SelectedFolders;
            s.Index.Ocr.SelectedFolders.Add(workspace.ContentRoot);
        });
        workspace.WriteFile("animated.gif", "GIF89a");

        await workspace.IndexAsync();

        Assert.Equal(new OcrIndexSummary(0, 0, 0, 0, null), await workspace.Store.GetOcrSummaryAsync());
    }

    [Fact]
    public async Task Normal_text_pdf_uses_text_extraction_without_scanned_page_ocr()
    {
        // Local OCR is a NEXUS 1.5 module, so the tier is pinned rather than inherited
        // from whichever release this test run was built for.
        using var tier = new ReleaseTierScope(ReleaseTier.V15);
        await using var workspace = await TempWorkspace.CreateAsync();
        await workspace.SettingsService.UpdateAsync(s =>
        {
            s.Index.Ocr.Policy = OcrProcessingPolicy.SelectedFolders;
            s.Index.Ocr.SelectedFolders.Add(workspace.ContentRoot);
            s.Index.Ocr.IncludeScannedPdfPages = true;
        });
        SaveTextPdf(Path.Combine(workspace.ContentRoot, "normal.pdf"), "NEXUS NORMAL PDF 5319");

        await workspace.IndexAsync();

        var results = await workspace.SearchAsync("NORMAL PDF 5319");
        var hit = Assert.Single(results, r => r.Title == "normal.pdf");
        Assert.False(hit.Metadata.ContainsKey(ResultMetadataKeys.OcrMatch));
        Assert.Equal(1, (await workspace.Store.GetOcrSummaryAsync()).Skipped);
    }

    [Fact]
    public async Task Scanned_pdf_pages_are_ocr_indexed_when_enabled()
    {
        // Local OCR is a NEXUS 1.5 module, so the tier is pinned rather than inherited
        // from whichever release this test run was built for.
        using var tier = new ReleaseTierScope(ReleaseTier.V15);
        await using var workspace = await TempWorkspace.CreateAsync();
        await workspace.SettingsService.UpdateAsync(s =>
        {
            s.Index.Ocr.Policy = OcrProcessingPolicy.SelectedFolders;
            s.Index.Ocr.SelectedFolders.Add(workspace.ContentRoot);
            s.Index.Ocr.IncludeScannedPdfPages = true;
        });
        SaveScannedPdf(Path.Combine(workspace.ContentRoot, "scanned.pdf"), "NEXUS SEARCH TEST 4821");

        await workspace.IndexAsync();

        var summary = await workspace.Store.GetOcrSummaryAsync();
        var indexed = await workspace.Store.GetByPathAsync(Path.Combine(workspace.ContentRoot, "scanned.pdf"));
        var content = indexed is null ? null : await workspace.Store.GetContentAsync(indexed.Id);
        var results = await workspace.SearchAsync("NEXUS SEARCH TEST 4821");

        Assert.Equal(1, summary.Indexed);
        Assert.Contains("4821", content);
        var hit = Assert.Single(results, r => r.Title == "scanned.pdf");
        Assert.Equal("OCR MATCH", hit.Metadata[ResultMetadataKeys.OcrMatch]);
    }

    [Fact]
    public async Task Usn_change_journal_replays_root_file_changes_when_available()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await using var workspace = await TempWorkspace.CreateAsync();
        var deleted = workspace.WriteFile("seed.txt", "seed");
        await workspace.IndexAsync();

        var location = Assert.Single(await workspace.Store.GetLocationsAsync());
        var journal = new UsnChangeJournal(workspace.Store, new UsnVolumeEnumerator(NullLogger<UsnVolumeEnumerator>.Instance), NullLogger<UsnChangeJournal>.Instance);
        await journal.MarkCleanAsync(workspace.ContentRoot, "Test clean state.");

        var created = workspace.WriteFile("usn_created.txt", "created through USN");
        File.Delete(deleted);
        await Task.Delay(250);

        var result = await journal.CatchUpAsync(location);
        if (!result.UsedJournal)
        {
            return;
        }

        Assert.False(result.NeedsReconciliation);
        Assert.NotNull(result.NextState);
        Assert.Contains(result.Changes, c =>
            c.Kind == FileChangeKind.Upsert && c.Path.Equals(created, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Changes, c =>
            c.Kind == FileChangeKind.Delete && c.Path.Equals(deleted, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Honours_exclusion_patterns()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        workspace.WriteFile(@"app\node_modules\left-pad\index.js", "module.exports = 1;");
        workspace.WriteFile(@"app\src\index.js", "console.log('real');");
        workspace.WriteFile(@"app\bin\Debug\generated.js", "generated");

        await workspace.IndexAsync();

        var results = await workspace.SearchAsync("index.js");

        Assert.Contains(results, r => r.Location!.Contains(@"app\src", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(results, r => r.Location!.Contains("node_modules", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(results, r => r.Location!.Contains(@"bin\Debug", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Deleting_a_file_removes_it_on_the_next_pass()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        var doomed = workspace.WriteFile(@"tmp\doomed_asset.fbx", "x");
        workspace.WriteFile(@"tmp\kept_asset.fbx", "x");

        await workspace.IndexAsync();
        Assert.Contains(await workspace.SearchAsync("doomed"), r => r.Title == "doomed_asset.fbx");

        File.Delete(doomed);
        await workspace.IndexAsync();

        Assert.Empty(await workspace.SearchAsync("doomed"));
        Assert.Contains(await workspace.SearchAsync("kept"), r => r.Title == "kept_asset.fbx");
    }

    [Fact]
    public async Task Renaming_a_file_updates_the_index()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        var original = workspace.WriteFile(@"assets\old_name.blend", "x");

        await workspace.IndexAsync();
        Assert.NotEmpty(await workspace.SearchAsync("old_name"));

        var renamed = Path.Combine(Path.GetDirectoryName(original)!, "new_name.blend");
        File.Move(original, renamed);
        await workspace.IndexAsync();

        Assert.Empty(await workspace.SearchAsync("old_name"));
        Assert.Contains(await workspace.SearchAsync("new_name"), r => r.Title == "new_name.blend");
    }

    [Fact]
    public async Task Modifying_a_file_reindexes_its_contents()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        var path = workspace.WriteFile(@"notes\log.md", "initial marker alpha");

        await workspace.IndexAsync();
        Assert.NotEmpty(await workspace.SearchAsync("alpha"));

        // Move the timestamp forward so the change is unambiguous on filesystems with
        // coarse write-time resolution.
        await File.WriteAllTextAsync(path, "replaced marker bravo");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));

        await workspace.IndexAsync();

        Assert.Empty(await workspace.SearchAsync("alpha"));
        Assert.NotEmpty(await workspace.SearchAsync("bravo"));
    }

    [Fact]
    public async Task Unchanged_files_are_not_rewritten_on_a_second_pass()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        for (var i = 0; i < 20; i++)
        {
            workspace.WriteFile($@"bulk\file_{i}.txt", $"content {i}");
        }

        var first = await workspace.IndexAsync();
        var second = await workspace.IndexAsync();

        Assert.True(first.Written >= 20, $"First pass should write everything, wrote {first.Written}.");
        Assert.Equal(0, second.Written);
        Assert.True(second.Touched >= 20, $"Second pass should touch unchanged files, touched {second.Touched}.");
    }

    [Fact]
    public async Task Detects_project_roots_and_returns_them_as_projects()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        workspace.WriteFile(@"Games\WebSlinger\WebSlinger.uproject", "{ }");
        workspace.WriteFile(@"Games\WebSlinger\Source\Main.cpp", "int main() { return 0; }");
        workspace.WriteFile(@"Tools\scraper\package.json", """{ "name": "scraper" }""");
        workspace.CreateDirectory(@"Games\UnityThing\Assets");
        workspace.CreateDirectory(@"Games\UnityThing\ProjectSettings");

        await workspace.IndexAsync();

        var projects = await workspace.Store.GetProjectsAsync();

        Assert.Contains(projects, p => p.Kind == ProjectKind.Unreal && p.Name == "WebSlinger");
        Assert.Contains(projects, p => p.Kind == ProjectKind.Node && p.Name == "scraper");
        Assert.Contains(projects, p => p.Kind == ProjectKind.Unity && p.Name == "UnityThing");

        var results = await workspace.SearchAsync("webslinger", SearchMode.Projects);
        Assert.Contains(results, r => r.Kind == ResultKind.Project && r.Title == "WebSlinger");
    }

    [Fact]
    public async Task Files_inside_a_project_are_associated_with_it()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        workspace.WriteFile(@"Games\Traversal\Traversal.uproject", "{ }");
        workspace.WriteFile(@"Games\Traversal\Source\SwingComponent.cpp", "// swing");

        await workspace.IndexAsync();

        var file = await workspace.Store.GetByPathAsync(
            Path.Combine(workspace.ContentRoot, "Games", "Traversal", "Source", "SwingComponent.cpp"));

        Assert.NotNull(file);
        Assert.NotNull(file!.ProjectId);

        var results = await workspace.SearchAsync("project:unreal SwingComponent");
        Assert.Contains(results, r => r.Title == "SwingComponent.cpp");
    }

    [Fact]
    public async Task Archive_contents_are_discoverable()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        var archivePath = Path.Combine(workspace.ContentRoot, "ExpressiveAnimations.zip");
        Directory.CreateDirectory(workspace.ContentRoot);

        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            archive.CreateEntry("anims/wall_running_loop.fbx");
            archive.CreateEntry("anims/web_swing_intro.fbx");
            archive.CreateEntry("readme.txt");
        }

        await workspace.IndexAsync();

        var results = await workspace.SearchAsync("wall running");

        var hit = Assert.Single(results, r => r.Title == "ExpressiveAnimations.zip");
        Assert.Contains("wall_running_loop.fbx", hit.Snippet, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Tar_archive_contents_are_discoverable_and_unsafe_entries_are_ignored()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        var archivePath = Path.Combine(workspace.ContentRoot, "TraversalPack.tar");
        Directory.CreateDirectory(workspace.ContentRoot);

        await using (var stream = File.Create(archivePath))
        await using (var writer = new TarWriter(stream, leaveOpen: false))
        {
            await writer.WriteEntryAsync(CreateTarEntry("clips/wall_running_loop.fbx", "clip"));
            await writer.WriteEntryAsync(CreateTarEntry("../evil_marker.txt", "nope"));
        }

        await workspace.IndexAsync();

        var results = await workspace.SearchAsync("wall running");
        var hit = Assert.Single(results, r => r.Title == "TraversalPack.tar");
        Assert.Contains("clips/wall_running_loop.fbx", hit.Snippet, StringComparison.OrdinalIgnoreCase);

        Assert.Empty(await workspace.SearchAsync("evil_marker"));
    }

    [Fact]
    public async Task Advanced_operators_filter_results()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        workspace.WriteFile(@"media\swing_reference.mp4", "x");
        workspace.WriteFile(@"media\swing_notes.txt", "x");
        workspace.WriteFile(@"code\SwingVelocity.cpp", "float SwingVelocity;");
        workspace.WriteFile(@"tutorials\swing_tutorial.mp4", "x");

        await workspace.IndexAsync();

        var videos = await workspace.SearchAsync("type:video swing");
        Assert.All(videos, r => Assert.Equal(ResultKind.Video, r.Kind));
        Assert.Contains(videos, r => r.Title == "swing_reference.mp4");

        var cpp = await workspace.SearchAsync("ext:cpp SwingVelocity");
        Assert.Contains(cpp, r => r.Title == "SwingVelocity.cpp");
        Assert.All(cpp, r => Assert.Equal("cpp", r.Extension));

        var excluded = await workspace.SearchAsync("swing -tutorial");
        Assert.DoesNotContain(excluded, r => r.Title.Contains("tutorial", StringComparison.OrdinalIgnoreCase));

        var byPath = await workspace.SearchAsync("path:media swing");
        Assert.All(byPath, r => Assert.Contains(@"\media", r.Location!, StringComparison.OrdinalIgnoreCase));

        var wildcard = await workspace.SearchAsync("*.mp4");
        Assert.All(wildcard, r => Assert.Equal("mp4", r.Extension));
        Assert.Equal(2, wildcard.Count);
    }

    [Fact]
    public async Task Language_filter_uses_structured_file_metadata()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        workspace.WriteFile(@"code\SwingVelocity.cs", "public sealed class SwingVelocity { }");
        workspace.WriteFile(@"code\SwingVelocity.js", "export const SwingVelocity = 1;");

        await workspace.IndexAsync();

        var csharp = await workspace.SearchAsync("lang:csharp SwingVelocity");

        var hit = Assert.Single(csharp);
        Assert.Equal("SwingVelocity.cs", hit.Title);
        Assert.Equal("csharp", hit.Metadata[ResultMetadataKeys.Language]);
    }

    [Fact]
    public async Task Date_and_size_filters_work_against_real_files()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        var big = workspace.WriteFile(@"big\large_capture.bin", new string('x', 400_000));
        workspace.WriteFile(@"small\tiny_note.txt", "hi");

        var old = workspace.WriteFile(@"old\ancient_asset.fbx", "x");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddYears(-3));

        await workspace.IndexAsync();

        var large = await workspace.SearchAsync("size:>100kb");
        Assert.Contains(large, r => r.Location == big);
        Assert.DoesNotContain(large, r => r.Title == "tiny_note.txt");

        var recent = await workspace.SearchAsync("modified:today");
        Assert.DoesNotContain(recent, r => r.Title == "ancient_asset.fbx");
        Assert.Contains(recent, r => r.Title == "tiny_note.txt");
    }

    [Fact]
    public async Task Handles_unicode_emoji_and_zero_byte_files()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        workspace.WriteFile("café_animación.blend", "x");
        workspace.WriteFile("🕷️_spider_rig.fbx", "x");
        workspace.WriteFile("empty.txt", string.Empty);
        workspace.WriteFile("日本語のノート.md", "内容");

        var summary = await workspace.IndexAsync();
        Assert.Equal(0, summary.Failures);

        // Diacritics are folded, so the un-accented spelling finds the accented file.
        Assert.Contains(await workspace.SearchAsync("animacion"), r => r.Title == "café_animación.blend");
        Assert.Contains(await workspace.SearchAsync("spider rig"), r => r.Title == "🕷️_spider_rig.fbx");
        Assert.Contains(await workspace.SearchAsync("empty"), r => r.Title == "empty.txt");
        Assert.Contains(await workspace.SearchAsync("日本語"), r => r.Title == "日本語のノート.md");
    }

    [Fact]
    public async Task A_single_unreadable_file_does_not_stop_the_scan()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        workspace.WriteFile(@"ok\before.txt", "fine");
        var locked = workspace.WriteFile(@"ok\locked.txt", "locked content");
        workspace.WriteFile(@"ok\after.txt", "also fine");

        // Hold the file open with no sharing so extraction is guaranteed to fail.
        using (var handle = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var summary = await workspace.IndexAsync();
            Assert.True(summary.Written >= 3, "Every entry should still be indexed by metadata.");
        }

        Assert.Contains(await workspace.SearchAsync("before"), r => r.Title == "before.txt");
        Assert.Contains(await workspace.SearchAsync("after"), r => r.Title == "after.txt");

        // The locked file is still searchable by name even though its content was not read.
        Assert.Contains(await workspace.SearchAsync("locked"), r => r.Title == "locked.txt");
    }

    [Fact]
    public async Task An_empty_query_returns_nothing_rather_than_everything()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        workspace.WriteFile("something.txt", "x");
        await workspace.IndexAsync();

        Assert.Empty(await workspace.SearchAsync(string.Empty));
        Assert.Empty(await workspace.SearchAsync("   "));
    }

    [Fact]
    public async Task A_very_long_query_is_handled_without_failing()
    {
        await using var workspace = await TempWorkspace.CreateAsync();
        workspace.WriteFile("target.txt", "x");
        await workspace.IndexAsync();

        var giant = string.Join(' ', Enumerable.Range(0, 400).Select(i => $"term{i}"));
        var results = await workspace.SearchAsync(giant);

        // The point is that it returns cleanly; matching nothing is the correct answer.
        Assert.Empty(results);
    }

    private static PaxTarEntry CreateTarEntry(string name, string content)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        return new PaxTarEntry(TarEntryType.RegularFile, name)
        {
            DataStream = new MemoryStream(bytes),
        };
    }

    private static void SaveTextImage(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bitmap = new Bitmap(1000, 240);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.White);
        graphics.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;

        using var font = new Font(FontFamily.GenericSansSerif, 82, FontStyle.Bold, GraphicsUnit.Pixel);
        graphics.DrawString(text, font, Brushes.Black, new RectangleF(28, 60, 940, 120));
        bitmap.Save(path, ImageFormat.Png);
    }

    private static void SaveTextPdf(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var content = Encoding.ASCII.GetBytes($"BT /F1 36 Tf 72 520 Td ({EscapePdfString(text)}) Tj ET");
        WritePdf(path,
        [
            Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            Ascii("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Ascii("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>"),
            Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            StreamObject(string.Empty, content),
        ]);
    }

    private static void SaveScannedPdf(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const int width = 1400;
        const int height = 300;
        using var bitmap = new Bitmap(width, height);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.White);
            graphics.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
            using var font = new Font(FontFamily.GenericSansSerif, 72, FontStyle.Bold, GraphicsUnit.Pixel);
            graphics.DrawString(text, font, Brushes.Black, new RectangleF(32, 88, width - 64, 120));
        }

        using var jpeg = new MemoryStream();
        bitmap.Save(jpeg, ImageFormat.Jpeg);
        var image = jpeg.ToArray();
        var content = Encoding.ASCII.GetBytes($"q {width} 0 0 {height} 0 0 cm /Im1 Do Q");

        WritePdf(path,
        [
            Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            Ascii("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Ascii($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {width} {height}] /Resources << /XObject << /Im1 4 0 R >> >> /Contents 5 0 R >>"),
            StreamObject($" /Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode", image),
            StreamObject(string.Empty, content),
        ]);
    }

    private static void WritePdf(string path, IReadOnlyList<byte[]> objects)
    {
        using var stream = File.Create(path);
        var offsets = new List<long>();
        WriteAscii(stream, "%PDF-1.4\n%\u00e2\u00e3\u00cf\u00d3\n");

        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(stream.Position);
            WriteAscii(stream, $"{i + 1} 0 obj\n");
            stream.Write(objects[i]);
            WriteAscii(stream, "\nendobj\n");
        }

        var xref = stream.Position;
        WriteAscii(stream, $"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            WriteAscii(stream, offset.ToString("D10", System.Globalization.CultureInfo.InvariantCulture) + " 00000 n \n");
        }

        WriteAscii(stream, $"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
    }

    private static byte[] StreamObject(string dictionary, byte[] body)
    {
        var header = Encoding.ASCII.GetBytes($"<<{dictionary} /Length {body.Length} >>\nstream\n");
        var footer = Encoding.ASCII.GetBytes("\nendstream");
        var combined = new byte[header.Length + body.Length + footer.Length];
        Buffer.BlockCopy(header, 0, combined, 0, header.Length);
        Buffer.BlockCopy(body, 0, combined, header.Length, body.Length);
        Buffer.BlockCopy(footer, 0, combined, header.Length + body.Length, footer.Length);
        return combined;
    }

    private static byte[] Ascii(string value) => Encoding.ASCII.GetBytes(value);

    private static void WriteAscii(Stream stream, string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        stream.Write(bytes);
    }

    private static string EscapePdfString(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("(", "\\(", StringComparison.Ordinal)
            .Replace(")", "\\)", StringComparison.Ordinal);
}
