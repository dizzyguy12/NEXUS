namespace Nexus.Indexing;

using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

/// <summary>Stable Windows file identity when the filesystem exposes one.</summary>
/// <param name="VolumeSerial">Volume serial number.</param>
/// <param name="FileIdentity">File index on that volume.</param>
public sealed record WindowsFileIdentity(string VolumeSerial, string FileIdentity);

/// <summary>
/// Reads Windows file IDs through the local filesystem API. Unsupported filesystems,
/// disconnected volumes and access failures return null so the crawler falls back to
/// timestamp/size fingerprints.
/// </summary>
internal static class WindowsFileIdentityReader
{
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint ShareRead = 0x00000001;
    private const uint ShareWrite = 0x00000002;
    private const uint ShareDelete = 0x00000004;

    public static WindowsFileIdentity? TryRead(string path, bool isDirectory)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var flags = isDirectory ? FileFlagBackupSemantics : FileAttributeNormal;
        using var handle = CreateFileW(
            path,
            desiredAccess: 0,
            shareMode: ShareRead | ShareWrite | ShareDelete,
            securityAttributes: IntPtr.Zero,
            creationDisposition: OpenExisting,
            flagsAndAttributes: flags,
            templateFile: IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return null;
        }

        try
        {
            if (!GetFileInformationByHandle(handle, out var info))
            {
                return null;
            }

            var identity = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
            return new WindowsFileIdentity(
                info.VolumeSerialNumber.ToString("X8", CultureInfo.InvariantCulture),
                identity.ToString("X16", CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle file,
        out ByHandleFileInformation fileInformation);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public FileTime CreationTime;
        public FileTime LastAccessTime;
        public FileTime LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;
    }
}
