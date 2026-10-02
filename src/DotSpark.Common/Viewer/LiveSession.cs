using DotSpark.Spark.Proto;

namespace DotSpark.Viewer;

/// <summary>
/// Live viewer session: owns the bytesocks channel, the bytebin uploads and the socket, and mirrors
/// spark's flow (upload a payload that embeds the channel info, hand the viewer a URL, re-upload on
/// every refresh and notify the client with the new payload id).
/// </summary>
public sealed class LiveSession : IAsyncDisposable
{
    private readonly DotSparkOptions _options;
    private readonly TrustedKeyStore _keys;
    private readonly BytebinClient _bytebin;
    private readonly BytesocksClient _bytesocks;
    private readonly ViewerSocket _socket;
    private readonly Timer _timeoutTimer;
    private bool _published;

    private LiveSession(DotSparkOptions options, TrustedKeyStore keys, BytesocksClient bytesocks, ViewerSocket socket)
    {
        _options = options;
        _keys = keys;
        _bytebin = new BytebinClient(options.BytebinUrl);
        _bytesocks = bytesocks;
        _socket = socket;
        _timeoutTimer = new Timer(_ => _socket.ShouldClose(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    public string ViewerUrl { get; set; } = string.Empty;

    /// <summary>Trusts every client that connects without operator approval. Convenient on a trusted
    /// network; the trust store still records the key.</summary>
    public bool AutoTrust
    {
        get => _autoTrust;
        set
        {
            _autoTrust = value;
            _socket.ClientConnected -= OnClientConnected;
            if (value)
            {
                _socket.ClientConnected += OnClientConnected;
            }
        }
    }

    private bool _autoTrust;

    private void OnClientConnected(string clientId)
    {
        if (_autoTrust)
        {
            _socket.TrustClient(clientId);
        }
    }

    public TrustedKeyStore Keys => _keys;

    public IReadOnlyList<string> PendingClients => _keys.PendingClients;

    public static async Task<LiveSession> StartAsync(DotSparkOptions options, TrustedKeyStore keys, CancellationToken token = default)
    {
        var (host, secure) = ParseHost(options.BytesocksHost);
        var channel = await BytesocksClient.CreateChannelAsync(host, secure, token).ConfigureAwait(false);
        var connection = await BytesocksClient.ConnectAsync(host, channel, secure, token).ConfigureAwait(false);
        return new LiveSession(options, keys, connection, new ViewerSocket(connection, keys));
    }

    public static (string Host, bool Secure) ParseHost(string value)
    {
        var secure = true;
        var host = value;
        if (value.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
        {
            host = value[6..];
        }
        else if (value.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
        {
            host = value[5..];
            secure = false;
        }
        else if (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            host = value[8..];
        }
        else if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            host = value[7..];
            secure = false;
        }

        return (host.TrimEnd('/'), secure);
    }

    public SocketChannelInfo BuildChannelInfo() => _socket.BuildChannelInfo();

    public async Task<string> PublishSamplerAsync(SamplerData data, CancellationToken token = default)
    {
        var key = await _bytebin.PostAsync(data, "application/x-spark-sampler", "live", token).ConfigureAwait(false);
        await _socket.SendSamplerUpdateAsync(key, token).ConfigureAwait(false);
        if (ViewerUrl.Length == 0)
        {
            ViewerUrl = _options.ViewerUrl + key;
        }
        else
        {
            ViewerUrl = _options.ViewerUrl + key;
        }

        _published = true;
        return ViewerUrl;
    }

    public Task PublishStatisticsAsync(PlatformStatistics platform, SystemStatistics system, CancellationToken token = default) =>
        _socket.SendStatisticsAsync(platform, system, null, token);

    public bool TrustClient(string clientId) => TrustPending(clientId);

    private bool TrustPending(string clientId)
    {
        var before = _keys.PendingClients.Count;
        _socket.TrustClient(clientId);
        return _keys.PendingClients.Count != before;
    }

    public bool IsPublished => _published;

    public async ValueTask DisposeAsync()
    {
        await _timeoutTimer.DisposeAsync().ConfigureAwait(false);
        await _socket.DisposeAsync().ConfigureAwait(false);

        // ownership: LiveSession owns the transport, ViewerSocket only owns the protocol state
        _bytebin.Dispose();
        await _bytesocks.DisposeAsync().ConfigureAwait(false);
    }
}
