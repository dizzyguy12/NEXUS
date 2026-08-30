namespace Nexus.Core.Model;

/// <summary>
/// Maps file extensions onto <see cref="ResultKind"/> and decides which formats carry
/// extractable text. Shared by the indexer, the local provider and the query parser so
/// that <c>type:video</c> means exactly the same thing everywhere.
/// </summary>
public static class FileKindMap
{
    private static readonly Dictionary<string, ResultKind> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        // Documents
        ["txt"] = ResultKind.Document, ["md"] = ResultKind.Document, ["markdown"] = ResultKind.Document,
        ["rtf"] = ResultKind.Document, ["pdf"] = ResultKind.Document, ["doc"] = ResultKind.Document,
        ["docx"] = ResultKind.Document, ["odt"] = ResultKind.Document, ["pages"] = ResultKind.Document,
        ["epub"] = ResultKind.Document, ["tex"] = ResultKind.Document, ["log"] = ResultKind.Document,
        ["pptx"] = ResultKind.Document, ["ppt"] = ResultKind.Document, ["odp"] = ResultKind.Document,

        // Structured data
        ["csv"] = ResultKind.Data, ["tsv"] = ResultKind.Data, ["json"] = ResultKind.Data,
        ["xml"] = ResultKind.Data, ["yaml"] = ResultKind.Data, ["yml"] = ResultKind.Data,
        ["toml"] = ResultKind.Data, ["ini"] = ResultKind.Data, ["cfg"] = ResultKind.Data,
        ["conf"] = ResultKind.Data, ["xlsx"] = ResultKind.Data, ["xls"] = ResultKind.Data,
        ["ods"] = ResultKind.Data, ["db"] = ResultKind.Data, ["sqlite"] = ResultKind.Data,
        ["sqlite3"] = ResultKind.Data, ["parquet"] = ResultKind.Data, ["plist"] = ResultKind.Data,

        // Images
        ["png"] = ResultKind.Image, ["jpg"] = ResultKind.Image, ["jpeg"] = ResultKind.Image,
        ["gif"] = ResultKind.Image, ["bmp"] = ResultKind.Image, ["webp"] = ResultKind.Image,
        ["tif"] = ResultKind.Image, ["tiff"] = ResultKind.Image, ["svg"] = ResultKind.Image,
        ["ico"] = ResultKind.Image, ["psd"] = ResultKind.Image, ["ai"] = ResultKind.Image,
        ["heic"] = ResultKind.Image, ["avif"] = ResultKind.Image, ["tga"] = ResultKind.Image,
        ["exr"] = ResultKind.Image, ["hdr"] = ResultKind.Image, ["dds"] = ResultKind.Image,
        ["raw"] = ResultKind.Image, ["cr2"] = ResultKind.Image, ["nef"] = ResultKind.Image,
        ["kra"] = ResultKind.Image, ["xcf"] = ResultKind.Image,

        // Video
        ["mp4"] = ResultKind.Video, ["mkv"] = ResultKind.Video, ["avi"] = ResultKind.Video,
        ["mov"] = ResultKind.Video, ["wmv"] = ResultKind.Video, ["flv"] = ResultKind.Video,
        ["webm"] = ResultKind.Video, ["m4v"] = ResultKind.Video, ["mpg"] = ResultKind.Video,
        ["mpeg"] = ResultKind.Video, ["mts"] = ResultKind.Video, ["m2ts"] = ResultKind.Video,
        ["prproj"] = ResultKind.Video, ["aep"] = ResultKind.Video, ["veg"] = ResultKind.Video,

        // Audio
        ["mp3"] = ResultKind.Audio, ["wav"] = ResultKind.Audio, ["flac"] = ResultKind.Audio,
        ["aac"] = ResultKind.Audio, ["ogg"] = ResultKind.Audio, ["m4a"] = ResultKind.Audio,
        ["wma"] = ResultKind.Audio, ["opus"] = ResultKind.Audio, ["aiff"] = ResultKind.Audio,
        ["mid"] = ResultKind.Audio, ["midi"] = ResultKind.Audio, ["flp"] = ResultKind.Audio,

