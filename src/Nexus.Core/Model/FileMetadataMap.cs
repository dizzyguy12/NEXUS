namespace Nexus.Core.Model;

/// <summary>Normalized metadata keys used by the local index.</summary>
public static class FileMetadataKeys
{
    /// <summary>Programming or markup language.</summary>
    public const string Language = "language";

    /// <summary>Media duration in seconds.</summary>
    public const string DurationSeconds = "durationSeconds";

    /// <summary>Frame rate in frames per second.</summary>
    public const string FrameRate = "fps";

    /// <summary>Video or audio codec.</summary>
    public const string Codec = "codec";

    /// <summary>Audio artist tag.</summary>
    public const string Artist = "artist";

    /// <summary>Pixel width.</summary>
    public const string Width = "width";

    /// <summary>Pixel height.</summary>
    public const string Height = "height";

    /// <summary>True when the file is a subtitle/caption file.</summary>
    public const string Subtitle = "subtitle";

    /// <summary>Status of local OCR processing for the file.</summary>
    public const string OcrStatus = "ocrStatus";

    /// <summary>OCR engine that produced searchable text.</summary>
    public const string OcrEngine = "ocrEngine";

    /// <summary>Mean OCR confidence reported by the engine.</summary>
    public const string OcrConfidence = "ocrConfidence";
}

/// <summary>Small table-driven metadata helpers shared by indexing and local result display.</summary>
public static class FileMetadataMap
{
    private static readonly Dictionary<string, string> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cs"] = "csharp", ["csx"] = "csharp",
        ["cpp"] = "cpp", ["cc"] = "cpp", ["cxx"] = "cpp", ["hpp"] = "cpp", ["hxx"] = "cpp",
        ["c"] = "c", ["h"] = "c",
        ["py"] = "python", ["pyw"] = "python",
        ["js"] = "javascript", ["jsx"] = "javascript", ["mjs"] = "javascript", ["cjs"] = "javascript",
        ["ts"] = "typescript", ["tsx"] = "typescript",
        ["java"] = "java", ["kt"] = "kotlin", ["kts"] = "kotlin",
        ["go"] = "go", ["rs"] = "rust", ["rb"] = "ruby", ["php"] = "php",
        ["swift"] = "swift", ["lua"] = "lua", ["r"] = "r", ["scala"] = "scala", ["dart"] = "dart",
        ["html"] = "html", ["htm"] = "html", ["css"] = "css", ["scss"] = "scss", ["sass"] = "sass",
        ["less"] = "less", ["vue"] = "vue", ["svelte"] = "svelte",
        ["sql"] = "sql", ["ps1"] = "powershell", ["psm1"] = "powershell",
        ["sh"] = "shell", ["bash"] = "shell", ["zsh"] = "shell", ["bat"] = "batch", ["cmd"] = "batch",
        ["json"] = "json", ["xml"] = "xml", ["yaml"] = "yaml", ["yml"] = "yaml", ["toml"] = "toml",
        ["ini"] = "ini", ["csv"] = "csv", ["tsv"] = "tsv",
        ["md"] = "markdown", ["markdown"] = "markdown", ["tex"] = "tex",
    };

    /// <summary>Returns the normalized language for an extension, when one is known.</summary>
    public static string? LanguageForExtension(string? extension)
    {
        var ext = FileKindMap.NormalizeExtension(extension);
        return ext.Length > 0 && Languages.TryGetValue(ext, out var language) ? language : null;
    }

    /// <summary>Normalizes a user/provider language label into the canonical local spelling.</summary>
    public static string NormalizeLanguage(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value.Trim().ToLowerInvariant().Replace("-", string.Empty, StringComparison.Ordinal);
        return normalized switch
        {
            "c#" or "cs" or "csharp" => "csharp",
            "c++" or "cpp" or "cc" or "cxx" => "cpp",
            "js" or "javascript" => "javascript",
            "ts" or "typescript" => "typescript",
            "py" or "python" => "python",
            "ps1" or "powershell" => "powershell",
            "sh" or "bash" or "shell" => "shell",
            "yml" or "yaml" => "yaml",
            _ => normalized,
        };
    }
}
