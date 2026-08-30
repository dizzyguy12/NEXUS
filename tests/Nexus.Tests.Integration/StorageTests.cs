namespace Nexus.Tests.Integration;

using Nexus.Core.Indexing;
using Nexus.Core.Model;
using Nexus.Core.Query;
using Nexus.Core.Release;
using Nexus.Storage;
using Xunit;

/// <summary>Exercises schema creation, full-text behaviour, persistence and recovery.</summary>
[Collection(ReleaseTierCollection.Name)]
public sealed class StorageTests
{
    [Fact]
    public async Task Migration_creates_schema_at_target_version()
    {
        await using var db = await TempDatabase.CreateAsync();

        await using var connection = await db.Database.OpenConnectionAsync();
        var version = await DatabaseMigrator.GetVersionAsync(connection, CancellationToken.None);

        Assert.Equal(DatabaseMigrator.TargetVersion, version);
        Assert.Null(await db.Database.CheckIntegrityAsync());
    }

    [Fact]
    public async Task Migration_is_idempotent_across_reopen()
    {
        var directory = Path.Combine(Path.GetTempPath(), "nexus-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "index.db");

        try
        {
            for (var i = 0; i < 3; i++)
            {
                using var database = new NexusDatabase(
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<NexusDatabase>.Instance, path);
                var version = await database.InitializeAsync();
                Assert.Equal(DatabaseMigrator.TargetVersion, version);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
        }
    }

    [Fact]
    public async Task Full_text_search_finds_a_file_by_name_token()
    {
        await using var db = await TempDatabase.CreateAsync();
        var locationId = await db.Store.UpsertLocationAsync(new IndexedLocation
        {
            Path = @"C:\Assets",
            DisplayName = "Assets",
        });

        await db.Store.UpsertFilesAsync(
        [
            Write(locationId, @"C:\Assets\WebSwing_03.fbx", ResultKind.Model3D, "fbx",
                searchableName: "WebSwing_03.fbx web swing 03 fbx webswing"),
            Write(locationId, @"C:\Assets\HeroTraversal.blend", ResultKind.Model3D, "blend",
                searchableName: "HeroTraversal.blend hero traversal blend herotraversal"),
        ]);

        var query = Parse("swing");
        var matches = await db.Store.SearchAsync(query, SearchMode.All, 20);

        Assert.Single(matches);
        Assert.Equal(@"C:\Assets\WebSwing_03.fbx", matches[0].File.Path);
        Assert.True(matches[0].TextScore > 0, "A full-text hit must carry a positive score.");
    }

    [Fact]
    public async Task Substring_fallback_uses_path_context_for_compound_resource_names()
    {
        await using var db = await TempDatabase.CreateAsync();
        var locationId = await db.Store.UpsertLocationAsync(new IndexedLocation
        {
            Path = @"C:\Assets",
            DisplayName = "Assets",
        });

        await db.Store.UpsertFilesAsync(
        [
            Write(locationId, @"C:\Assets\Animation\SpiderSwing.fbx", ResultKind.Model3D, "fbx",
                searchableName: "SpiderSwing.fbx spiderswing fbx"),
        ]);

        var matches = await db.Store.SearchAsync(Parse("spider swing animation"), SearchMode.Resources, 20);

        Assert.Single(matches);
        Assert.Equal(@"C:\Assets\Animation\SpiderSwing.fbx", matches[0].File.Path);
    }

    [Fact]
    public async Task Fuzzy_search_finds_typoed_resource_names()
    {
        // Typo tolerance is a NEXUS 1.5 module, so the tier is pinned rather than
        // inherited from whichever release this test run was built for.
        using var tier = new ReleaseTierScope(ReleaseTier.V15);
        await using var db = await TempDatabase.CreateAsync();
        var locationId = await db.Store.UpsertLocationAsync(new IndexedLocation { Path = @"C:\Assets", DisplayName = "Assets" });

        await db.Store.UpsertFilesAsync(
        [
            Write(locationId, @"C:\Assets\SpiderAnimation.fbx", ResultKind.Model3D, "fbx",
                searchableName: "SpiderAnimation.fbx spider animation fbx"),
            Write(locationId, @"C:\Assets\CalculateSwingVelocity.cpp", ResultKind.Code, "cpp",
                searchableName: "CalculateSwingVelocity.cpp calculate swing velocity calculateswingvelocity"),
        ]);

        var spider = await db.Store.SearchAsync(Parse("spder animaton"), SearchMode.Resources, 20);
        Assert.Contains(spider, m => m.File.Path == @"C:\Assets\SpiderAnimation.fbx");

        var code = await db.Store.SearchAsync(Parse("calculateSwingVelcity"), SearchMode.Code, 20);
        Assert.Contains(code, m => m.File.Path == @"C:\Assets\CalculateSwingVelocity.cpp");
    }

    [Fact]
    public async Task Exact_matches_are_returned_ahead_of_fuzzy_matches()
    {
        using var tier = new ReleaseTierScope(ReleaseTier.V15);
        await using var db = await TempDatabase.CreateAsync();
        var locationId = await db.Store.UpsertLocationAsync(new IndexedLocation { Path = @"C:\Assets", DisplayName = "Assets" });

        await db.Store.UpsertFilesAsync(
        [
            Write(locationId, @"C:\Assets\Spider.fbx", ResultKind.Model3D, "fbx",
                searchableName: "Spider.fbx spider"),
            Write(locationId, @"C:\Assets\Spiderz.fbx", ResultKind.Model3D, "fbx",
                searchableName: "Spiderz.fbx spiderz"),
        ]);

        var matches = await db.Store.SearchAsync(Parse("spider"), SearchMode.Resources, 20);

        Assert.True(matches.Count >= 2);
        Assert.Equal(@"C:\Assets\Spider.fbx", matches[0].File.Path);
    }

    [Fact]
    public async Task A_one_zero_build_matches_exactly_and_does_not_guess_at_typos()
    {
        // NEXUS 1.0 is a complete deterministic search platform: exact, prefix and
        // substring matching all work, and a typo simply does not match. This proves the
        // 1.0 release surface is a real boundary rather than a label on the same build.
        using var tier = new ReleaseTierScope(ReleaseTier.V10);
        await using var db = await TempDatabase.CreateAsync();
        var locationId = await db.Store.UpsertLocationAsync(
            new IndexedLocation { Path = @"C:\Assets", DisplayName = "Assets" });

        await db.Store.UpsertFilesAsync(
        [
            Write(locationId, @"C:\Assets\SpiderAnimation.fbx", ResultKind.Model3D, "fbx",
                searchableName: "SpiderAnimation.fbx spider animation fbx"),
        ]);

        var exact = await db.Store.SearchAsync(Parse("spider animation"), SearchMode.Resources, 20);
        Assert.Contains(exact, m => m.File.Path == @"C:\Assets\SpiderAnimation.fbx");

        var typo = await db.Store.SearchAsync(Parse("spder animaton"), SearchMode.Resources, 20);
        Assert.DoesNotContain(typo, m => m.File.Path == @"C:\Assets\SpiderAnimation.fbx");
    }

    [Fact]
    public async Task Full_text_search_finds_a_file_by_extracted_content()
    {
        await using var db = await TempDatabase.CreateAsync();
        var locationId = await db.Store.UpsertLocationAsync(new IndexedLocation { Path = @"C:\Src", DisplayName = "Src" });

        await db.Store.UpsertFilesAsync(
        [
            Write(locationId, @"C:\Src\Physics.cpp", ResultKind.Code, "cpp",
                searchableName: "Physics.cpp physics cpp",
                content: "float ComputeSwingVelocity(const FVector& Anchor) { return Tension * 2.f; }"),
        ]);

        var matches = await db.Store.SearchAsync(Parse("ComputeSwingVelocity"), SearchMode.All, 20);

        Assert.Single(matches);
        Assert.Equal(@"C:\Src\Physics.cpp", matches[0].File.Path);
    }

    [Fact]
    public async Task Index_survives_reopening_the_database()
    {
        var directory = Path.Combine(Path.GetTempPath(), "nexus-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "index.db");

        try
        {
            long locationId;
            using (var database = new NexusDatabase(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<NexusDatabase>.Instance, path))
            {
                var store = new SqliteIndexStore(
                    database, Microsoft.Extensions.Logging.Abstractions.NullLogger<SqliteIndexStore>.Instance);
                await store.InitializeAsync();
                locationId = await store.UpsertLocationAsync(new IndexedLocation { Path = @"C:\P", DisplayName = "P" });
                await store.UpsertFilesAsync([Write(locationId, @"C:\P\persisted.txt", ResultKind.Document, "txt",
                    searchableName: "persisted.txt persisted txt")]);
            }

            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

            using (var database = new NexusDatabase(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<NexusDatabase>.Instance, path))
            {
                var store = new SqliteIndexStore(
                    database, Microsoft.Extensions.Logging.Abstractions.NullLogger<SqliteIndexStore>.Instance);
                await store.InitializeAsync();

                var matches = await store.SearchAsync(Parse("persisted"), SearchMode.All, 10);
                Assert.Single(matches);

                var stats = await store.GetStatisticsAsync();
                Assert.Equal(1, stats.TotalItems);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
        }
    }

    [Fact]
    public async Task Stable_file_identity_moves_existing_row_to_new_path()
    {
        await using var db = await TempDatabase.CreateAsync();
        var locationId = await db.Store.UpsertLocationAsync(new IndexedLocation { Path = @"C:\Moves", DisplayName = "Moves" });

        var original = Write(locationId, @"C:\Moves\OldName.txt", ResultKind.Document, "txt",
            searchableName: "OldName.txt old name");
        original.File.FileIdentity = "00000000000000A1";
        original.File.VolumeSerial = "0000002A";
        await db.Store.UpsertFilesAsync([original]);

        var moved = Write(locationId, @"C:\Moves\Nested\NewName.txt", ResultKind.Document, "txt",
            searchableName: "NewName.txt new name");
        moved.File.FileIdentity = original.File.FileIdentity;
        moved.File.VolumeSerial = original.File.VolumeSerial;
        await db.Store.UpsertFilesAsync([moved]);

        Assert.Null(await db.Store.GetByPathAsync(@"C:\Moves\OldName.txt"));
        var current = await db.Store.GetByPathAsync(@"C:\Moves\Nested\NewName.txt");
        Assert.NotNull(current);
        Assert.Equal("00000000000000A1", current.FileIdentity);
        Assert.Equal(1, (await db.Store.GetStatisticsAsync()).TotalItems);
    }

    [Fact]
    public async Task Deleting_a_file_removes_it_from_full_text_results()
    {
        await using var db = await TempDatabase.CreateAsync();
        var locationId = await db.Store.UpsertLocationAsync(new IndexedLocation { Path = @"C:\D", DisplayName = "D" });
        await db.Store.UpsertFilesAsync([Write(locationId, @"C:\D\doomed.txt", ResultKind.Document, "txt",
            searchableName: "doomed.txt doomed txt")]);

        Assert.Single(await db.Store.SearchAsync(Parse("doomed"), SearchMode.All, 10));

        await db.Store.DeleteFilesAsync([@"C:\D\doomed.txt"]);

        Assert.Empty(await db.Store.SearchAsync(Parse("doomed"), SearchMode.All, 10));
        Assert.Equal(0, (await db.Store.GetStatisticsAsync()).TotalItems);
    }

    [Fact]
    public async Task Sweep_removes_entries_not_touched_by_the_current_scan()
    {
        await using var db = await TempDatabase.CreateAsync();
        var locationId = await db.Store.UpsertLocationAsync(new IndexedLocation { Path = @"C:\S", DisplayName = "S" });

        var old = Write(locationId, @"C:\S\stale.txt", ResultKind.Document, "txt", searchableName: "stale.txt stale");
        old.File.IndexedUtc = DateTimeOffset.UtcNow.AddMinutes(-10);
        var fresh = Write(locationId, @"C:\S\live.txt", ResultKind.Document, "txt", searchableName: "live.txt live");
        fresh.File.IndexedUtc = DateTimeOffset.UtcNow;

        await db.Store.UpsertFilesAsync([old, fresh]);

        var removed = await db.Store.SweepStaleAsync(locationId, DateTimeOffset.UtcNow.AddMinutes(-1));

        Assert.Equal(1, removed);
        Assert.Empty(await db.Store.SearchAsync(Parse("stale"), SearchMode.All, 10));
        Assert.Single(await db.Store.SearchAsync(Parse("live"), SearchMode.All, 10));
    }

    [Fact]
    public async Task Wildcard_only_query_returns_matching_extensions()
    {
        await using var db = await TempDatabase.CreateAsync();
        var locationId = await db.Store.UpsertLocationAsync(new IndexedLocation { Path = @"C:\W", DisplayName = "W" });

        await db.Store.UpsertFilesAsync(
        [
            Write(locationId, @"C:\W\scene.blend", ResultKind.Model3D, "blend", searchableName: "scene.blend scene"),
            Write(locationId, @"C:\W\notes.txt", ResultKind.Document, "txt", searchableName: "notes.txt notes"),
        ]);

        var matches = await db.Store.SearchAsync(Parse("*.blend"), SearchMode.All, 10);

        Assert.Single(matches);
        Assert.Equal("blend", matches[0].File.Extension);
    }

    [Fact]
    public async Task Archive_member_names_are_searchable()
    {
        await using var db = await TempDatabase.CreateAsync();
        var locationId = await db.Store.UpsertLocationAsync(new IndexedLocation { Path = @"C:\A", DisplayName = "A" });

        var archive = Write(locationId, @"C:\A\ExpressiveAnimations.zip", ResultKind.Archive, "zip",
            searchableName: "ExpressiveAnimations.zip expressive animations zip");
        await db.Store.UpsertFilesAsync([archive]);
        await db.Store.ReplaceArchiveEntriesAsync(archive.File.Id,
        [
            new ArchiveEntryWrite("anims/web_swing_loop.fbx", 4096),
            new ArchiveEntryWrite("readme.txt", 128),
        ]);

        var matches = await db.Store.SearchAsync(Parse("web swing"), SearchMode.All, 10);

        var hit = Assert.Single(matches);
        Assert.Equal(@"C:\A\ExpressiveAnimations.zip", hit.File.Path);
        Assert.Equal("anims/web_swing_loop.fbx", hit.ArchiveMatch);
    }

    [Fact]
    public async Task Resource_format_query_finds_direct_files_and_archive_members()
    {
        await using var db = await TempDatabase.CreateAsync();
        var locationId = await db.Store.UpsertLocationAsync(new IndexedLocation { Path = @"C:\R", DisplayName = "R" });

        var archive = Write(locationId, @"C:\R\AnimationPack.7z", ResultKind.Archive, "7z",
            searchableName: "AnimationPack.7z animation pack");
        await db.Store.UpsertFilesAsync(
        [
            Write(locationId, @"C:\R\SpiderSwing.fbx", ResultKind.Model3D, "fbx",
                searchableName: "SpiderSwing.fbx spider swing fbx"),
            archive,
        ]);
        await db.Store.ReplaceArchiveEntriesAsync(archive.File.Id,
        [
            new ArchiveEntryWrite("Spider/Swing_Start.fbx", 100),
            new ArchiveEntryWrite("Spider/Swing_Release.fbx", 100),
            new ArchiveEntryWrite("notes.txt", 50),
        ]);

        var matches = await db.Store.SearchAsync(Parse("spider swing format:fbx"), SearchMode.Resources, 10);

        Assert.Contains(matches, m => m.File.Path == @"C:\R\SpiderSwing.fbx");
        var archiveHit = Assert.Single(matches, m => m.File.Path == @"C:\R\AnimationPack.7z");
        Assert.EndsWith(".fbx", archiveHit.ArchiveMatch, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Related_files_prefers_same_directory_neighbours()
    {
        await using var db = await TempDatabase.CreateAsync();
        var locationId = await db.Store.UpsertLocationAsync(new IndexedLocation { Path = @"C:\Animations", DisplayName = "Animations" });

        await db.Store.UpsertFilesAsync(
        [
            Write(locationId, @"C:\Animations\Spider\Swing_Start.fbx", ResultKind.Model3D, "fbx",
                searchableName: "Swing_Start.fbx swing start fbx"),
            Write(locationId, @"C:\Animations\Spider\Swing_Loop.fbx", ResultKind.Model3D, "fbx",
                searchableName: "Swing_Loop.fbx swing loop fbx"),
            Write(locationId, @"C:\Animations\Other\Unrelated.fbx", ResultKind.Model3D, "fbx",
                searchableName: "Unrelated.fbx unrelated fbx"),
        ]);

        var related = await db.Store.GetRelatedFilesAsync(@"C:\Animations\Spider\Swing_Start.fbx", 10);

        Assert.Contains(related, f => f.Path == @"C:\Animations\Spider\Swing_Loop.fbx");
        Assert.DoesNotContain(related, f => f.Path == @"C:\Animations\Other\Unrelated.fbx");
    }

    [Fact]
    public async Task Archive_member_match_enriches_existing_archive_hit()
    {
        await using var db = await TempDatabase.CreateAsync();
        var locationId = await db.Store.UpsertLocationAsync(new IndexedLocation { Path = @"C:\A", DisplayName = "A" });

        var archive = Write(locationId, @"C:\A\AnimationPack.7z", ResultKind.Archive, "7z",
            searchableName: "AnimationPack.7z spider swing animation pack");
        await db.Store.UpsertFilesAsync([archive]);
        await db.Store.ReplaceArchiveEntriesAsync(archive.File.Id,
        [
            new ArchiveEntryWrite("Spider/Animation_Swing_Start.fbx", 100),
            new ArchiveEntryWrite("notes.txt", 50),
        ]);

        var matches = await db.Store.SearchAsync(Parse("spider swing animation"), SearchMode.Resources, 10);

        var archiveHit = Assert.Single(matches);
        Assert.Equal(@"C:\A\AnimationPack.7z", archiveHit.File.Path);
        Assert.Equal("Spider/Animation_Swing_Start.fbx", archiveHit.ArchiveMatch);
    }

    [Fact]
    public async Task Change_journal_state_round_trips_by_volume()
    {
        await using var db = await TempDatabase.CreateAsync();
        var updated = DateTimeOffset.UtcNow;
        var state = new ChangeJournalState(
            "0000BEEF",
            @"C:\",
            "NTFS",
            42UL,
            123456L,
            updated,
            "USN Journal healthy.");

        await db.Store.UpsertChangeJournalStateAsync(state);

        var single = await db.Store.GetChangeJournalStateAsync("0000BEEF");
        var all = await db.Store.GetChangeJournalStatesAsync();

        Assert.NotNull(single);
        Assert.Equal(state.VolumeRoot, single!.VolumeRoot);
        Assert.Equal(state.FileSystem, single.FileSystem);
        Assert.Equal(state.JournalId, single.JournalId);
        Assert.Equal(state.LastProcessedUsn, single.LastProcessedUsn);
        Assert.Equal(state.Status, single.Status);
        Assert.Contains(all, s => s.VolumeSerial == "0000BEEF");
    }

    [Fact]
    public async Task Ocr_results_are_summarized_and_returned_with_search_matches()
    {
        await using var db = await TempDatabase.CreateAsync();
        var locationId = await db.Store.UpsertLocationAsync(new IndexedLocation { Path = @"C:\OCR", DisplayName = "OCR" });
        var write = Write(
            locationId,
            @"C:\OCR\scan.png",
            ResultKind.Image,
            "png",
            searchableName: "scan.png scan png",
            content: "NEXUS OCR MARKER 4821");

        await db.Store.UpsertFilesAsync([write]);
        await db.Store.UpsertOcrResultsAsync(
        [
            new OcrIndexEntry(
                write.File.Id,
                write.File.Path,
                write.File.Fingerprint,
                OcrIndexStatus.Indexed,
                "Tesseract 5.5",
                "eng",
                1,
                0.92,
                DateTimeOffset.UtcNow,
                null),
        ]);

        var summary = await db.Store.GetOcrSummaryAsync();
        var fingerprints = await db.Store.GetDirectoryOcrFingerprintsAsync(@"C:\OCR");
        var matches = await db.Store.SearchAsync(Parse("4821"), SearchMode.All, 10);

        Assert.Equal(1, summary.Indexed);
        Assert.Equal(0, summary.Failed);
        Assert.True(fingerprints.TryGetValue(@"C:\OCR\scan.png", out var fingerprint));
        Assert.Equal(OcrIndexStatus.Indexed, fingerprint!.Status);
        var hit = Assert.Single(matches);
        Assert.Equal(OcrIndexStatus.Indexed, hit.OcrStatus);
        Assert.Equal("Tesseract 5.5", hit.OcrEngine);
        Assert.Equal(0.92, hit.OcrConfidence);
    }

    [Fact]
    public async Task A_corrupt_database_is_quarantined_and_rebuilt()
    {
        var directory = Path.Combine(Path.GetTempPath(), "nexus-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "index.db");

        // A file that is definitively not a SQLite database.
        await File.WriteAllTextAsync(path, "this is not a database, not even slightly");

        try
        {
            using var database = new NexusDatabase(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<NexusDatabase>.Instance, path);
            var store = new SqliteIndexStore(
                database, Microsoft.Extensions.Logging.Abstractions.NullLogger<SqliteIndexStore>.Instance);

            await store.InitializeAsync();

            // The damaged file was preserved rather than destroyed, and a working index exists.
            Assert.NotEmpty(Directory.GetFiles(directory, "index.db.damaged-*"));
            Assert.Null(await database.CheckIntegrityAsync());
            Assert.Equal(0, (await store.GetStatisticsAsync()).TotalItems);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
        }
    }

    private static SearchQuery Parse(string text) =>
        new Nexus.Search.QueryParser().Parse(text);

    private static IndexedFileWrite Write(
        long locationId,
        string path,
        ResultKind kind,
        string extension,
        string searchableName,
        string? content = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new IndexedFileWrite
        {
            File = new IndexedFile
            {
                LocationId = locationId,
                Path = path,
                Directory = Path.GetDirectoryName(path)!,
                Name = Path.GetFileName(path),
                NameWithoutExtension = Path.GetFileNameWithoutExtension(path),
                Extension = extension,
                Kind = kind,
                SizeBytes = 1024,
                CreatedUtc = now,
                ModifiedUtc = now,
                IndexedUtc = now,
                State = content is null ? IndexEntryState.MetadataOnly : IndexEntryState.ContentIndexed,
                Fingerprint = IndexedFile.BuildFingerprint(1024, now),
            },
            SearchableName = searchableName,
            SearchablePath = path,
            SearchableContent = content,
        };
    }
}