        // Code and markup
        ["cs"] = ResultKind.Code, ["csx"] = ResultKind.Code, ["vb"] = ResultKind.Code,
        ["cpp"] = ResultKind.Code, ["cc"] = ResultKind.Code, ["cxx"] = ResultKind.Code,
        ["c"] = ResultKind.Code, ["h"] = ResultKind.Code, ["hpp"] = ResultKind.Code,
        ["hxx"] = ResultKind.Code, ["inl"] = ResultKind.Code, ["m"] = ResultKind.Code,
        ["mm"] = ResultKind.Code, ["java"] = ResultKind.Code, ["kt"] = ResultKind.Code,
        ["kts"] = ResultKind.Code, ["swift"] = ResultKind.Code, ["go"] = ResultKind.Code,
        ["rs"] = ResultKind.Code, ["py"] = ResultKind.Code, ["pyw"] = ResultKind.Code,
        ["rb"] = ResultKind.Code, ["php"] = ResultKind.Code, ["pl"] = ResultKind.Code,
        ["lua"] = ResultKind.Code, ["r"] = ResultKind.Code, ["scala"] = ResultKind.Code,
        ["dart"] = ResultKind.Code, ["js"] = ResultKind.Code, ["jsx"] = ResultKind.Code,
        ["mjs"] = ResultKind.Code, ["cjs"] = ResultKind.Code, ["ts"] = ResultKind.Code,
        ["tsx"] = ResultKind.Code, ["html"] = ResultKind.Code, ["htm"] = ResultKind.Code,
        ["css"] = ResultKind.Code, ["scss"] = ResultKind.Code, ["sass"] = ResultKind.Code,
        ["less"] = ResultKind.Code, ["vue"] = ResultKind.Code, ["svelte"] = ResultKind.Code,
        ["sql"] = ResultKind.Code, ["sh"] = ResultKind.Code, ["bash"] = ResultKind.Code,
        ["zsh"] = ResultKind.Code, ["ps1"] = ResultKind.Code, ["psm1"] = ResultKind.Code,
        ["bat"] = ResultKind.Code, ["cmd"] = ResultKind.Code, ["asm"] = ResultKind.Code,
        ["glsl"] = ResultKind.Code, ["hlsl"] = ResultKind.Code, ["shader"] = ResultKind.Code,
        ["usf"] = ResultKind.Code, ["ush"] = ResultKind.Code, ["cginc"] = ResultKind.Code,
        ["csproj"] = ResultKind.Code, ["vcxproj"] = ResultKind.Code, ["sln"] = ResultKind.Code,
        ["gradle"] = ResultKind.Code, ["cmake"] = ResultKind.Code, ["make"] = ResultKind.Code,
        ["dockerfile"] = ResultKind.Code, ["gd"] = ResultKind.Code, ["nim"] = ResultKind.Code,
        ["ex"] = ResultKind.Code, ["exs"] = ResultKind.Code, ["clj"] = ResultKind.Code,
        ["hs"] = ResultKind.Code, ["fs"] = ResultKind.Code, ["fsx"] = ResultKind.Code,

        // Archives
        ["zip"] = ResultKind.Archive, ["rar"] = ResultKind.Archive, ["7z"] = ResultKind.Archive,
        ["tar"] = ResultKind.Archive, ["gz"] = ResultKind.Archive, ["bz2"] = ResultKind.Archive,
        ["xz"] = ResultKind.Archive, ["zst"] = ResultKind.Archive, ["cab"] = ResultKind.Archive,
        ["iso"] = ResultKind.Archive, ["pak"] = ResultKind.Archive, ["nupkg"] = ResultKind.Archive,

