namespace Nexus.Platform.Windows;

using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using Microsoft.Extensions.Logging;

/// <summary>Launches files, folders and URLs through the Windows shell.</summary>
public interface IShellService
{
    /// <summary>Opens a file or folder with its default handler.</summary>
    bool OpenPath(string path);

    /// <summary>Opens Explorer with the item selected.</summary>
    bool RevealInExplorer(string path);

    /// <summary>Opens the folder containing an item.</summary>
    bool OpenContainingFolder(string path);

    /// <summary>Opens an http or https URL in the default browser.</summary>
    bool OpenUrl(string url);

    /// <summary>Shows the Windows "Open with" dialog for a file.</summary>
    bool OpenWith(string path);

    /// <summary>Opens a file or folder in the user's detected code editor.</summary>
    bool OpenInEditor(string path);

    /// <summary>The editor NEXUS will use, or null when none was detected.</summary>
    string? DetectedEditorName { get; }
}

/// <summary>
/// Windows shell integration.
///
/// Every launch goes through <see cref="ProcessStartInfo"/> with <c>UseShellExecute</c>
/// and the target passed as a separate argument value — never by building a command line
/// out of result text. A file named <c>"; del *.*"</c> is therefore just a file name.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ShellService : IShellService
{
    private readonly ILogger<ShellService> _logger;
    private readonly Lazy<EditorInfo?> _editor;

    /// <summary>Creates the service.</summary>
    public ShellService(ILogger<ShellService> logger)
    {
        _logger = logger;
        _editor = new Lazy<EditorInfo?>(DetectEditor);
    }

    /// <inheritdoc />
    public string? DetectedEditorName => _editor.Value?.Name;

    /// <inheritdoc />
    public bool OpenPath(string path)
    {
        if (!IsSafeLocalPath(path))
        {
            return false;
        }

        return Launch(new ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = true,
        });
    }

    /// <inheritdoc />
    public bool RevealInExplorer(string path)
    {
        if (!IsSafeLocalPath(path))
        {
            return false;
        }

        // explorer.exe is invoked with an argument list, so the path cannot be
        // reinterpreted as additional switches.
        var info = new ProcessStartInfo
        {
            FileName = "explorer.exe",
            UseShellExecute = true,
        };

        if (Directory.Exists(path))
        {
            info.ArgumentList.Add(path);
        }
        else
        {
            info.ArgumentList.Add("/select,");
            info.ArgumentList.Add(path);
        }

        return Launch(info);
    }

    /// <inheritdoc />
    public bool OpenContainingFolder(string path)
    {
        var folder = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        return folder is not null && OpenPath(folder);
    }

    /// <inheritdoc />
    public bool OpenUrl(string url)
    {
        // Only http and https are ever launched. Without this check a provider could
        // return a file:// or a custom-scheme URL and turn a click into code execution.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            _logger.LogWarning("Refused to open a URL that is not http or https.");
            return false;
        }

        return Launch(new ProcessStartInfo
        {
            FileName = uri.AbsoluteUri,
            UseShellExecute = true,
        });
    }

    /// <inheritdoc />
    public bool OpenWith(string path)
    {
        if (!IsSafeLocalPath(path) || Directory.Exists(path))
        {
            return false;
        }

        var info = new ProcessStartInfo
        {
            FileName = "rundll32.exe",
            UseShellExecute = true,
        };
        info.ArgumentList.Add("shell32.dll,OpenAs_RunDLL");
        info.ArgumentList.Add(path);

        return Launch(info);
    }

    /// <inheritdoc />
    public bool OpenInEditor(string path)
    {
        if (!IsSafeLocalPath(path))
        {
            return false;
        }

        if (_editor.Value is not { } editor)
        {
            // No editor installed: opening with the default handler is the useful
            // fallback, not an error dialog.
            return OpenPath(path);
        }

        var info = new ProcessStartInfo
        {
            FileName = editor.ExecutablePath,
            UseShellExecute = false,
        };

        foreach (var argument in editor.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        info.ArgumentList.Add(path);
        return Launch(info) || OpenPath(path);
    }

    /// <summary>
    /// Rejects anything that is not an existing, fully-qualified local path. Index rows
    /// are treated as untrusted: they may be stale, or may have arrived from a provider.
    /// </summary>
    private bool IsSafeLocalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var full = Path.GetFullPath(path);
            if (!Path.IsPathFullyQualified(full))
            {
                return false;
            }

            if (!File.Exists(full) && !Directory.Exists(full))
            {
                _logger.LogInformation("Refused to open a path that no longer exists.");
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            _logger.LogWarning(ex, "Refused to open a malformed path.");
            return false;
        }
    }

    private bool Launch(ProcessStartInfo info)
    {
        try
        {
            using var process = Process.Start(info);
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
                                       or ObjectDisposedException or FileNotFoundException)
        {
            _logger.LogWarning(ex, "Shell launch failed for {Target}.", info.FileName);
            return false;
        }
    }

    /// <summary>An editor NEXUS knows how to launch.</summary>
    private sealed record EditorInfo(string Name, string ExecutablePath, IReadOnlyList<string> Arguments);

    /// <summary>
    /// Finds an installed code editor, preferring the ones a developer is most likely to
    /// want. Detection is by well-known install paths and PATH lookup; nothing is
    /// downloaded or executed to probe.
    /// </summary>
    private EditorInfo? DetectEditor()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        var candidates = new (string Name, string Path, string[] Args)[]
        {
            ("Visual Studio Code", Path.Combine(localAppData, @"Programs\Microsoft VS Code\Code.exe"), []),
            ("Visual Studio Code", Path.Combine(programFiles, @"Microsoft VS Code\Code.exe"), []),
            ("VS Code Insiders", Path.Combine(localAppData, @"Programs\Microsoft VS Code Insiders\Code - Insiders.exe"), []),
            ("Cursor", Path.Combine(localAppData, @"Programs\cursor\Cursor.exe"), []),
            ("Notepad++", Path.Combine(programFiles, @"Notepad++\notepad++.exe"), []),
            ("Sublime Text", Path.Combine(programFiles, @"Sublime Text\sublime_text.exe"), []),
        };

        foreach (var (name, path, args) in candidates)
        {
            try
            {
                if (File.Exists(path))
                {
                    _logger.LogInformation("Using {Editor} for code results.", name);
                    return new EditorInfo(name, path, args);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Probing must never throw; try the next candidate.
            }
        }

        foreach (var (name, command) in new[] { ("Visual Studio Code", "code.cmd"), ("Visual Studio Code", "code") })
        {
            var resolved = FindOnPath(command);
            if (resolved is not null)
            {
                return new EditorInfo(name, resolved, []);
            }
        }

        return null;
    }

    private static string? FindOnPath(string executable)
    {
        try
        {
            var pathVariable = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(pathVariable))
            {
                return null;
            }

            foreach (var directory in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(directory.Trim('"'), executable);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }
}
