using System.Security.Cryptography;
using DotSpark.Spark.Proto;
using DotSpark.Viewer;
using Google.Protobuf;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DotSpark.Tests;

[TestClass]
public class ViewerProtocolTests
{
    [TestMethod]
    public void CryptoRoundTripsKeysAndSignatures()
    {
        using var key = SparkCrypto.CreateKeyPair();
        var message = "payload"u8.ToArray();
        var signature = SparkCrypto.Sign(key, message);
        Assert.IsTrue(SparkCrypto.Verify(key, message, signature));
        Assert.IsFalse(SparkCrypto.Verify(key, "other"u8.ToArray(), signature));

        using var publicOnly = SparkCrypto.ImportPublicKey(SparkCrypto.ExportPublicKey(key));
        Assert.IsTrue(SparkCrypto.Verify(publicOnly, message, signature));

        using var privateOnly = SparkCrypto.ImportPrivateKey(SparkCrypto.ExportPrivateKey(key));
        CollectionAssert.AreEqual(key.ExportSubjectPublicKeyInfo(), privateOnly.ExportSubjectPublicKeyInfo());
    }

    [TestMethod]
    public void BytesocksKeyParsingHandlesBothResponseShapes()
    {
        Assert.AreEqual("aabbcc", BytesocksClient.ExtractKey("{\"key\":\"aabbcc\"}"));
        Assert.AreEqual("xyz", BytesocksClient.ExtractKey("{\n  \"key\": \"xyz\"\n}"));
        Assert.IsNull(BytesocksClient.ExtractKey("{}"));
        Assert.AreEqual(("host:3000", true), LiveSession.ParseHost("wss://host:3000"));
        Assert.AreEqual(("host:3000", false), LiveSession.ParseHost("ws://host:3000/"));
        Assert.AreEqual(("spark-usersockets.lucko.me", true), LiveSession.ParseHost("spark-usersockets.lucko.me"));
    }

    [TestMethod]
    public async Task ViewerSocketRefusesUntrustedClientUntilTrusted()
    {
        var keys = NewStore();
        var transport = new FakeTransport();
        await using var socket = new ViewerSocket(transport, keys);

        using var client = SparkCrypto.CreateKeyPair();
        var clientSpki = SparkCrypto.ExportPublicKey(client);
        const string clientId = "abcd-1234";

        transport.Inject(Signed(client, new PacketWrapper { ClientConnect = ClientConnect(clientId) }));

        var response = transport.SinglePacket().ServerConnectResponse;
        Assert.AreEqual(clientId, response.ClientId);
        Assert.AreEqual(ServerConnectResponse.Types.State.Untrusted, response.State);
        Assert.AreEqual(60, response.Settings.SamplerInterval);
        CollectionAssert.Contains(keys.PendingClients.ToList(), clientId);

        socket.TrustClient(clientId);
        var accepted = transport.LastPacket().ServerConnectResponse;
        Assert.AreEqual(ServerConnectResponse.Types.State.Accepted, accepted.State);
        Assert.AreEqual(clientId, accepted.ClientId);
        Assert.IsEmpty(keys.PendingClients);

        transport.Inject(Signed(client, new PacketWrapper { ClientConnect = ClientConnect(clientId) }));
        Assert.AreEqual(ServerConnectResponse.Types.State.Accepted, transport.LastPacket().ServerConnectResponse.State);
    }

    [TestMethod]
    public async Task ViewerSocketAnswersPingAndPublishesSamplerUpdates()
    {
        var keys = NewStore();
        var transport = new FakeTransport();
        await using var socket = new ViewerSocket(transport, keys);

        transport.Inject(Signed(clientKey: null, new PacketWrapper { ClientPing = new ClientPing { Data = 7 } }));
        var pong = transport.LastPacket().ServerPong;
        Assert.AreEqual(7, pong.Data);
        Assert.IsTrue(pong.Ok);

        await socket.SendSamplerUpdateAsync("payload-key");
        var update = transport.LastPacket().ServerUpdateSampler;
        Assert.AreEqual("payload-key", update.PayloadId);
        Assert.AreEqual("payload-key", socket.LastPayloadId);

        await socket.SendStatisticsAsync(new PlatformStatistics(), new SystemStatistics(), null);
        Assert.IsNotNull(transport.LastPacket().ServerUpdateStatistics);

        transport.Inject(Signed(clientKey: null, new PacketWrapper { ClientPing = new ClientPing { Data = 9 } }));
        Assert.AreEqual(9, transport.LastPacket().ServerPong.Data);
    }

    [TestMethod]
    public async Task EveryServerFrameIsSignedByTheChannelKeyAndDecodesLikeTheViewerDoes()
    {
        var keys = NewStore();
        var transport = new FakeTransport();
        await using var socket = new ViewerSocket(transport, keys);
        await socket.SendSamplerUpdateAsync("k");

        foreach (var frame in transport.Sent)
        {
            var raw = Convert.FromBase64String(frame);
            var packet = RawPacket.Parser.ParseFrom(raw);
            Assert.AreEqual(ViewerSocket.ProtocolVersion, packet.Version);
            Assert.IsTrue(packet.PublicKey.Length == 0, "server frames must not carry a public key");
            using var channelKey = SparkCrypto.ImportPublicKey(keys.LocalPublicKeySpki);
            Assert.IsTrue(SparkCrypto.Verify(channelKey, packet.Message.Span, packet.Signature.Span));
            var wrapper = PacketWrapper.Parser.ParseFrom(packet.Message);
            Assert.IsTrue(wrapper.PacketCase is PacketWrapper.PacketOneofCase.ServerUpdateSampler
                or PacketWrapper.PacketOneofCase.ServerPong
                or PacketWrapper.PacketOneofCase.ServerConnectResponse
                or PacketWrapper.PacketOneofCase.ServerUpdateStatistics);
        }
    }

