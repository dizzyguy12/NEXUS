namespace Nexus.App.Services;

using System.IO;

/// <summary>Supported command-line activations from Explorer or a second launch.</summary>
public enum StartupCommandKind
{
    /// <summary>Show the main window only.</summary>
    Activate = 0,

    /// <summary>Open Search scoped to a directory.</summary>
    SearchPath,

    /// <summary>Open Search focused on one file path.</summary>
    OpenFile,

    /// <summary>Open Search focused on one file so deterministic related items are shown.</summary>
    FindRelated,
}

/// <summary>Parsed and validated startup command.</summary>
public sealed record StartupCommand(StartupCommandKind Kind, string? Path)
{
    /// <summary>Parses supported NEXUS command-line switches, ignoring unrelated switches.</summary>
    public static StartupCommand Parse(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var value = args[i];
            if (string.Equals(value, "--search-path", StringComparison.OrdinalIgnoreCase)
                && TryReadPath(args, i, mustBeDirectory: true, out var searchPath))
            {
                return new StartupCommand(StartupCommandKind.SearchPath, searchPath);
            }

            if (string.Equals(value, "--open-file", StringComparison.OrdinalIgnoreCase)
                && TryReadPath(args, i, mustBeDirectory: false, out var openFile))
            {
                return new StartupCommand(StartupCommandKind.OpenFile, openFile);
            }

            if (string.Equals(value, "--find-related", StringComparison.OrdinalIgnoreCase)
                && TryReadPath(args, i, mustBeDirectory: false, out var relatedFile))
            {
                return new StartupCommand(StartupCommandKind.FindRelated, relatedFile);
            }
        }

        return new StartupCommand(StartupCommandKind.Activate, null);
    }

    private static bool TryReadPath(string[] args, int switchIndex, bool mustBeDirectory, out string fullPath)
    {
        fullPath = string.Empty;
        if (switchIndex + 1 >= args.Length || string.IsNullOrWhiteSpace(args[switchIndex + 1]))
        {
            return false;
        }

        try
        {
            fullPath = System.IO.Path.GetFullPath(args[switchIndex + 1]);
            if (!System.IO.Path.IsPathFullyQualified(fullPath))
            {
                return false;
            }

            return mustBeDirectory ? Directory.Exists(fullPath) : File.Exists(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            fullPath = string.Empty;
            return false;
        }
    }
}
