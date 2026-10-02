using System.Security.Cryptography;
using DotSpark.Spark.Proto;
using Google.Protobuf;

namespace DotSpark.Viewer;

/// <summary>
/// Server side of the spark viewer socket. The viewer (spark-viewer/src/viewer/common/ws) expects:
/// text frames carrying base64 of <c>RawPacket{version=1, signature, message}</c> with the payload
/// signed by RSASSA-PKCS1-v1_5/SHA-256 over the channel public key it received out of band (inside the
/// uploaded SamplerData's SocketChannelInfo), and it answers ClientPing/ClientConnect with signatures
/// of its own that we verify against its public key once trusted.
/// </summary>
public sealed class ViewerSocket : IAsyncDisposable
{
    public const int ProtocolVersion = 1;
    public const int StatisticsIntervalSeconds = 10;

    private static readonly long InitialTimeoutMs = 60_000;
    private static readonly long EstablishedTimeoutMs = 30_000;

    private readonly IViewerTransport _socket;
    private readonly TrustedKeyStore _keys;
    private readonly long _openedAt = Environment.TickCount64;
    private long _lastPing;
    private volatile bool _closed;
    private string? _lastPayloadId;

    public ViewerSocket(IViewerTransport socket, TrustedKeyStore keys)
    {
        _socket = socket;
        _keys = keys;
        _socket.TextMessage += OnText;
    }

    public event Action<string>? ClientConnected;

    public event Action<string>? ClientTrusted;

    public string ChannelId => _socket.ChannelId;

    public string? LastPayloadId => _lastPayloadId;

    public SocketChannelInfo BuildChannelInfo() => new()
    {
        ChannelId = _socket.ChannelId,
        PublicKey = ByteString.CopyFrom(_keys.LocalPublicKeySpki)
    };

    public bool ShouldClose()
    {
        if (_closed)
        {
            return true;
        }

        var now = Environment.TickCount64;
        if (now - _openedAt > InitialTimeoutMs && now - _lastPing > EstablishedTimeoutMs)
        {
            Close();
            return true;
        }

        return false;
    }

    public void TrustClient(string clientId)
    {
        if (_keys.TrustPending(clientId))
        {
            ClientTrusted?.Invoke(clientId);
            Send(writer => writer.ServerConnectResponse = new ServerConnectResponse
            {
                ClientId = clientId,
                State = ServerConnectResponse.Types.State.Accepted
            });
        }
    }

    public async Task SendSamplerUpdateAsync(string payloadId, CancellationToken token = default)
    {
        _lastPayloadId = payloadId;
        await SendAsync(writer => writer.ServerUpdateSampler = new ServerUpdateSamplerData { PayloadId = payloadId }, token).ConfigureAwait(false);
    }

    public Task SendStatisticsAsync(PlatformStatistics platform, SystemStatistics system, Metrics? metrics, CancellationToken token = default) =>
        SendAsync(writer => writer.ServerUpdateStatistics = new ServerUpdateStatistics
        {
            Platform = platform,
            System = system,
            Metrics = metrics
        }, token);

    private void OnText(string frame)
    {
        // anything on this channel is untrusted input: a malformed frame must not disturb the session
        RawPacket packet;
        try
        {
            packet = RawPacket.Parser.ParseFrom(Convert.FromBase64String(frame));
        }
        catch (Exception)
        {
            return;
        }

        if (packet.Version != ProtocolVersion)
        {
            return;
        }

        var verified = false;
        RSA? clientKey = null;
        try
        {
            if (packet.PublicKey.Length != 0)
            {
                clientKey = SparkCrypto.ImportPublicKey(packet.PublicKey.Span);
                verified = packet.Signature.Length != 0
                    && _keys.IsTrusted(clientKey)
                    && SparkCrypto.Verify(clientKey, packet.Message.Span, packet.Signature.Span);
            }
        }
        catch (CryptographicException)
        {
            clientKey?.Dispose();
            return;
        }

        PacketWrapper wrapper;
        try
        {
            wrapper = PacketWrapper.Parser.ParseFrom(packet.Message);
        }
        catch (InvalidProtocolBufferException)
        {
            clientKey?.Dispose();
            return;
        }
        switch (wrapper.PacketCase)
        {
            case PacketWrapper.PacketOneofCase.ClientPing:
                _lastPing = Environment.TickCount64;
                Send(writer => writer.ServerPong = new ServerPong { Ok = !_closed, Data = wrapper.ClientPing.Data });
                break;
            case PacketWrapper.PacketOneofCase.ClientConnect:
                OnClientConnect(wrapper.ClientConnect, verified, clientKey);
                break;
        }

        clientKey?.Dispose();
    }

    private void OnClientConnect(ClientConnect connect, bool verified, RSA? clientKey)
    {
        if (clientKey is null)
        {
            return;
        }

        _lastPing = Environment.TickCount64;
        var response = new ServerConnectResponse
        {
            ClientId = connect.ClientId,
            Settings = new ServerConnectResponse.Types.Settings
            {
                SamplerInterval = DotSpark.Sampling.SampleModel.WindowSizeMs / 1000,
                StatisticsInterval = StatisticsIntervalSeconds
            }
        };

        if (_lastPayloadId is not null)
        {
            response.LastPayloadId = _lastPayloadId;
        }

        if (_closed)
        {
            response.State = ServerConnectResponse.Types.State.Rejected;
        }
        else if (verified)
        {
            response.State = ServerConnectResponse.Types.State.Accepted;
        }
        else
        {
            response.State = ServerConnectResponse.Types.State.Untrusted;
            _keys.AddPending(connect.ClientId, clientKey);
        }

        Send(writer => writer.ServerConnectResponse = response);
        ClientConnected?.Invoke(connect.ClientId);
    }

    private void Send(Action<PacketWrapper> mutate)
    {
        var wrapper = new PacketWrapper();
        mutate(wrapper);
        SendAsync(mutate, CancellationToken.None).GetAwaiter().GetResult();
        GC.KeepAlive(wrapper);
    }

    private async Task SendAsync(Action<PacketWrapper> mutate, CancellationToken token)
    {
        var wrapper = new PacketWrapper();
        mutate(wrapper);
        var message = wrapper.ToByteArray();
        var signature = SparkCrypto.Sign(_keys.LocalKey, message);
        var packet = new RawPacket
        {
            Version = ProtocolVersion,
            Signature = ByteString.CopyFrom(signature),
            Message = ByteString.CopyFrom(message)
        };
        var encoded = Convert.ToBase64String(packet.ToByteArray());
        try
        {
            await _socket.SendTextAsync(encoded, token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            _closed = true;
        }
    }

    public void Close()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        try
        {
            var wrapper = new PacketWrapper { ServerPong = new ServerPong { Ok = false } };
            var message = wrapper.ToByteArray();
            var packet = new RawPacket
            {
                Version = ProtocolVersion,
                Signature = ByteString.CopyFrom(SparkCrypto.Sign(_keys.LocalKey, message)),
                Message = ByteString.CopyFrom(message)
            };
            _socket.SendTextAsync(Convert.ToBase64String(packet.ToByteArray())).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
        }
    }

    /// <summary>The socket closes the session; it does not own the transport (LiveSession disposes it once).</summary>
    public ValueTask DisposeAsync()
    {
        Close();
        return ValueTask.CompletedTask;
    }
}