    [TestMethod]
    public async Task TamperedClientPacketIsIgnored()
    {
        var keys = NewStore();
        var transport = new FakeTransport();
        await using var socket = new ViewerSocket(transport, keys);

        using var client = SparkCrypto.CreateKeyPair();
        var clientId = "tamper-01";
        keys.AddPending(clientId, client);

        var wrapper = new PacketWrapper { ClientConnect = ClientConnect(clientId) };
        var message = wrapper.ToByteArray();
        var packet = new RawPacket
        {
            Version = 1,
            PublicKey = ByteString.CopyFrom(SparkCrypto.ExportPublicKey(client)),
            Message = ByteString.CopyFrom(message),
            Signature = ByteString.CopyFrom(SparkCrypto.Sign(client, "not-the-message"u8.ToArray()))
        };
        transport.Inject(Convert.ToBase64String(packet.ToByteArray()));

        // pending key is trusted, so the tampered signature must be rejected and the state must stay untrusted
        Assert.AreEqual(ServerConnectResponse.Types.State.Untrusted, transport.LastPacket().ServerConnectResponse.State);
    }

    [TestMethod]
    public void TrustedKeyStorePersistsTrustAcrossReopen()
    {
        var directory = Directory.CreateTempSubdirectory("dotspark-trust").FullName;
        var path = Path.Combine(directory, "trust.json");
        try
        {
            var store = TrustedKeyStore.Open(path);
            using var client = SparkCrypto.CreateKeyPair();
            Assert.IsFalse(store.IsTrusted(client));
            store.AddPending("c1", client);
            Assert.IsTrue(store.TrustPending("c1"));
            Assert.IsTrue(store.IsTrusted(client));
            store.Save();

            var reopened = TrustedKeyStore.Open(path);
            Assert.IsTrue(reopened.IsTrusted(client));
            Assert.AreEqual(store.LocalPublicKeySpki.Length, reopened.LocalPublicKeySpki.Length);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static TrustedKeyStore NewStore()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("dotspark-keys").FullName, "keys.json");
        return TrustedKeyStore.Open(path);
    }

    private static ClientConnect ClientConnect(string clientId) => new() { ClientId = clientId, Description = "test" };

    private static string Signed(RSA? clientKey, PacketWrapper wrapper)
    {
        var message = wrapper.ToByteArray();
        var packet = new RawPacket { Version = 1, Message = ByteString.CopyFrom(message) };
        if (clientKey is not null)
        {
            packet.PublicKey = ByteString.CopyFrom(SparkCrypto.ExportPublicKey(clientKey));
            packet.Signature = ByteString.CopyFrom(SparkCrypto.Sign(clientKey, message));
        }

        return Convert.ToBase64String(packet.ToByteArray());
    }

    private sealed class FakeTransport : IViewerTransport
    {
        private readonly List<string> _sent = [];

        public string ChannelId => "test-channel";

        public bool IsOpen => true;

        public event Action<string>? TextMessage;

        public IReadOnlyList<string> Sent
        {
            get
            {
                lock (_sent)
                {
                    return _sent.ToArray();
                }
            }
        }

        public Task SendTextAsync(string payload, CancellationToken token = default)
        {
            lock (_sent)
            {
                _sent.Add(payload);
            }

            return Task.CompletedTask;
        }

        public void Inject(string frame) => TextMessage?.Invoke(frame);

        public PacketWrapper SinglePacket()
        {
            Assert.AreEqual(1, Sent.Count, "expected exactly one frame");
            return Decode(Sent[0]);
        }

        public PacketWrapper LastPacket() => Decode(Sent[^1]);

        private static PacketWrapper Decode(string frame)
        {
            var packet = RawPacket.Parser.ParseFrom(Convert.FromBase64String(frame));
            return PacketWrapper.Parser.ParseFrom(packet.Message);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [TestMethod]
    public void SamplerUploadsAreDueOnIntervalAndPauseOnThrottle()
    {
        var gate = new UploadGate(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));
        var start = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);

        Assert.IsTrue(gate.IsDue(start), "no upload yet");
        Assert.IsNull(gate.PausedUntil);

        gate.MarkUploaded(start);
        Assert.IsFalse(gate.IsDue(start + TimeSpan.FromSeconds(59)));
        Assert.IsTrue(gate.IsDue(start + TimeSpan.FromMinutes(1)));
        Assert.IsNull(gate.PausedUntil);

        gate.MarkThrottled(start);
        Assert.IsFalse(gate.IsDue(start + TimeSpan.FromMinutes(1)), "throttled uploads wait out the backoff");
        Assert.AreEqual(start + TimeSpan.FromMinutes(5), gate.PausedUntil);
        Assert.IsTrue(gate.IsDue(start + TimeSpan.FromMinutes(5)), "backoff expiry retries");
        Assert.IsFalse(gate.IsDue(start + TimeSpan.FromMinutes(4)));

        gate.MarkUploaded(start + TimeSpan.FromMinutes(5));
        Assert.IsNull(gate.PausedUntil, "a success clears the pause");
        Assert.IsFalse(gate.IsDue(start + TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(30)));
    }
}
