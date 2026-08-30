namespace Nexus.Indexing;

using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using Nexus.Core.Indexing;
using Nexus.Storage;

/// <summary>Result of attempting to replay the NTFS USN journal for one indexed root.</summary>
public sealed record UsnCatchUpResult(
    bool UsedJournal,
    bool NeedsReconciliation,
    string Status,
    string FileSystem,
    string VolumeSerial,
    ulong? JournalId,
    long? LastProcessedUsn,
    IReadOnlyList<FileChange> Changes,
    ChangeJournalState? NextState);

/// <summary>Reads the NTFS USN Change Journal and projects records onto index changes.</summary>
public sealed class UsnChangeJournal
{
    private const uint FsctlQueryUsnJournal = 0x000900f4;
    private const uint FsctlReadUsnJournal = 0x000900bb;
    private const uint ReasonMaskAll = 0xFFFFFFFF;

    private const uint ReasonDataOverwrite = 0x00000001;
    private const uint ReasonDataExtend = 0x00000002;
    private const uint ReasonDataTruncation = 0x00000004;
    private const uint ReasonNamedDataOverwrite = 0x00000010;
    private const uint ReasonNamedDataExtend = 0x00000020;
    private const uint ReasonNamedDataTruncation = 0x00000040;
    private const uint ReasonFileCreate = 0x00000100;
    private const uint ReasonFileDelete = 0x00000200;
    private const uint ReasonBasicInfoChange = 0x00008000;
    private const uint ReasonRenameOldName = 0x00001000;
    private const uint ReasonRenameNewName = 0x00002000;
    private const uint FileAttributeDirectory = 0x00000010;

    /// <summary>How long a master-file-table directory map is reused before rebuilding.</summary>
    private static readonly TimeSpan DirectoryMapLifetime = TimeSpan.FromMinutes(10);

    private readonly IIndexStore _store;
    private readonly UsnVolumeEnumerator _enumerator;
    private readonly ILogger<UsnChangeJournal> _logger;
    private readonly Dictionary<string, (UsnDirectoryIndex Index, DateTimeOffset ExpiresUtc)> _directoryMaps =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates the reader.</summary>
    public UsnChangeJournal(IIndexStore store, UsnVolumeEnumerator enumerator, ILogger<UsnChangeJournal> logger)
    {
        _store = store;
        _enumerator = enumerator;
        _logger = logger;
    }

