namespace Nexus.Core.Security;

/// <summary>
/// Stores provider credentials. Implementations must protect values at rest with an
/// OS-provided mechanism; secrets are never written to settings, logs or crash reports,
/// and are never returned as part of any diagnostic payload.
/// </summary>
public interface ISecretStore
{
    /// <summary>Reads a secret, or null when absent or undecryptable.</summary>
    string? Get(string key);

    /// <summary>Stores or replaces a secret.</summary>
    void Set(string key, string value);

    /// <summary>Removes a secret. Safe to call when it does not exist.</summary>
    void Remove(string key);

    /// <summary>True when a secret is present and could be decrypted.</summary>
    bool Has(string key);

    /// <summary>Removes every stored secret. Used by the privacy reset action.</summary>
    void Clear();
}

/// <summary>Keys used by the shipped providers.</summary>
public static class SecretKeys
{
    /// <summary>GitHub personal access token. Optional: GitHub search works unauthenticated.</summary>
    public const string GitHubToken = "github.token";

    /// <summary>YouTube Data API v3 key.</summary>
    public const string YouTubeApiKey = "youtube.apiKey";

    /// <summary>Brave Search API subscription token.</summary>
    public const string BraveApiKey = "web.brave.apiKey";

    /// <summary>Google Programmable Search API key.</summary>
    public const string GoogleApiKey = "web.google.apiKey";
}
