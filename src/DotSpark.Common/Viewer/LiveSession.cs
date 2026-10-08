using System.Net;
using DotSpark.Spark.Proto;

namespace DotSpark.Viewer;

public sealed class LiveSession : IAsyncDisposable
{
    // The full payload is re-uploaded at most this often; cheap statistics flow every pump.
    // (Upstream re-uploads on window rotation; a fixed cadence is the same bound without tick coupling.)
    public static readonly TimeSpan SamplerReuploadInterval = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan UploadBackoff = TimeSpan.FromMinutes(5);
    private readonly DotSparkOptions _options;
    private readonly TrustedKeyStore _keys;
    private readonly BytebinClient _bytebin;
    private readonly BytesocksClient _bytesocks;
    private readonly ViewerSocket _socket;
    private readonly Timer _timeoutTimer;
    private bool _published;
    private bool _autoTrust;
    private readonly UploadGate _uploads = new(SamplerReuploadInterval, UploadBackoff);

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

    public bool AutoTrust
    {
        get => _autoTrust;
        set
        {
            _autoTrust = value;
            _socket.ClientConnected -= OnClientConnected;
            if (value)
                _socket.ClientConnected += OnClientConnected;
        }
    }

    private void OnClientConnected(string clientId)
    {
        if (_autoTrust)
            _socket.TrustClient(clientId);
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
            host = value[6..];
        else if (value.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
        {
            host = value[5..];
            secure = false;
        }
        else if (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            host = value[8..];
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
        try
        {
            var key = await _bytebin.PostAsync(data, "application/x-spark-sampler", "live", token).ConfigureAwait(false);
            await _socket.SendSamplerUpdateAsync(key, token).ConfigureAwait(false);
            ViewerUrl = _options.ViewerUrl + key;
            _published = true;
            _uploads.MarkUploaded(DateTimeOffset.UtcNow);
            return ViewerUrl;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            _uploads.MarkThrottled(DateTimeOffset.UtcNow);
            throw;
        }
    }

    public bool IsSamplerUploadDue(DateTimeOffset now) => _uploads.IsDue(now);

    public DateTimeOffset? UploadsPausedUntil => _uploads.PausedUntil;

    public async Task PublishAsync(
        SamplerData? sampler, PlatformStatistics platform, SystemStatistics system, CancellationToken token = default)
    {
        if (sampler is not null)
            await PublishSamplerAsync(sampler, token).ConfigureAwait(false);

        await PublishStatisticsAsync(platform, system, token).ConfigureAwait(false);
    }

    public Task PublishStatisticsAsync(PlatformStatistics platform, SystemStatistics system, CancellationToken token = default) =>
        _socket.SendStatisticsAsync(platform, system, null, token);

    public bool TrustClient(string clientId)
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
