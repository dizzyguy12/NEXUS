namespace Nexus.Core.Projects;

/// <summary>Kinds of project root NEXUS recognizes during indexing.</summary>
public enum ProjectKind
{
    /// <summary>Unclassified project root.</summary>
    Unknown = 0,

    /// <summary>Unreal Engine project (<c>.uproject</c>).</summary>
    Unreal,

    /// <summary>Unity project (<c>ProjectSettings/ProjectVersion.txt</c> plus <c>Assets</c>).</summary>
    Unity,

    /// <summary>Godot project (<c>project.godot</c>).</summary>
    Godot,

    /// <summary>Folder of Blender scenes.</summary>
    Blender,

    /// <summary>Visual Studio solution (<c>.sln</c>).</summary>
    VisualStudio,

    /// <summary>.NET project without a solution (<c>.csproj</c>, <c>.fsproj</c>, <c>.vbproj</c>).</summary>
    DotNet,

    /// <summary>C or C++ build root (<c>CMakeLists.txt</c>, <c>.vcxproj</c>).</summary>
    Cpp,

    /// <summary>Python project (<c>pyproject.toml</c>, <c>setup.py</c>, <c>requirements.txt</c>).</summary>
    Python,

    /// <summary>Node project (<c>package.json</c>).</summary>
    Node,

    /// <summary>Rust project (<c>Cargo.toml</c>).</summary>
    Rust,

    /// <summary>Go module (<c>go.mod</c>).</summary>
    Go,

    /// <summary>Git repository root (<c>.git</c>) with no more specific marker.</summary>
    Git,
}

/// <summary>A project root discovered inside an indexed location.</summary>
public sealed class DetectedProject
{
    /// <summary>Row identifier.</summary>
    public long Id { get; set; }

    /// <summary>Project name, taken from the marker file where possible, else the folder name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Absolute path of the project root.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Detected kind.</summary>
    public ProjectKind Kind { get; set; } = ProjectKind.Unknown;

    /// <summary>
    /// Path of the file that identified this project: the <c>.uproject</c>, <c>.sln</c>,
    /// <c>package.json</c> and so on. Used as the primary launch target.
    /// </summary>
    public string? MarkerPath { get; set; }

    /// <summary>Most recent write time observed anywhere under the project root.</summary>
    public DateTimeOffset ModifiedUtc { get; set; }

    /// <summary>When this project was last confirmed to exist.</summary>
    public DateTimeOffset DetectedUtc { get; set; }

    /// <summary>Number of indexed entries beneath the project root.</summary>
    public long FileCount { get; set; }

    /// <summary>True when a <c>.git</c> directory exists at the root.</summary>
    public bool HasGit { get; set; }

    /// <summary>Current git branch when it could be read cheaply from <c>.git/HEAD</c>.</summary>
    public string? GitBranch { get; set; }

    /// <summary>True when the user pinned this project.</summary>
    public bool IsFavorite { get; set; }

    /// <summary>Display label for <see cref="Kind"/>.</summary>
    public string KindLabel => ProjectKinds.Label(Kind);
}

/// <summary>Display helpers for <see cref="ProjectKind"/>.</summary>
public static class ProjectKinds
{
    /// <summary>Human label used in the UI and in the <c>project:</c> operator.</summary>
    public static string Label(ProjectKind kind) => kind switch
    {
        ProjectKind.Unreal => "Unreal",
        ProjectKind.Unity => "Unity",
        ProjectKind.Godot => "Godot",
        ProjectKind.Blender => "Blender",
        ProjectKind.VisualStudio => "Visual Studio",
        ProjectKind.DotNet => ".NET",
        ProjectKind.Cpp => "C++",
        ProjectKind.Python => "Python",
        ProjectKind.Node => "Node",
        ProjectKind.Rust => "Rust",
        ProjectKind.Go => "Go",
        ProjectKind.Git => "Git",
        _ => "Project",
    };

    /// <summary>Resolves a user-typed <c>project:</c> token onto a kind, when it names one.</summary>
    public static ProjectKind? Resolve(string token) => token?.Trim().ToLowerInvariant() switch
    {
        "unreal" or "ue" or "ue5" or "ue4" or "uproject" => ProjectKind.Unreal,
        "unity" => ProjectKind.Unity,
        "godot" => ProjectKind.Godot,
        "blender" or "blend" => ProjectKind.Blender,
        "vs" or "visualstudio" or "visual-studio" or "sln" => ProjectKind.VisualStudio,
        "dotnet" or "csharp" or "c#" or "net" => ProjectKind.DotNet,
        "cpp" or "c++" or "cmake" => ProjectKind.Cpp,
        "python" or "py" => ProjectKind.Python,
        "node" or "npm" or "js" => ProjectKind.Node,
        "rust" or "cargo" => ProjectKind.Rust,
        "go" or "golang" => ProjectKind.Go,
        "git" or "repo" => ProjectKind.Git,
        _ => null,
    };
}
