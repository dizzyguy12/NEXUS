namespace Nexus.Indexing;

using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

/// <summary>Outcome of a master-file-table directory enumeration.</summary>
/// <param name="Succeeded">True when the volume was enumerated.</param>
/// <param name="DirectoriesByIdentity">Directory file reference number (hex) to full path.</param>
/// <param name="Message">Plain-language outcome, shown in diagnostics.</param>
/// <param name="Elapsed">How long the enumeration took.</param>
public sealed record UsnDirectoryIndex(
    bool Succeeded,
    IReadOnlyDictionary<string, string> DirectoriesByIdentity,
    string Message,
    TimeSpan Elapsed)
{
    /// <summary>An enumeration that could not run.</summary>
    public static UsnDirectoryIndex Unavailable(string message) =>
        new(false, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), message, TimeSpan.Zero);
}

/// <summary>One directory read from the NTFS master file table.</summary>
/// <param name="FileReference">The directory's own file reference number.</param>
/// <param name="ParentFileReference">The containing directory's file reference number.</param>
/// <param name="Name">The directory's own name, without any path.</param>
public sealed record UsnDirectoryRecord(ulong FileReference, ulong ParentFileReference, string Name);

/// <summary>
/// Enumerates an NTFS volume's directory tree straight from the master file table using
/// <c>FSCTL_ENUM_USN_DATA</c>.
///
/// Why this exists: the change journal reports file reference numbers, not paths. Without
/// a way to resolve an arbitrary parent reference, any change under a directory NEXUS has
/// not indexed forces a full reconciliation scan. One MFT pass builds the whole directory
/// map in a fraction of the time a directory-by-directory walk would take, which keeps
/// incremental indexing incremental.
///
/// Only directories are retained. They are a small fraction of the entries on a volume,
/// so the map stays modest even on a disk with millions of files.
/// </summary>
public sealed class UsnVolumeEnumerator
{
    private const uint FsctlEnumUsnData = 0x000900b3;

    /// <summary>Size of the fixed USN_RECORD_V2 header that precedes the file name.</summary>
    private const int MinimumRecordLength = 60;
    private const uint FileAttributeDirectory = 0x00000010;

    /// <summary>Root of every NTFS volume has this well-known file reference number.</summary>
    private const ulong RootFileReference = 0x5000000000005;

    /// <summary>
    /// Upper bound on retained directories. A volume larger than this still works; the
    /// enumeration simply stops contributing and the journal falls back to reconciliation
    /// rather than consuming unbounded memory.
    /// </summary>
    public const int MaximumDirectories = 2_000_000;

    private readonly ILogger<UsnVolumeEnumerator> _logger;

    /// <summary>Creates the enumerator.</summary>
    public UsnVolumeEnumerator(ILogger<UsnVolumeEnumerator> logger) => _logger = logger;

