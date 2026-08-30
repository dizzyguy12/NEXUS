namespace Nexus.Platform.Windows;

using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nexus.Core;
using Nexus.Core.Security;

/// <summary>
/// Stores provider credentials encrypted with the Windows Data Protection API, scoped to
/// the current user. The ciphertext is useless on another account or machine, and the
/// plaintext never touches settings, logs or diagnostics.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiSecretStore : ISecretStore
{
    // Additional entropy binds the ciphertext to NEXUS: another application running as
    // the same user cannot decrypt these blobs by calling DPAPI on the file.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("NEXUS.SecretStore.v1");

    private readonly ILogger<DpapiSecretStore> _logger;
    private readonly string _path;
    private readonly object _sync = new();
    private Dictionary<string, string>? _cache;

    /// <summary>Creates a store at the default location.</summary>
    public DpapiSecretStore(ILogger<DpapiSecretStore> logger)
        : this(logger, Path.Combine(NexusPaths.Root, "credentials.dat"))
    {
    }

    /// <summary>Creates a store over an explicit file, used by tests.</summary>
    public DpapiSecretStore(ILogger<DpapiSecretStore> logger, string path)
    {
        _logger = logger;
        _path = path;
    }

    /// <inheritdoc />
    public string? Get(string key)
    {
        lock (_sync)
        {
            var store = Load();
            return store.TryGetValue(key, out var value) && value.Length > 0 ? value : null;
        }
    }

    /// <inheritdoc />
    public bool Has(string key) => !string.IsNullOrEmpty(Get(key));

    /// <inheritdoc />
    public void Set(string key, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        lock (_sync)
        {
            var store = Load();
            if (string.IsNullOrWhiteSpace(value))
            {
                store.Remove(key);
            }
            else
            {
                store[key] = value;
            }

            Save(store);
        }
    }

    /// <inheritdoc />
    public void Remove(string key)
    {
        lock (_sync)
        {
            var store = Load();
            if (store.Remove(key))
            {
                Save(store);
            }
        }
    }

    /// <inheritdoc />
    public void Clear()
    {
        lock (_sync)
        {
            _cache = [];
            try
            {
                if (File.Exists(_path))
                {
                    File.Delete(_path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not delete the credential store.");
            }
        }
    }

    private Dictionary<string, string> Load()
    {
        if (_cache is not null)
        {
            return _cache;
        }

        if (!File.Exists(_path))
        {
            return _cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var protectedBytes = File.ReadAllBytes(_path);
            var plain = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
            var json = Encoding.UTF8.GetString(plain);

            // Zero the decrypted buffer as soon as it has been parsed.
            CryptographicOperations.ZeroMemory(plain);

            return _cache = JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                is { } parsed
                ? new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or IOException or UnauthorizedAccessException)
        {
            // Undecryptable credentials mean the user must re-enter them. Never log the
            // file contents, and never throw: the app must still start.
            _logger.LogWarning("Stored credentials could not be read and will be treated as absent.");
            return _cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void Save(Dictionary<string, string> store)
    {
        _cache = store;

        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(store);
            var plain = Encoding.UTF8.GetBytes(json);
            var protectedBytes = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            CryptographicOperations.ZeroMemory(plain);

            var temp = _path + ".tmp";
            File.WriteAllBytes(temp, protectedBytes);

            if (File.Exists(_path))
            {
                File.Replace(temp, _path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, _path);
            }
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not persist credentials.");
        }
    }
}
