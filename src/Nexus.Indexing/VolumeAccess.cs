namespace Nexus.Indexing;

using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

/// <summary>
/// Opens raw NTFS volume handles for the change journal and master file table.
///
/// Windows only grants the access these control codes need to an elevated process. That
/// is a fact about the platform, not a NEXUS limitation, so the failure is classified
/// here once and reported everywhere as something the user can act on rather than as an
/// opaque Win32 error.
/// </summary>
internal static class VolumeAccess
{
    private const uint GenericRead = 0x80000000;
    private const uint ShareRead = 0x00000001;
    private const uint ShareWrite = 0x00000002;
    private const uint ShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const int ErrorAccessDenied = 5;

    /// <summary>True when the current process can read raw volume data.</summary>
    public static bool IsElevated
    {
        get
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
            {
                return false;
            }
        }
    }

    /// <summary>The message shown when the journal cannot be read.</summary>
    public const string ElevationRequiredMessage =
        "Reading the NTFS change journal needs NEXUS to run as administrator. "
        + "Indexing is using folder watching and periodic reconciliation instead.";

    /// <summary>Opens a volume for raw reads. Check <c>IsInvalid</c> on the result.</summary>
    public static SafeFileHandle Open(string volumeRoot, out string failureReason)
    {
        var root = volumeRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var volumePath = @"\\.\" + root.TrimEnd(':') + ":";

        var handle = CreateFileW(
            volumePath,
            GenericRead,
            ShareRead | ShareWrite | ShareDelete,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (!handle.IsInvalid)
        {
            failureReason = string.Empty;
            return handle;
        }

        var error = Marshal.GetLastWin32Error();
        failureReason = error == ErrorAccessDenied
            ? ElevationRequiredMessage
            : $"Windows refused access to {volumePath} (error {error}).";
        return handle;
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
}