    /// <summary>
    /// Builds the directory map for a volume. Returns an unavailable result rather than
    /// throwing when the volume is not NTFS, the journal is disabled, or the process
    /// lacks the privilege to read it.
    /// </summary>
    /// <param name="volumeRoot">Volume root such as <c>C:\</c>.</param>
    /// <param name="cancellationToken">Cancels the enumeration.</param>
    public UsnDirectoryIndex EnumerateDirectories(string volumeRoot, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(volumeRoot);

        if (!OperatingSystem.IsWindows())
        {
            return UsnDirectoryIndex.Unavailable("Master file table enumeration is a Windows feature.");
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            using var handle = VolumeAccess.Open(volumeRoot, out var reason);
            if (handle.IsInvalid)
            {
                return UsnDirectoryIndex.Unavailable(reason);
            }

            var records = ReadDirectoryRecords(handle, cancellationToken, out var truncated);
            var paths = ResolvePaths(records, volumeRoot);
            stopwatch.Stop();

            var message = truncated
                ? $"Enumerated {paths.Count:N0} directories before reaching the safety limit."
                : $"Enumerated {paths.Count:N0} directories in {stopwatch.ElapsedMilliseconds:N0} ms.";

            return new UsnDirectoryIndex(!truncated, paths, message, stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            stopwatch.Stop();
            _logger.LogDebug(ex, "Master file table enumeration failed for {Volume}.", volumeRoot);
            return UsnDirectoryIndex.Unavailable(ex.Message);
        }
    }

    /// <summary>
    /// Reads every directory record from the master file table.
    ///
    /// <c>FSCTL_ENUM_USN_DATA</c> returns entries in file-reference order. The first eight
    /// bytes of each reply are the reference number to resume from, so the loop simply
    /// feeds that back until the driver reports it has run out.
    /// </summary>
    /// <summary>
    /// Parses one <c>FSCTL_ENUM_USN_DATA</c> reply buffer, keeping only directories.
    ///
    /// Exposed because volume handles need elevation: this is the part that decodes the
    /// on-disk record layout, and it is tested directly against known record bytes.
    /// </summary>
    /// <param name="buffer">The reply buffer, starting with the resume reference number.</param>
    /// <param name="bytesReturned">Bytes the driver reported.</param>
    /// <param name="nextFileReference">Reference number to resume the enumeration from.</param>
    public static IReadOnlyList<UsnDirectoryRecord> ParseReply(
        ReadOnlySpan<byte> buffer,
        int bytesReturned,
        out ulong nextFileReference)
    {
        if (bytesReturned <= sizeof(ulong) || bytesReturned > buffer.Length)
        {
            nextFileReference = 0;
            return [];
        }

        nextFileReference = BitConverter.ToUInt64(buffer[..sizeof(ulong)]);
        var records = new List<UsnDirectoryRecord>();
        var offset = sizeof(ulong);

        while (offset < bytesReturned)
        {
            var recordLength = BitConverter.ToInt32(buffer.Slice(offset, sizeof(int)));

            // The length is compared by subtraction so a hostile or corrupt value close to
            // int.MaxValue cannot overflow the bound check and let the reads below run off
            // the end of the buffer.
            if (recordLength < MinimumRecordLength || recordLength > bytesReturned - offset)
            {
                throw new InvalidDataException("The master file table returned a malformed record.");
            }

            var attributes = BitConverter.ToUInt32(buffer.Slice(offset + 52, sizeof(uint)));
            if ((attributes & FileAttributeDirectory) != 0)
            {
                var nameLength = BitConverter.ToUInt16(buffer.Slice(offset + 56, sizeof(ushort)));
                var nameOffset = BitConverter.ToUInt16(buffer.Slice(offset + 58, sizeof(ushort)));

                if (nameOffset + nameLength > recordLength)
                {
                    throw new InvalidDataException("The master file table returned a malformed name.");
                }

                records.Add(new UsnDirectoryRecord(
                    BitConverter.ToUInt64(buffer.Slice(offset + 8, sizeof(ulong))),
                    BitConverter.ToUInt64(buffer.Slice(offset + 16, sizeof(ulong))),
                    Encoding.Unicode.GetString(buffer.Slice(offset + nameOffset, nameLength))));
            }

            offset += recordLength;
        }

        return records;
    }

    /// <summary>
    /// Turns parsed directory records into full paths, memoising ancestors so a deep tree
    /// costs one traversal per directory rather than one per ancestor.
    /// </summary>
    /// <param name="records">Directory records gathered from the master file table.</param>
    /// <param name="volumeRoot">Volume root such as <c>C:\</c>.</param>
    public static IReadOnlyDictionary<string, string> BuildPaths(
        IEnumerable<UsnDirectoryRecord> records,
        string volumeRoot)
    {
        ArgumentNullException.ThrowIfNull(records);
        var map = new Dictionary<ulong, (ulong Parent, string Name)>();
        foreach (var record in records)
        {
            map[record.FileReference] = (record.ParentFileReference, record.Name);
        }

        return ResolvePaths(map, volumeRoot);
    }

    private static Dictionary<ulong, (ulong Parent, string Name)> ReadDirectoryRecords(
        SafeFileHandle handle,
        CancellationToken cancellationToken,
        out bool truncated)
    {
        var directories = new Dictionary<ulong, (ulong Parent, string Name)>();
        var buffer = new byte[1024 * 1024];
        ulong startFileReference = 0;
        truncated = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var input = new MftEnumData
            {
                StartFileReferenceNumber = startFileReference,
                LowUsn = 0,
                HighUsn = long.MaxValue,
            };

            var inputSize = Marshal.SizeOf<MftEnumData>();
            var inputBuffer = new byte[inputSize];
            var pinned = GCHandle.Alloc(inputBuffer, GCHandleType.Pinned);
            try
            {
                Marshal.StructureToPtr(input, pinned.AddrOfPinnedObject(), fDeleteOld: false);
            }
            finally
            {
                pinned.Free();
            }

            if (!DeviceIoControl(
                    handle,
                    FsctlEnumUsnData,
                    inputBuffer,
                    inputBuffer.Length,
                    buffer,
                    buffer.Length,
                    out var bytesReturned,
                    IntPtr.Zero))
            {
                var error = Marshal.GetLastWin32Error();
                if (error is 38 /* ERROR_HANDLE_EOF */ or 87 /* ERROR_INVALID_PARAMETER at end */)
                {
                    break;
                }

                throw new Win32Exception(error, "Could not enumerate the NTFS master file table.");
            }

            if (bytesReturned <= sizeof(ulong))
            {
                break;
            }

            foreach (var record in ParseReply(buffer, bytesReturned, out startFileReference))
            {
                directories[record.FileReference] = (record.ParentFileReference, record.Name);

                if (directories.Count > MaximumDirectories)
                {
                    truncated = true;
                    return directories;
                }
            }
        }

        return directories;
    }

