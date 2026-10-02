using System.Buffers;
using System.Buffers.Text;
using System.Net.WebSockets;
using System.Text;
using System.Text.Unicode;

namespace DotSpark.Viewer;

/// <summary>
/// bytesocks client. Channels are created with <c>GET /create</c> (key in the Location header and in
/// the JSON body); messages are forwarded verbatim to every other socket in the channel (no echo to
/// the sender), and the server re-sends the raw payload bytes, so frame type must not be trusted:
/// payloads are always treated as base64 ASCII text (spark's protocol), whatever WebSocket frame type
/// carries them.
/// </summary>
public interface IViewerTransport : IAsyncDisposable
{
    string ChannelId { get; }

    bool IsOpen { get; }

    event Action<string>? TextMessage;

    Task SendTextAsync(string payload, CancellationToken token = default);
}

public sealed class BytesocksClient : IViewerTransport
{
    private const int MaxFrameBytes = 1 << 22;

    private readonly ClientWebSocket _socket = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private CancellationTokenSource? _receiveCts;
    private Task? _receiveLoop;
    private int _disposed;

    private BytesocksClient(string channelId) => ChannelId = channelId;

    public string ChannelId { get; }

    public event Action<string>? TextMessage;

    public event Action<string>? LogMessage;

    public event Action<Exception?>? Closed;

    public bool IsOpen => _socket.State == WebSocketState.Open;

    public static string Scheme(string host, bool secure) => secure ? "wss" : "ws";

    public static async Task<string> CreateChannelAsync(string host, bool secure, CancellationToken token = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var scheme = secure ? "https" : "http";
        using var response = await http.GetAsync($"{scheme}://{host}/create", token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var location = response.Headers.Location?.ToString();
        if (!string.IsNullOrEmpty(location))
        {
            return location.TrimStart('/');
        }

        var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        var key = ExtractKey(body);
        return key ?? throw new InvalidOperationException("bytesocks did not return a channel key");
    }

    public static string? ExtractKey(string json)
    {
        var marker = json.IndexOf("\"key\"", StringComparison.Ordinal);
        if (marker < 0)
        {
            return null;
        }

        var colon = json.IndexOf(':', marker);
        if (colon < 0)
        {
            return null;
        }

        var start = json.IndexOf('"', colon + 1);
        if (start < 0)
        {
            return null;
        }

        var end = json.IndexOf('"', start + 1);
        return end < 0 ? null : json[(start + 1)..end];
    }

    public static async Task<BytesocksClient> ConnectAsync(string host, string channelId, bool secure, CancellationToken token = default)
    {
        var client = new BytesocksClient(channelId);
        await client._socket.ConnectAsync(new Uri($"{Scheme(host, secure)}://{host}/{channelId}"), token).ConfigureAwait(false);
        client.StartReceiveLoop();
        return client;
    }

    public async Task SendTextAsync(string payload, CancellationToken token = default)
    {
        var bytes = Encoding.UTF8.GetBytes(payload);
        await _sendLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, token).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private void StartReceiveLoop()
    {
        _receiveCts = new CancellationTokenSource();
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_receiveCts.Token));
    }

    private async Task ReceiveLoopAsync(CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        var accumulated = new MemoryStream(64 * 1024);
        Exception? error = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var result = await _socket.ReceiveAsync(buffer, token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                accumulated.Write(buffer, 0, result.Count);
                if (accumulated.Length > MaxFrameBytes)
                {
                    accumulated.SetLength(0);
                    error = new InvalidOperationException("bytesocks frame exceeded the size limit");
                    break;
                }

                if (!result.EndOfMessage)
                {
                    continue;
                }

                var frame = accumulated.GetBuffer().AsSpan(0, (int)accumulated.Length);
                var text = DecodeFrame(frame);
                accumulated.SetLength(0);
                if (text is not null)
                {
                    try
                    {
                        TextMessage?.Invoke(text);
                    }
                    catch (Exception ex)
                    {
                        LogMessage?.Invoke($"message handler failed: {ex.Message}");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            accumulated.Dispose();
            Closed?.Invoke(error);
        }
    }

    /// <summary>Payloads are base64 ASCII regardless of frame type; binary frames carry the same bytes.</summary>
    public static string? DecodeFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.Length == 0)
        {
            return null;
        }

        if (frame.Length >= 2 && frame[0] == (byte)'{')
        {
            return Encoding.UTF8.GetString(frame);
        }

        if (Utf8.IsValid(frame))
        {
            return Encoding.UTF8.GetString(frame);
        }

        return Base64Url.EncodeToString(frame);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _receiveCts?.Cancel();
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var close = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "dotspark disconnected", close.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            _socket.Abort();
        }

        if (_receiveLoop is not null)
        {
            try
            {
                await _receiveLoop.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        _socket.Dispose();
        _receiveCts?.Dispose();
        _sendLock.Dispose();
    }
}