        // 3D, animation and DCC assets
        ["blend"] = ResultKind.Model3D, ["blend1"] = ResultKind.Model3D, ["fbx"] = ResultKind.Model3D,
        ["obj"] = ResultKind.Model3D, ["dae"] = ResultKind.Model3D, ["gltf"] = ResultKind.Model3D,
        ["glb"] = ResultKind.Model3D, ["3ds"] = ResultKind.Model3D, ["max"] = ResultKind.Model3D,
        ["ma"] = ResultKind.Model3D, ["mb"] = ResultKind.Model3D, ["c4d"] = ResultKind.Model3D,
        ["stl"] = ResultKind.Model3D, ["ply"] = ResultKind.Model3D, ["abc"] = ResultKind.Model3D,
        ["usd"] = ResultKind.Model3D, ["usda"] = ResultKind.Model3D, ["usdc"] = ResultKind.Model3D,
        ["usdz"] = ResultKind.Model3D, ["bvh"] = ResultKind.Model3D, ["anim"] = ResultKind.Model3D,
        ["uasset"] = ResultKind.Model3D, ["umap"] = ResultKind.Model3D, ["unity"] = ResultKind.Model3D,
        ["prefab"] = ResultKind.Model3D, ["ztl"] = ResultKind.Model3D, ["spp"] = ResultKind.Model3D,

        // Executables and libraries
        ["exe"] = ResultKind.Executable, ["msi"] = ResultKind.Executable, ["dll"] = ResultKind.Executable,
        ["sys"] = ResultKind.Executable, ["appx"] = ResultKind.Executable, ["msix"] = ResultKind.Executable,

