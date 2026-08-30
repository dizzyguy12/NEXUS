namespace Nexus.Indexing;

using Nexus.Core.Projects;

/// <summary>A project root recognized in a directory, before it is written to the index.</summary>
/// <param name="Kind">Detected project kind.</param>
/// <param name="Name">Project name derived from the marker or the folder.</param>
/// <param name="MarkerPath">Path of the file that identified the project.</param>
/// <param name="Priority">Higher wins when several markers sit in one directory.</param>
public sealed record ProjectSignal(ProjectKind Kind, string Name, string? MarkerPath, int Priority);

/// <summary>
/// Recognizes project roots from the files present in a directory. Detection is purely
/// structural — marker files and folder shapes — so it works offline and costs one pass
/// over a directory listing the crawler has already performed.
/// </summary>
public static class ProjectDetector
{
    /// <summary>
    /// Examines one directory's own entries and returns the strongest project signal, or
    /// null when the directory is not a project root.
    /// </summary>
    /// <param name="directoryPath">Absolute path of the directory.</param>
    /// <param name="fileNames">Names of files directly inside it.</param>
    /// <param name="subdirectoryNames">Names of directories directly inside it.</param>
    public static ProjectSignal? Detect(
        string directoryPath,
        IReadOnlyCollection<string> fileNames,
        IReadOnlyCollection<string> subdirectoryNames)
    {
        ArgumentNullException.ThrowIfNull(fileNames);
        ArgumentNullException.ThrowIfNull(subdirectoryNames);

        var folderName = GetFolderName(directoryPath);
        var signals = new List<ProjectSignal>();

        // Engine projects have the most specific structure and the highest priority: a
        // Unity project also contains .cs files, but it is a Unity project.
        var uproject = FindByExtension(fileNames, ".uproject");
        if (uproject is not null)
        {
            signals.Add(new ProjectSignal(
                ProjectKind.Unreal,
                Path.GetFileNameWithoutExtension(uproject),
                Combine(directoryPath, uproject),
                100));
        }

        if (Has(subdirectoryNames, "Assets") && Has(subdirectoryNames, "ProjectSettings"))
        {
            signals.Add(new ProjectSignal(ProjectKind.Unity, folderName, null, 95));
        }

        if (Has(fileNames, "project.godot"))
        {
            signals.Add(new ProjectSignal(ProjectKind.Godot, folderName, Combine(directoryPath, "project.godot"), 95));
        }

        var solution = FindByExtension(fileNames, ".sln") ?? FindByExtension(fileNames, ".slnx");
        if (solution is not null)
        {
            signals.Add(new ProjectSignal(
                ProjectKind.VisualStudio,
                Path.GetFileNameWithoutExtension(solution),
                Combine(directoryPath, solution),
                90));
        }

        if (Has(fileNames, "Cargo.toml") || Has(fileNames, "Cargo.lock"))
        {
            var marker = Has(fileNames, "Cargo.toml") ? "Cargo.toml" : "Cargo.lock";
            signals.Add(new ProjectSignal(ProjectKind.Rust, folderName, Combine(directoryPath, marker), 85));
        }

        if (Has(fileNames, "go.mod") || Has(fileNames, "go.work"))
        {
            var marker = Has(fileNames, "go.mod") ? "go.mod" : "go.work";
            signals.Add(new ProjectSignal(ProjectKind.Go, folderName, Combine(directoryPath, marker), 85));
        }

        if (Has(fileNames, "package.json")
            || Has(fileNames, "pnpm-workspace.yaml")
            || Has(fileNames, "yarn.lock")
            || Has(fileNames, "package-lock.json")
            || Has(fileNames, "bun.lockb")
            || Has(fileNames, "bun.lock"))
        {
            var marker = new[] { "package.json", "pnpm-workspace.yaml", "yarn.lock", "package-lock.json", "bun.lockb", "bun.lock" }
                .FirstOrDefault(m => Has(fileNames, m));
            signals.Add(new ProjectSignal(ProjectKind.Node, folderName, Combine(directoryPath, marker), 80));
        }

        if (Has(fileNames, "pyproject.toml") || Has(fileNames, "setup.py")
            || Has(fileNames, "requirements.txt") || Has(fileNames, "Pipfile")
            || Has(fileNames, "poetry.lock") || Has(fileNames, "uv.lock")
            || Has(fileNames, "setup.cfg") || Has(fileNames, "tox.ini"))
        {
            var marker = new[] { "pyproject.toml", "setup.py", "requirements.txt", "Pipfile", "poetry.lock", "uv.lock", "setup.cfg", "tox.ini" }
                .FirstOrDefault(m => Has(fileNames, m));
            signals.Add(new ProjectSignal(ProjectKind.Python, folderName, Combine(directoryPath, marker), 78));
        }

        var dotnetProject = FindByExtension(fileNames, ".csproj")
            ?? FindByExtension(fileNames, ".fsproj")
            ?? FindByExtension(fileNames, ".vbproj");
        if (dotnetProject is not null)
        {
            signals.Add(new ProjectSignal(
                ProjectKind.DotNet,
                Path.GetFileNameWithoutExtension(dotnetProject),
                Combine(directoryPath, dotnetProject),
                75));
        }

        var cppProject = FindByExtension(fileNames, ".vcxproj");
        if (cppProject is not null
            || Has(fileNames, "CMakeLists.txt")
            || Has(fileNames, "Makefile")
            || Has(fileNames, "meson.build")
            || Has(fileNames, "premake5.lua"))
        {
            var marker = cppProject
                ?? new[] { "CMakeLists.txt", "Makefile", "meson.build", "premake5.lua" }
                    .First(m => Has(fileNames, m));
            signals.Add(new ProjectSignal(
                ProjectKind.Cpp,
                cppProject is not null ? Path.GetFileNameWithoutExtension(cppProject) : folderName,
                Combine(directoryPath, marker),
                72));
        }

        // A folder of .blend files is a Blender working directory even without a
        // project file, which Blender does not have.
        var blend = FindByExtension(fileNames, ".blend");
        if (blend is not null)
        {
            signals.Add(new ProjectSignal(ProjectKind.Blender, folderName, Combine(directoryPath, blend), 60));
        }

        // A bare repository root is the weakest signal: it only applies when nothing
        // more specific was found.
        if (Has(subdirectoryNames, ".git") || Has(fileNames, ".git"))
        {
            signals.Add(new ProjectSignal(ProjectKind.Git, folderName, null, 10));
        }

        return signals.Count == 0
            ? null
            : signals.OrderByDescending(s => s.Priority).First();
    }

