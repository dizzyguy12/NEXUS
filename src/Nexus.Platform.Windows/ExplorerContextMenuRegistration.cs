namespace Nexus.Platform.Windows;

using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

/// <summary>Registers NEXUS actions in the Windows Explorer context menu.</summary>
public interface IExplorerContextMenuRegistration
{
    /// <summary>True when the current user's Explorer menu points at this executable.</summary>
    bool IsRegistered(string executablePath);

    /// <summary>Creates or updates the per-user Explorer context-menu entries.</summary>
    bool Register(string executablePath);

    /// <summary>Removes NEXUS Explorer context-menu entries for the current user.</summary>
    bool Unregister();
}

/// <summary>
/// Per-user Explorer shell registration. These HKCU Software\Classes keys are supported
/// by Windows 10 and Windows 11, avoid elevation, and are removed cleanly on uninstall.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ExplorerContextMenuRegistration : IExplorerContextMenuRegistration
{
    private const string FolderKey = @"Software\Classes\Directory\shell\NEXUS.SearchWithNexus";
    private const string FolderBackgroundKey = @"Software\Classes\Directory\Background\shell\NEXUS.SearchWithNexus";
    private const string FileOpenKey = @"Software\Classes\*\shell\NEXUS.OpenInNexus";
    private const string FileRelatedKey = @"Software\Classes\*\shell\NEXUS.FindRelated";

    private readonly ILogger<ExplorerContextMenuRegistration> _logger;

    /// <summary>Creates the service.</summary>
    public ExplorerContextMenuRegistration(ILogger<ExplorerContextMenuRegistration> logger) => _logger = logger;

    /// <inheritdoc />
    public bool IsRegistered(string executablePath)
    {
        if (!TryNormalizeExecutable(executablePath, out var exe))
        {
            return false;
        }

        try
        {
            return CommandEquals(FolderKey, exe, "--search-path", "%1")
                   && CommandEquals(FolderBackgroundKey, exe, "--search-path", "%V")
                   && CommandEquals(FileOpenKey, exe, "--open-file", "%1")
                   && CommandEquals(FileRelatedKey, exe, "--find-related", "%1");
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            _logger.LogDebug(ex, "Could not read Explorer context-menu registration.");
            return false;
        }
    }

    /// <inheritdoc />
    public bool Register(string executablePath)
    {
        if (!TryNormalizeExecutable(executablePath, out var exe))
        {
            _logger.LogWarning("Explorer registration failed because the executable path is invalid.");
            return false;
        }

        try
        {
            WriteEntry(FolderKey, "Search with NEXUS", exe, "--search-path", "%1");
            WriteEntry(FolderBackgroundKey, "Search with NEXUS", exe, "--search-path", "%V");
            WriteEntry(FileOpenKey, "Open in NEXUS", exe, "--open-file", "%1");
            WriteEntry(FileRelatedKey, "Find Related", exe, "--find-related", "%1");
            _logger.LogInformation("Explorer context-menu entries registered for {Executable}.", exe);
            return true;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            _logger.LogWarning(ex, "Explorer context-menu registration failed.");
            return false;
        }
    }

    /// <inheritdoc />
    public bool Unregister()
    {
        try
        {
            DeleteTree(FolderKey);
            DeleteTree(FolderBackgroundKey);
            DeleteTree(FileOpenKey);
            DeleteTree(FileRelatedKey);
            _logger.LogInformation("Explorer context-menu entries removed.");
            return true;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            _logger.LogWarning(ex, "Explorer context-menu entries could not be removed.");
            return false;
        }
    }

    private static bool TryNormalizeExecutable(string executablePath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return false;
        }

        try
        {
            fullPath = Path.GetFullPath(executablePath);
            return Path.IsPathFullyQualified(fullPath)
                   && Path.GetExtension(fullPath).Equals(".exe", StringComparison.OrdinalIgnoreCase)
                   && File.Exists(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool CommandEquals(string keyPath, string exe, string switchName, string placeholder)
    {
        using var commandKey = Registry.CurrentUser.OpenSubKey(keyPath + @"\command", writable: false);
        var expected = BuildCommand(exe, switchName, placeholder);
        return commandKey?.GetValue(null) is string actual
               && string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }

    private static void WriteEntry(string keyPath, string label, string exe, string switchName, string placeholder)
    {
        using var key = Registry.CurrentUser.CreateSubKey(keyPath, writable: true)
            ?? throw new IOException("Registry key could not be created: " + keyPath);
        key.SetValue(null, label, RegistryValueKind.String);
        key.SetValue("MUIVerb", label, RegistryValueKind.String);
        key.SetValue("Icon", exe, RegistryValueKind.String);

        using var command = Registry.CurrentUser.CreateSubKey(keyPath + @"\command", writable: true)
            ?? throw new IOException("Registry command key could not be created: " + keyPath);
        command.SetValue(null, BuildCommand(exe, switchName, placeholder), RegistryValueKind.String);
    }

    private static string BuildCommand(string exe, string switchName, string placeholder) =>
        $"\"{exe}\" {switchName} \"{placeholder}\"";

    private static void DeleteTree(string keyPath)
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false);
        }
        catch (ArgumentException)
        {
            // Older frameworks may still throw for a missing subkey.
        }
    }
}
