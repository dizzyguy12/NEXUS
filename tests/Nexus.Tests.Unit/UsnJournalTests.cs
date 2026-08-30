namespace Nexus.Tests.Unit;

using System.IO;
using System.Text;
using Nexus.Indexing;
using Xunit;

/// <summary>
/// Tests the NTFS master-file-table decoder against handcrafted <c>USN_RECORD_V2</c>
/// buffers.
///
/// Reading a real volume needs administrator rights, which a test run cannot assume. The
/// record layout and the path reconstruction are the parts that can actually be wrong, so
/// they are exercised directly here rather than being left to a machine-dependent
/// integration run.
/// </summary>
public sealed class UsnJournalTests
{
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeNormal = 0x80;
    private const ulong RootReference = 0x5000000000005;

    [Fact]
    public void Parse_reply_keeps_directories_and_skips_files()
    {
        var buffer = BuildReply(
            nextReference: 4242,
            (FileReference: 100UL, Parent: RootReference, Name: "Projects", IsDirectory: true),
            (FileReference: 101UL, Parent: 100UL, Name: "notes.txt", IsDirectory: false),
            (FileReference: 102UL, Parent: 100UL, Name: "NEXUS", IsDirectory: true));

        var records = UsnVolumeEnumerator.ParseReply(buffer, buffer.Length, out var next);

        Assert.Equal(4242UL, next);
        Assert.Equal(2, records.Count);
        Assert.Contains(records, r => r.Name == "Projects" && r.FileReference == 100);
        Assert.Contains(records, r => r.Name == "NEXUS" && r.ParentFileReference == 100);
        Assert.DoesNotContain(records, r => r.Name == "notes.txt");
    }

    [Fact]
    public void Parse_reply_rejects_a_record_that_claims_to_run_past_the_buffer()
    {
        var buffer = BuildReply(
            nextReference: 1,
            (FileReference: 100UL, Parent: RootReference, Name: "Projects", IsDirectory: true));

        // Overstate the record length: a driver reply that does this is corrupt, and the
        // decoder must refuse it rather than read adjacent memory.
        BitConverter.GetBytes(int.MaxValue).CopyTo(buffer, sizeof(ulong));

        Assert.Throws<InvalidDataException>(() =>
            UsnVolumeEnumerator.ParseReply(buffer, buffer.Length, out _));
    }

    [Fact]
    public void Parse_reply_rejects_a_name_that_extends_beyond_its_record()
    {
        var buffer = BuildReply(
            nextReference: 1,
            (FileReference: 100UL, Parent: RootReference, Name: "Projects", IsDirectory: true));

        // Name length beyond the record bound is the classic malformed-record case.
        BitConverter.GetBytes((ushort)4096).CopyTo(buffer, sizeof(ulong) + 56);

        Assert.Throws<InvalidDataException>(() =>
            UsnVolumeEnumerator.ParseReply(buffer, buffer.Length, out _));
    }

    [Fact]
    public void Build_paths_reconstructs_full_paths_from_parent_references()
    {
        var paths = UsnVolumeEnumerator.BuildPaths(
            [
                new UsnDirectoryRecord(100, RootReference, "Users"),
                new UsnDirectoryRecord(200, 100, "eikel"),
                new UsnDirectoryRecord(300, 200, "Documents"),
                new UsnDirectoryRecord(400, 300, "NEXUS"),
            ],
            @"C:\");

        Assert.Equal(@"C:\Users", paths[Key(100)]);
        Assert.Equal(@"C:\Users\eikel", paths[Key(200)]);
        Assert.Equal(@"C:\Users\eikel\Documents", paths[Key(300)]);
        Assert.Equal(@"C:\Users\eikel\Documents\NEXUS", paths[Key(400)]);
    }

    [Fact]
    public void Build_paths_drops_a_cycle_instead_of_walking_it_forever()
    {
        // A damaged volume can report a parent chain that loops. The map must still
        // return, and the sane entries must survive.
        var paths = UsnVolumeEnumerator.BuildPaths(
            [
                new UsnDirectoryRecord(100, RootReference, "Good"),
                new UsnDirectoryRecord(500, 501, "LoopA"),
                new UsnDirectoryRecord(501, 500, "LoopB"),
            ],
            @"D:\");

        Assert.Equal(@"D:\Good", paths[Key(100)]);
        Assert.False(paths.ContainsKey(Key(500)));
        Assert.False(paths.ContainsKey(Key(501)));
    }

    [Fact]
    public void Build_paths_handles_unicode_and_spaces_in_directory_names()
    {
        var paths = UsnVolumeEnumerator.BuildPaths(
            [
                new UsnDirectoryRecord(10, RootReference, "My Documents"),
                new UsnDirectoryRecord(11, 10, "Проекты 🎯"),
            ],
            @"E:\");

        Assert.Equal(@"E:\My Documents\Проекты 🎯", paths[Key(11)]);
    }

    [Fact]
    public void Parse_reply_treats_a_short_reply_as_the_end_of_the_enumeration()
    {
        var records = UsnVolumeEnumerator.ParseReply(new byte[8], 8, out var next);

        Assert.Empty(records);
        Assert.Equal(0UL, next);
    }

    private static string Key(ulong reference) =>
        reference.ToString("X16", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Builds a reply in the exact <c>USN_RECORD_V2</c> layout the driver produces: an
    /// eight-byte resume reference followed by variable-length records.
    /// </summary>
    private static byte[] BuildReply(
        ulong nextReference,
        params (ulong FileReference, ulong Parent, string Name, bool IsDirectory)[] entries)
    {
        using var memory = new MemoryStream();
        using var writer = new BinaryWriter(memory);
        writer.Write(nextReference);

        foreach (var (fileReference, parent, name, isDirectory) in entries)
        {
            var nameBytes = Encoding.Unicode.GetBytes(name);
            const int HeaderLength = 60;
            var recordLength = HeaderLength + nameBytes.Length;

            // USN_RECORD_V2 is 8-byte aligned.
            var padding = (8 - (recordLength % 8)) % 8;
            recordLength += padding;

            writer.Write(recordLength);          // 0  RecordLength
            writer.Write((ushort)2);             // 4  MajorVersion
            writer.Write((ushort)0);             // 6  MinorVersion
            writer.Write(fileReference);         // 8  FileReferenceNumber
            writer.Write(parent);                // 16 ParentFileReferenceNumber
            writer.Write(0L);                    // 24 Usn
            writer.Write(0L);                    // 32 TimeStamp
            writer.Write(0u);                    // 40 Reason
            writer.Write(0u);                    // 44 SourceInfo
            writer.Write(0u);                    // 48 SecurityId
            writer.Write(isDirectory ? FileAttributeDirectory : FileAttributeNormal); // 52 FileAttributes
            writer.Write((ushort)nameBytes.Length); // 56 FileNameLength
            writer.Write((ushort)HeaderLength);     // 58 FileNameOffset
            writer.Write(nameBytes);                // 60 FileName
            writer.Write(new byte[padding]);
        }

        writer.Flush();
        return memory.ToArray();
    }
}