    /// <summary>
    /// Reads the current branch from <c>.git/HEAD</c>. This is a single small text read
    /// rather than a git library dependency, and returns null whenever anything is unusual.
    /// </summary>
    public static string? TryReadGitBranch(string projectPath)
    {
        try
        {
            var head = Path.Combine(projectPath, ".git", "HEAD");
            if (!File.Exists(head))
            {
                return null;
            }

            var content = File.ReadAllText(head).Trim();
            const string prefix = "ref: refs/heads/";
            if (content.StartsWith(prefix, StringComparison.Ordinal))
            {
                return content[prefix.Length..].Trim();
            }

            // Detached HEAD: show a short commit id rather than nothing.
            return content.Length >= 7 ? content[..7] : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>True when a directory contains a git repository root.</summary>
    public static bool HasGitRepository(string projectPath)
    {
        try
        {
            return Directory.Exists(Path.Combine(projectPath, ".git"))
                || File.Exists(Path.Combine(projectPath, ".git"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool Has(IReadOnlyCollection<string> names, string? candidate) =>
        candidate is not null && names.Contains(candidate, StringComparer.OrdinalIgnoreCase);

    private static string? FindByExtension(IReadOnlyCollection<string> fileNames, string extension) =>
        fileNames.FirstOrDefault(n => n.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    private static string? Combine(string directory, string? fileName) =>
        fileName is null ? null : Path.Combine(directory, fileName);

    private static string GetFolderName(string directoryPath)
    {
        var trimmed = directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return name.Length == 0 ? trimmed : name;
    }
}