    /// <summary>
    /// Walks each directory up to the volume root to produce a full path.
    ///
    /// Parents are memoised, so a deep tree costs one traversal per directory rather than
    /// one per ancestor. A cycle - which a damaged volume can produce - is bounded rather
    /// than followed forever.
    /// </summary>
    private static Dictionary<string, string> ResolvePaths(
        Dictionary<ulong, (ulong Parent, string Name)> directories,
        string volumeRoot)
    {
        var root = volumeRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var resolved = new Dictionary<ulong, string>(directories.Count);
        var result = new Dictionary<string, string>(directories.Count, StringComparer.OrdinalIgnoreCase);
        var chain = new List<ulong>(64);

        foreach (var reference in directories.Keys)
        {
            chain.Clear();
            var current = reference;
            string? basePath = null;

            while (true)
            {
                if (resolved.TryGetValue(current, out var known))
                {
                    basePath = known;
                    break;
                }

                if (current == RootFileReference || !directories.TryGetValue(current, out var entry))
                {
                    basePath = root;
                    break;
                }

                if (chain.Count >= 256)
                {
                    // Depth this extreme means a damaged or looping tree; drop the branch.
                    basePath = null;
                    break;
                }

                chain.Add(current);
                current = entry.Parent;
            }

            if (basePath is null)
            {
                continue;
            }

            for (var i = chain.Count - 1; i >= 0; i--)
            {
                var link = chain[i];
                basePath = Path.Combine(basePath, directories[link].Name);
                resolved[link] = basePath;
            }

            if (resolved.TryGetValue(reference, out var path))
            {
                result[reference.ToString("X16", CultureInfo.InvariantCulture)] = path;
            }
        }

        return result;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint controlCode,
        byte[]? inBuffer,
        int inBufferSize,
        byte[] outBuffer,
        int outBufferSize,
        out int bytesReturned,
        IntPtr overlapped);

    [StructLayout(LayoutKind.Sequential)]
    private struct MftEnumData
    {
        public ulong StartFileReferenceNumber;
        public long LowUsn;
        public long HighUsn;
    }
}
