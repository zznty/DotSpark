using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DotSpark.Viewer;

public sealed partial class TrustedKeyStore
{
    private readonly object _lock = new();
    private readonly List<string> _trusted = [];
    private readonly Dictionary<string, string> _pending = [];
    private readonly string _path;

    private TrustedKeyStore(string path) => _path = path;

    public RSA LocalKey { get; private set; } = null!;

    public static TrustedKeyStore Open(string path)
    {
        var store = new TrustedKeyStore(path);
        if (File.Exists(path))
        {
            var document = JsonSerializer.Deserialize(File.ReadAllText(path), TrustedKeyStoreJsonContext.Default.TrustedKeyDocument);
            if (document is not null && document.PrivateKey.Length != 0)
            {
                store.LocalKey = SparkCrypto.ImportPrivateKey(Convert.FromBase64String(document.PrivateKey));
                store._trusted.AddRange(document.Trusted);
                foreach (var (clientId, key) in document.Pending)
                {
                    store._pending[clientId] = key;
                }

                return store;
            }
        }

        store.LocalKey = SparkCrypto.CreateKeyPair();
        store.Save();
        return store;
    }

    public byte[] LocalPublicKeySpki => SparkCrypto.ExportPublicKey(LocalKey);

    public bool IsTrusted(RSA key)
    {
        var encoded = Convert.ToBase64String(SparkCrypto.ExportPublicKey(key));
        lock (_lock)
        {
            return _trusted.Contains(encoded);
        }
    }

    public void AddPending(string clientId, RSA key)
    {
        var encoded = Convert.ToBase64String(SparkCrypto.ExportPublicKey(key));
        lock (_lock)
        {
            _pending[clientId] = encoded;
        }

        Save();
    }

    public bool TrustPending(string clientId)
    {
        lock (_lock)
        {
            if (!_pending.Remove(clientId, out var encoded))
            {
                return false;
            }

            if (!_trusted.Contains(encoded))
            {
                _trusted.Add(encoded);
            }
        }

        Save();
        return true;
    }

    public IReadOnlyList<string> PendingClients
    {
        get
        {
            lock (_lock)
            {
                return [.. _pending.Keys];
            }
        }
    }

    public void Save()
    {
        TrustedKeyDocument document;
        lock (_lock)
        {
            document = new TrustedKeyDocument
            {
                PrivateKey = Convert.ToBase64String(SparkCrypto.ExportPrivateKey(LocalKey)),
                Trusted = [.. _trusted],
                Pending = new Dictionary<string, string>(_pending)
            };
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(_path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(_path, JsonSerializer.Serialize(document, TrustedKeyStoreJsonContext.Default.TrustedKeyDocument));
    }

    public sealed class TrustedKeyDocument
    {
        [JsonPropertyName("privateKey")]
        public string PrivateKey { get; set; } = string.Empty;

        [JsonPropertyName("trusted")]
        public List<string> Trusted { get; set; } = [];

        [JsonPropertyName("pending")]
        public Dictionary<string, string> Pending { get; set; } = [];
    }

    public static string Fingerprint(RSA key)
    {
        var hash = SHA256.HashData(SparkCrypto.ExportPublicKey(key));
        return Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }
}

[JsonSerializable(typeof(TrustedKeyStore.TrustedKeyDocument))]
internal sealed partial class TrustedKeyStoreJsonContext : JsonSerializerContext;