    /// <summary>Attempts to catch up one indexed root from its persisted USN position.</summary>
    public async Task<UsnCatchUpResult> CatchUpAsync(
        IndexedLocation location,
        CancellationToken cancellationToken = default)
    {
        var volume = TryGetVolume(location.Path);
        if (volume is null)
        {
            return Fallback(location.Path, "Unknown", "Volume unavailable.");
        }

        if (!OperatingSystem.IsWindows() || !volume.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
        {
            return Fallback(location.Path, volume.FileSystem, "USN is available only on NTFS volumes.", volume.VolumeSerial);
        }

        try
        {
            using var handle = VolumeAccess.Open(volume.VolumeRoot, out var reason);
            if (handle.IsInvalid)
            {
                return Fallback(location.Path, volume.FileSystem, reason, volume.VolumeSerial);
            }

            var journal = QueryJournal(handle);
            var persisted = await _store.GetChangeJournalStateAsync(volume.VolumeSerial, cancellationToken);
            if (persisted is null)
            {
                return NeedsInitialScan(volume, journal, "No persisted USN resume point yet.");
            }

            if (persisted.JournalId != journal.UsnJournalId)
            {
                return NeedsInitialScan(volume, journal, "USN journal id changed; reconciling.");
            }

            if (persisted.LastProcessedUsn < journal.LowestValidUsn
                || persisted.LastProcessedUsn < journal.FirstUsn)
            {
                return NeedsInitialScan(volume, journal, "Stored USN is no longer available; reconciling.");
            }

            var identityMap = await BuildIdentityMapAsync(volume, location, cancellationToken);
            var replay = ReadRecords(handle, journal.UsnJournalId, persisted.LastProcessedUsn, journal.NextUsn, cancellationToken);
            var conversion = ConvertRecords(replay.Records, identityMap, location.Path);
            if (conversion.NeedsReconciliation)
            {
                return NeedsInitialScan(volume, journal, conversion.Status);
            }

            var nextState = new ChangeJournalState(
                volume.VolumeSerial,
                volume.VolumeRoot,
                volume.FileSystem,
                journal.UsnJournalId,
                replay.NextUsn,
                DateTimeOffset.UtcNow,
                conversion.Changes.Count == 0
                    ? "USN Journal healthy; no missed changes."
                    : $"USN Journal healthy; {conversion.Changes.Count:N0} changes replayed.");

            return new UsnCatchUpResult(
                UsedJournal: true,
                NeedsReconciliation: false,
                Status: nextState.Status,
                volume.FileSystem,
                volume.VolumeSerial,
                journal.UsnJournalId,
                replay.NextUsn,
                conversion.Changes,
                nextState);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException or InvalidDataException)
        {
            _logger.LogWarning(ex, "USN catch-up failed for {Location}; falling back to reconciliation.", location.Path);
            return Fallback(location.Path, volume.FileSystem, ex.Message, volume.VolumeSerial);
        }
    }

    /// <summary>Records the current journal end after a reconciliation/full scan.</summary>
    public async Task MarkCleanAsync(string path, string status, CancellationToken cancellationToken = default)
    {
        var volume = TryGetVolume(path);
        if (volume is null || !OperatingSystem.IsWindows()
            || !volume.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            using var handle = VolumeAccess.Open(volume.VolumeRoot, out _);
            if (handle.IsInvalid)
            {
                return;
            }

            var journal = QueryJournal(handle);
            await _store.UpsertChangeJournalStateAsync(new ChangeJournalState(
                volume.VolumeSerial,
                volume.VolumeRoot,
                volume.FileSystem,
                journal.UsnJournalId,
                journal.NextUsn,
                DateTimeOffset.UtcNow,
                status), cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException or InvalidDataException)
        {
            _logger.LogDebug(ex, "Could not mark USN state clean for {Path}.", path);
        }
    }

    /// <summary>Reads filesystem and persisted journal status for diagnostics.</summary>
    public async Task<IReadOnlyList<IndexingBackendStatus>> GetStatusAsync(
        IReadOnlyList<IndexedLocation> locations,
        CancellationToken cancellationToken = default)
    {
        var states = await _store.GetChangeJournalStatesAsync(cancellationToken);
        var byVolume = states.ToDictionary(s => s.VolumeSerial, StringComparer.OrdinalIgnoreCase);
        var results = new List<IndexingBackendStatus>();

        foreach (var location in locations)
        {
            var volume = TryGetVolume(location.Path);
            if (volume is null)
            {
                results.Add(new IndexingBackendStatus(
                    location.Path,
                    "Unknown",
                    ChangeTrackingBackend.WatcherAndReconciliation,
                    "Volume unavailable; using reconciliation when it returns.",
                    null,
                    null,
                    null));
                continue;
            }

            byVolume.TryGetValue(volume.VolumeSerial, out var state);
            var isNtfs = volume.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase);
            results.Add(new IndexingBackendStatus(
                location.Path,
                volume.FileSystem,
                isNtfs && VolumeAccess.IsElevated
                    ? ChangeTrackingBackend.UsnJournal
                    : ChangeTrackingBackend.WatcherAndReconciliation,
                isNtfs
                    ? VolumeAccess.IsElevated
                        ? state?.Status ?? "USN Journal available; waiting for first reconciliation."
                        : VolumeAccess.ElevationRequiredMessage
                    : "Filesystem does not support USN; using watcher + reconciliation.",
                state?.JournalId,
                state?.LastProcessedUsn,
                state?.UpdatedUtc));
        }

        return results;
    }

    private static UsnCatchUpResult Fallback(
        string location,
        string fileSystem,
        string status,
        string volumeSerial = "") =>
        new(
            UsedJournal: false,
            NeedsReconciliation: true,
            Status: status,
            fileSystem,
            volumeSerial,
            JournalId: null,
            LastProcessedUsn: null,
            Changes: [],
            NextState: null);

    private static UsnCatchUpResult NeedsInitialScan(VolumeInfo volume, UsnJournalData journal, string status) =>
        new(
            UsedJournal: false,
            NeedsReconciliation: true,
            Status: status,
            volume.FileSystem,
            volume.VolumeSerial,
            journal.UsnJournalId,
            journal.NextUsn,
            Changes: [],
            NextState: null);

    private async Task<IdentityMap> BuildIdentityMapAsync(
        VolumeInfo volume,
        IndexedLocation location,
        CancellationToken cancellationToken)
    {
        var indexed = await _store.GetIdentityMapAsync(volume.VolumeSerial, cancellationToken);
        var entries = indexed.ToDictionary(e => e.FileIdentity, StringComparer.OrdinalIgnoreCase);
        var directories = indexed
            .Where(e => e.IsDirectory)
            .ToDictionary(e => e.FileIdentity, e => e.Path, StringComparer.OrdinalIgnoreCase);

        // The index only knows directories it has crawled. A change under a folder NEXUS
        // has never visited would otherwise be unresolvable and force a full rescan, so
        // the master file table supplies the rest of the volume's directory tree.
        var volumeDirectories = GetDirectoryMap(volume, cancellationToken);
        foreach (var (identity, path) in volumeDirectories.DirectoriesByIdentity)
        {
            directories.TryAdd(identity, path);
        }

        if (WindowsFileIdentityReader.TryRead(location.Path, isDirectory: true) is { } rootIdentity
            && rootIdentity.VolumeSerial.Equals(volume.VolumeSerial, StringComparison.OrdinalIgnoreCase))
        {
            var root = new IndexedIdentityEntry(rootIdentity.FileIdentity, location.Path, IsDirectory: true, location.Id);
            entries[rootIdentity.FileIdentity] = root;
            directories[rootIdentity.FileIdentity] = location.Path;
        }

        return new IdentityMap(entries, directories);
    }

    /// <summary>
    /// Returns the volume's directory map, rebuilding it at most every
    /// <see cref="DirectoryMapLifetime"/>. Enumerating the master file table is fast but
    /// not free, and a catch-up pass can run for several locations on the same volume.
    /// </summary>
    private UsnDirectoryIndex GetDirectoryMap(VolumeInfo volume, CancellationToken cancellationToken)
    {
        lock (_directoryMaps)
        {
            if (_directoryMaps.TryGetValue(volume.VolumeSerial, out var cached)
                && cached.ExpiresUtc > DateTimeOffset.UtcNow)
            {
                return cached.Index;
            }
        }

        var index = _enumerator.EnumerateDirectories(volume.VolumeRoot, cancellationToken);
        if (!index.Succeeded)
        {
            _logger.LogDebug(
                "Master file table enumeration unavailable for {Volume}: {Message}",
                volume.VolumeRoot, index.Message);
        }

        lock (_directoryMaps)
        {
            _directoryMaps[volume.VolumeSerial] = (index, DateTimeOffset.UtcNow + DirectoryMapLifetime);
        }

        return index;
    }

    /// <summary>Drops cached directory maps, forcing the next catch-up to re-enumerate.</summary>
    public void InvalidateDirectoryMaps()
    {
        lock (_directoryMaps)
        {
            _directoryMaps.Clear();
        }
    }

    private static ConversionResult ConvertRecords(
        IReadOnlyList<UsnRecord> records,
        IdentityMap map,
        string indexedRoot)
    {
        var changes = new Dictionary<string, FileChange>(StringComparer.OrdinalIgnoreCase);
        var root = indexedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        foreach (var record in records)
        {
            var known = map.Entries.TryGetValue(record.FileIdentity, out var entry) ? entry : null;
            map.Directories.TryGetValue(record.ParentIdentity, out var parentPath);

            var currentPath = parentPath is null
                ? known?.Path
                : Path.Combine(parentPath, record.FileName);

            if (currentPath is not null
                && !currentPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if ((record.Reason & (ReasonFileDelete | ReasonRenameOldName)) != 0 && known is not null)
            {
                changes[known.Path] = new FileChange(known.Path, FileChangeKind.Delete, null, indexedRoot);
            }

            if ((record.Reason & ReasonRenameNewName) != 0)
            {
                if (currentPath is null)
                {
                    return new ConversionResult([], NeedsReconciliation: true,
                        "A rename target could not be resolved from indexed directory identities.");
                }

                changes[currentPath] = known is not null && !known.Path.Equals(currentPath, StringComparison.OrdinalIgnoreCase)
                    ? new FileChange(currentPath, FileChangeKind.Rename, known.Path, indexedRoot)
                    : new FileChange(currentPath, FileChangeKind.Upsert, null, indexedRoot);
                continue;
            }

            if ((record.Reason & UpsertReasons) != 0 && currentPath is not null)
            {
                changes[currentPath] = new FileChange(currentPath, FileChangeKind.Upsert, null, indexedRoot);
            }
        }

        return new ConversionResult([.. changes.Values], NeedsReconciliation: false, "USN Journal healthy.");
    }

    private static uint UpsertReasons =>
        ReasonDataOverwrite
        | ReasonDataExtend
        | ReasonDataTruncation
        | ReasonNamedDataOverwrite
        | ReasonNamedDataExtend
        | ReasonNamedDataTruncation
        | ReasonFileCreate
        | ReasonBasicInfoChange;

    private static UsnReplay ReadRecords(
        SafeFileHandle handle,
        ulong journalId,
        long startUsn,
        long targetUsn,
        CancellationToken cancellationToken)
    {
        var records = new List<UsnRecord>();
        var nextUsn = startUsn;
        var buffer = new byte[1024 * 1024];

        while (nextUsn < targetUsn)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var input = new ReadUsnJournalData
            {
                StartUsn = nextUsn,
                ReasonMask = ReasonMaskAll,
                ReturnOnlyOnClose = 0,
                Timeout = 0,
                BytesToWaitFor = 0,
                UsnJournalId = journalId,
            };

            var inputSize = Marshal.SizeOf<ReadUsnJournalData>();
            var inputBuffer = new byte[inputSize];
            var handleInput = GCHandle.Alloc(inputBuffer, GCHandleType.Pinned);
            try
            {
                Marshal.StructureToPtr(input, handleInput.AddrOfPinnedObject(), fDeleteOld: false);
            }
            finally
            {
                handleInput.Free();
            }

            if (!DeviceIoControl(
                    handle,
                    FsctlReadUsnJournal,
                    inputBuffer,
                    inputBuffer.Length,
                    buffer,
                    buffer.Length,
                    out var bytesReturned,
                    IntPtr.Zero))
            {
                var error = Marshal.GetLastWin32Error();
                if (error == 38 /* ERROR_HANDLE_EOF */)
                {
                    break;
                }

                throw new Win32Exception(error, "Could not read the NTFS USN journal.");
            }

            if (bytesReturned <= sizeof(long))
            {
                break;
            }

            nextUsn = BitConverter.ToInt64(buffer, 0);
            var offset = sizeof(long);
            while (offset < bytesReturned)
            {
                var length = BitConverter.ToInt32(buffer, offset);
                if (length <= 0 || offset + length > bytesReturned)
                {
                    throw new InvalidDataException("The USN journal returned a malformed record.");
                }

                records.Add(ParseRecord(buffer, offset));
                offset += length;
            }
        }

        return new UsnReplay(records, Math.Max(nextUsn, targetUsn));
    }

    private static UsnRecord ParseRecord(byte[] buffer, int offset)
    {
        var recordLength = BitConverter.ToInt32(buffer, offset);
        var fileReference = BitConverter.ToUInt64(buffer, offset + 8);
        var parentReference = BitConverter.ToUInt64(buffer, offset + 16);
        var reason = BitConverter.ToUInt32(buffer, offset + 40);
        var attributes = BitConverter.ToUInt32(buffer, offset + 52);
        var nameLength = BitConverter.ToUInt16(buffer, offset + 56);
        var nameOffset = BitConverter.ToUInt16(buffer, offset + 58);
        if (nameOffset + nameLength > recordLength)
        {
            throw new InvalidDataException("The USN journal returned a malformed filename.");
        }

        var name = Encoding.Unicode.GetString(buffer, offset + nameOffset, nameLength);
        return new UsnRecord(
            fileReference.ToString("X16", CultureInfo.InvariantCulture),
            parentReference.ToString("X16", CultureInfo.InvariantCulture),
            reason,
            (attributes & FileAttributeDirectory) != 0,
            name);
    }

    private static UsnJournalData QueryJournal(SafeFileHandle handle)
    {
        var output = new byte[Marshal.SizeOf<UsnJournalData>()];
        if (!DeviceIoControl(
                handle,
                FsctlQueryUsnJournal,
                null,
                0,
                output,
                output.Length,
                out _,
                IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not query the NTFS USN journal.");
        }

        var pinned = GCHandle.Alloc(output, GCHandleType.Pinned);
        try
        {
            return Marshal.PtrToStructure<UsnJournalData>(pinned.AddrOfPinnedObject());
        }
        finally
        {
            pinned.Free();
        }
    }

    private static VolumeInfo? TryGetVolume(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(root))
            {
                return null;
            }

            var fileSystem = new StringBuilder(32);
            if (!GetVolumeInformationW(
                    root,
                    null,
                    0,
                    out var serial,
                    out _,
                    out _,
                    fileSystem,
                    fileSystem.Capacity))
            {
                return new VolumeInfo(root, "Unknown", string.Empty);
            }

            return new VolumeInfo(
                root,
                fileSystem.ToString(),
                serial.ToString("X8", CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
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

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(
        string rootPathName,
        StringBuilder? volumeNameBuffer,
        int volumeNameSize,
        out uint volumeSerialNumber,
        out uint maximumComponentLength,
        out uint fileSystemFlags,
        StringBuilder fileSystemNameBuffer,
        int fileSystemNameSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct UsnJournalData
    {
        public ulong UsnJournalId;
        public long FirstUsn;
        public long NextUsn;
        public long LowestValidUsn;
        public long MaxUsn;
        public ulong MaximumSize;
        public ulong AllocationDelta;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ReadUsnJournalData
    {
        public long StartUsn;
        public uint ReasonMask;
        public uint ReturnOnlyOnClose;
        public ulong Timeout;
        public ulong BytesToWaitFor;
        public ulong UsnJournalId;
    }

    private sealed record VolumeInfo(string VolumeRoot, string FileSystem, string VolumeSerial);

    private sealed record IdentityMap(
        IReadOnlyDictionary<string, IndexedIdentityEntry> Entries,
        IReadOnlyDictionary<string, string> Directories);

    private sealed record UsnRecord(
        string FileIdentity,
        string ParentIdentity,
        uint Reason,
        bool IsDirectory,
        string FileName);

    private sealed record ConversionResult(
        IReadOnlyList<FileChange> Changes,
        bool NeedsReconciliation,
        string Status);

    private sealed record UsnReplay(IReadOnlyList<UsnRecord> Records, long NextUsn);
}