        // Fonts
        ["ttf"] = ResultKind.Font, ["otf"] = ResultKind.Font, ["woff"] = ResultKind.Font,
        ["woff2"] = ResultKind.Font, ["eot"] = ResultKind.Font,
    };

    /// <summary>
    /// Extensions whose bytes are plain text and can be read directly. Kept separate from
    /// the container formats below because they need no parser and therefore cannot fail.
    /// </summary>
    private static readonly HashSet<string> PlainTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "txt", "md", "markdown", "log", "csv", "tsv", "json", "xml", "yaml", "yml", "toml",
        "ini", "cfg", "conf", "env", "properties", "gitignore", "gitattributes", "editorconfig",
        "cs", "csx", "vb", "fs", "fsx", "cpp", "cc", "cxx", "c", "h", "hpp", "hxx", "inl",
        "java", "kt", "kts", "swift", "go", "rs", "py", "pyw", "rb", "php", "pl", "lua", "r",
        "scala", "dart", "js", "jsx", "mjs", "cjs", "ts", "tsx", "html", "htm", "css", "scss",
        "sass", "less", "vue", "svelte", "sql", "sh", "bash", "zsh", "ps1", "psm1", "bat", "cmd",
        "asm", "glsl", "hlsl", "shader", "usf", "ush", "cginc", "gd", "nim", "ex", "exs", "clj",
        "hs", "m", "mm", "csproj", "vcxproj", "vbproj", "fsproj", "sln", "props", "targets",
        "gradle", "cmake", "make", "dockerfile", "tex", "srt", "vtt", "plist", "resx", "sty",
    };

    /// <summary>
    /// Container formats that need a parser to yield text. Failure to parse any of these
    /// degrades to filename-only indexing rather than failing the file.
    /// </summary>
    private static readonly HashSet<string> ParsedTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "pdf", "docx", "xlsx", "pptx", "odt", "ods", "odp", "epub",
    };

    /// <summary>Extensions treated as archives whose entry names are worth indexing.</summary>
    private static readonly HashSet<string> ArchiveIndexExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "zip", "rar", "7z", "tar", "gz", "tgz", "bz2", "xz", "zst", "cab", "iso",
        "nupkg", "docx", "xlsx", "pptx", "epub", "jar", "apk", "vsix",
    };

    /// <summary>Normalizes an extension: no leading dot, lower case, empty when absent.</summary>
    public static string NormalizeExtension(string? extensionOrFileName)
    {
        if (string.IsNullOrWhiteSpace(extensionOrFileName))
        {
            return string.Empty;
        }

        var value = extensionOrFileName.AsSpan().Trim();
        var dot = value.LastIndexOf('.');
        if (dot >= 0)
        {
            value = value[(dot + 1)..];
        }

        return value.IsEmpty ? string.Empty : value.ToString().ToLowerInvariant();
    }

    /// <summary>Classifies a file by name. Directories should use <see cref="ResultKind.Folder"/> directly.</summary>
    public static ResultKind FromFileName(string fileName)
    {
        var ext = NormalizeExtension(fileName);
        if (ext.Length == 0)
        {
            // Extension-less well-known build/config files still read as code.
            var name = Path.GetFileName(fileName);
            return name.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Makefile", StringComparison.OrdinalIgnoreCase)
                || name.Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase)
                ? ResultKind.Code
                : ResultKind.File;
        }

        return Map.TryGetValue(ext, out var kind) ? kind : ResultKind.File;
    }

    /// <summary>Classifies by normalized extension alone.</summary>
    public static ResultKind FromExtension(string? extension)
    {
        var ext = NormalizeExtension(extension);
        return ext.Length > 0 && Map.TryGetValue(ext, out var kind) ? kind : ResultKind.File;
    }

    /// <summary>True when the file's bytes can be read as text with no parser.</summary>
    public static bool IsPlainText(string? extension) =>
        PlainTextExtensions.Contains(NormalizeExtension(extension));

    /// <summary>True when the file needs a format parser to yield text.</summary>
    public static bool IsParsedText(string? extension) =>
        ParsedTextExtensions.Contains(NormalizeExtension(extension));

    /// <summary>True when NEXUS knows how to obtain text from this format at all.</summary>
    public static bool SupportsTextExtraction(string? extension) =>
        IsPlainText(extension) || IsParsedText(extension);

    /// <summary>True when the archive's member names should be indexed.</summary>
    public static bool IsIndexableArchive(string? extension) =>
        ArchiveIndexExtensions.Contains(NormalizeExtension(extension));

    /// <summary>All extensions mapped to a given kind — used by the type filter UI.</summary>
    public static IEnumerable<string> ExtensionsFor(ResultKind kind) =>
        Map.Where(pair => pair.Value == kind).Select(pair => pair.Key).OrderBy(x => x, StringComparer.Ordinal);

    /// <summary>Resolves a user-typed type token such as <c>video</c> or <c>fbx</c>.</summary>
    public static ResultKind? ResolveTypeToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var t = token.Trim().ToLowerInvariant();

        // Category aliases first; anything unmatched falls through to the extension map,
        // which is what makes `type:fbx` and `type:3d` both legal.
        ResultKind? byName = t switch
        {
            "folder" or "dir" or "directory" => ResultKind.Folder,
            "doc" or "docs" or "document" or "documents" => ResultKind.Document,
            "image" or "images" or "img" or "picture" or "pictures" or "photo" or "photos" => ResultKind.Image,
            "video" or "videos" or "movie" or "movies" => ResultKind.Video,
            "audio" or "sound" or "sounds" or "music" => ResultKind.Audio,
            "code" or "source" => ResultKind.Code,
            "archive" or "archives" => ResultKind.Archive,
            "3d" or "model" or "models" or "mesh" or "animation" or "animations" => ResultKind.Model3D,
            "data" or "dataset" => ResultKind.Data,
            "executable" or "app" or "binary" => ResultKind.Executable,
            "font" or "fonts" => ResultKind.Font,
            "project" or "projects" => ResultKind.Project,
            "repo" or "repos" or "repository" or "repositories" => ResultKind.Repository,
            "web" or "webpage" or "page" or "site" => ResultKind.WebPage,
            "history" or "browser-history" or "browserhistory" => ResultKind.BrowserHistory,
            "bookmark" or "bookmarks" or "favorite" or "favorites" => ResultKind.BrowserBookmark,
            "download" or "downloads" => ResultKind.BrowserDownload,
            "resource" or "resources" or "collection" or "collections" or "saved-resource" => ResultKind.Resource,
            "browser" => ResultKind.WebPage,
            "file" or "files" => ResultKind.File,
            _ => null,
        };

        return byName ?? (Map.TryGetValue(t, out var kind) ? kind : null);
    }

    /// <summary>True when the token names a concrete extension rather than a category.</summary>
    public static bool IsKnownExtension(string token) => Map.ContainsKey(NormalizeExtension(token));
}
