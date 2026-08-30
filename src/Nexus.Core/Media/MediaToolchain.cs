namespace Nexus.Core.Media;

using System.Diagnostics;

/// <summary>Where a located FFmpeg tool came from, shown in diagnostics.</summary>
public enum MediaToolSource
{
    /// <summary>Not found anywhere NEXUS looks.</summary>
    NotFound = 0,

    /// <summary>Installed by NEXUS under the component directory.</summary>
    Managed,

    /// <summary>Explicitly configured by the user.</summary>
    Configured,

    /// <summary>Found on the system PATH.</summary>
    SystemPath,

    /// <summary>Found in a well-known installation directory.</summary>
    WellKnown,
}

/// <summary>One resolved FFmpeg tool.</summary>
/// <param name="Path">Full path to the executable, or null when it is unavailable.</param>
/// <param name="Source">How it was located.</param>
/// <param name="Version">First line of the tool's version banner, when it could be read.</param>
public sealed record MediaToolInfo(string? Path, MediaToolSource Source, string? Version)
{
    /// <summary>True when the tool can be invoked.</summary>
    public bool IsAvailable => Path is { Length: > 0 };

    /// <summary>An unavailable tool.</summary>
    public static MediaToolInfo Missing { get; } = new(null, MediaToolSource.NotFound, null);
}

/// <summary>
/// Locates the FFmpeg toolchain NEXUS uses for media metadata, audio normalization and
/// video frame extraction.
///
/// FFmpeg is optional: everything that uses it degrades to a clearly reported
/// "unavailable" state rather than failing. Lookup is cached because it happens on
/// indexing hot paths, and <see cref="Invalidate"/> is called after an install so a
/// newly downloaded toolchain is picked up without restarting NEXUS.
/// </summary>
public static class MediaToolchain
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, MediaToolInfo> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Optional user-configured directory containing ffmpeg.exe and ffprobe.exe.</summary>
    public static string? ConfiguredDirectory { get; set; }

    /// <summary>Directory NEXUS installs its managed FFmpeg build into.</summary>
    public static string ManagedDirectory => Path.Combine(NexusPaths.ComponentDirectory, "ffmpeg");

    /// <summary>Resolves ffmpeg.exe.</summary>
    public static MediaToolInfo Ffmpeg => Resolve("ffmpeg");

    /// <summary>Resolves ffprobe.exe.</summary>
    public static MediaToolInfo Ffprobe => Resolve("ffprobe");

    /// <summary>True when both tools are present.</summary>
    public static bool IsAvailable => Ffmpeg.IsAvailable && Ffprobe.IsAvailable;

    /// <summary>Drops cached lookups so a freshly installed toolchain is discovered.</summary>
    public static void Invalidate()
    {
        lock (Gate)
        {
            Cache.Clear();
        }
    }

    /// <summary>Resolves one tool by base name, without the executable extension.</summary>
    public static MediaToolInfo Resolve(string toolName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);

        lock (Gate)
        {
            if (Cache.TryGetValue(toolName, out var cached))
            {
                return cached;
            }
        }

        var resolved = Locate(toolName);

        lock (Gate)
        {
            Cache[toolName] = resolved;
        }

        return resolved;
    }

    private static MediaToolInfo Locate(string toolName)
    {
        var fileName = OperatingSystem.IsWindows() ? toolName + ".exe" : toolName;

        foreach (var (directory, source) in CandidateDirectories())
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            string candidate;
            try
            {
                candidate = Path.Combine(directory.Trim(), fileName);
            }
            catch (ArgumentException)
            {
                // A malformed PATH entry is skipped rather than aborting the search.
                continue;
            }

            if (File.Exists(candidate))
            {
                return new MediaToolInfo(candidate, source, ReadVersion(candidate));
            }
        }

        return MediaToolInfo.Missing;
    }

    private static IEnumerable<(string Directory, MediaToolSource Source)> CandidateDirectories()
    {
        // A NEXUS-managed build wins, so an install the user asked for is always the one
        // that runs, even when an older FFmpeg happens to be on PATH.
        yield return (ManagedDirectory, MediaToolSource.Managed);

        if (ConfiguredDirectory is { Length: > 0 } configured)
        {
            yield return (Environment.ExpandEnvironmentVariables(configured), MediaToolSource.Configured);
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            yield return (entry, MediaToolSource.SystemPath);
        }

        foreach (var folder in new[]
        {
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.LocalApplicationData,
        })
        {
            var root = Environment.GetFolderPath(folder);
            if (root.Length > 0)
            {
                yield return (Path.Combine(root, "ffmpeg", "bin"), MediaToolSource.WellKnown);
            }
        }
    }

    private static string? ReadVersion(string executable)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                ArgumentList = { "-version" },
            });

            if (process is null)
            {
                return null;
            }

            var banner = process.StandardOutput.ReadLine();
            if (!process.WaitForExit(5_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // The process exited between the check and the kill.
                }

                return null;
            }

            return string.IsNullOrWhiteSpace(banner) ? null : banner.Trim();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
