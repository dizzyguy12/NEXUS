namespace Nexus.Platform.Windows;

using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

/// <summary>Controls whether NEXUS starts with Windows.</summary>
public interface IStartupRegistration
{
    /// <summary>True when NEXUS is currently registered to run at sign-in.</summary>
    bool IsEnabled { get; }

    /// <summary>Registers or unregisters NEXUS. Returns false when the registry rejected the change.</summary>
    bool SetEnabled(bool enabled, bool startMinimized);
}

/// <summary>
/// Registers NEXUS under the per-user Run key. Per-user rather than machine-wide so the
/// change never needs administrator rights, and so it only affects the user who asked
/// for it.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class StartupRegistration : IStartupRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "NEXUS";

    private readonly ILogger<StartupRegistration> _logger;

    /// <summary>Creates the registration service.</summary>
    public StartupRegistration(ILogger<StartupRegistration> logger) => _logger = logger;

    /// <inheritdoc />
    public bool IsEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
                return key?.GetValue(ValueName) is string value && value.Length > 0;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                _logger.LogDebug(ex, "Could not read the startup registration.");
                return false;
            }
        }
    }

    /// <inheritdoc />
    public bool SetEnabled(bool enabled, bool startMinimized)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);

            if (key is null)
            {
                return false;
            }

            if (!enabled)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                _logger.LogInformation("NEXUS will no longer start with Windows.");
                return true;
            }

            var executable = Environment.ProcessPath;
            if (string.IsNullOrEmpty(executable) || !File.Exists(executable))
            {
                _logger.LogWarning("Could not determine the NEXUS executable path for startup registration.");
                return false;
            }

            // The path is quoted so a Program Files installation with spaces cannot be
            // parsed as several arguments.
            var command = $"\"{executable}\"" + (startMinimized ? " --minimized" : string.Empty);
            key.SetValue(ValueName, command, RegistryValueKind.String);
            _logger.LogInformation("NEXUS will start with Windows.");
            return true;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            _logger.LogWarning(ex, "Could not update the startup registration.");
            return false;
        }
    }
}
