# Live viewer protocol

DotSpark implements the **server** side of spark's live viewer; `spark.lucko.me` (spark-viewer) is the
client. Everything below is pinned to the viewer sources, not to spark's Java side:

- `src/viewer/common/ws/SocketClient.ts` — transport, frame encoding, signature verification
- `src/viewer/common/ws/LocalSocketClient.ts`, `InitialisationTask.ts`, `KeepaliveTask.ts` — handshake
- `src/viewer/common/ws/Keys.ts` — key generation/import (SPKI public, PKCS#8 private)
- `src/viewer/common/ws/Packet.ts` — `PacketWrapper` framing over the socket message
- `src/viewer/common/logic/fetch.ts`, `contentType.ts` — bytebin GET by key
- `src/env.ts` — default endpoints (`NEXT_PUBLIC_SPARK_BYTESOCKS_URL`, `NEXT_PUBLIC_SPARK_BYTEBIN_URL`)

Spark's Java reference implementation is `spark-common/.../ws/{ViewerSocket,ViewerSocketConnection,SamplerViewerSocket,TrustedKeyStore}.java`.

## Endpoints

| Role | Default | Notes |
|---|---|---|
| bytebin (payload store) | `https://spark-usercontent.lucko.me/` | `POST /post` → `Location: <key>`; the viewer does `GET <bytebinUrl>/<key>` |
| bytesocks (message bus) | `spark-usersockets.lucko.me` | `GET /create` → 201 + `Location: <id>` + body `{"key":"<id>"}`; then `WS /<id>` |
| viewer (URL prefix) | `https://spark.lucko.me/` | final URL is `viewerUrl + key` |

`DotSparkOptions` overrides all three; `LiveSession.ParseHost` accepts bare hosts, `ws://`/`wss://` and
`http://`/`https://` forms (plain `ws`/`http` implies an insecure bytesocks instance, used for local hubs).

## Payload transport (bytebin)

`BytebinClient.PostAsync` mirrors spark exactly, because the viewer hands the response bytes straight to
the generated parser:

```
POST <bytebin>/post
Content-Type: application/x-spark-sampler
Content-Encoding: gzip
<body: gzip(protobuf)>
```

The key comes from the `Location` header. For the first live upload the user agent is suffixed `live`
(`spark-plugin/live` in spark, `dotspark-plugin/live` here). `--save-to-file` and `dotnet` artifacts are
**not** gzipped — the file path the viewer reads (`fetchFromFile` → `new SamplerData(buf)`) expects raw
protobuf, so never gzip a `.sparkprofile`.

## Channel bootstrap

1. `GET <bytesocks>/create` → channel id (we accept either the `Location` header or the JSON body).
2. `WS <bytesocks>/<id>` via `ClientWebSocket`.
3. Build the *initial* payload **after** the channel exists, embedding
   `SocketChannelInfo{channel_id, public_key = SPKI(local RSA-2048)}`, and upload it. The viewer needs the
   server's public key out of band — that payload is the only place it exists.
4. Print `viewerUrl + key`. The user opens it; the viewer reads `channelInfo`, connects to the same
   channel, and starts the handshake.

## Message framing

Every frame is a **base64-encoded `RawPacket`** sent as a WebSocket **text** frame:

```
RawPacket { version = 1, public_key = <bytes, server frames leave this empty>,
            signature = RSASSA-PKCS1-v1_5/SHA-256(message) with the sender's private key,
            message = PacketWrapper bytes }
```

Frame-type caveat (accounts for the only interop guess in this module): bytesocks forwards the raw
payload bytes to other sockets and the server implementation sends them back as a byte array, so the
frame type the viewer sees is not guaranteed to be text. `BytesocksClient.DecodeFrame` therefore treats
*every* payload as base64 ASCII regardless of the frame type, and `SocketClient.ts` on the viewer side
receives base64 in `e.data` either way. Do not "fix" this by switching to binary frames.

## Handshake and steady state

| Direction | Packet | Behaviour |
|---|---|---|
| viewer → server | `ClientConnect{client_id, description}` | signed with the viewer's key; `public_key` present |
| server → viewer | `ServerConnectResponse{client_id, state, settings, last_payload_id}` | `ACCEPTED` if the key is trusted **and** the signature verifies; `UNTRUSTED` + the key is remembered as pending; `REJECTED` if the session is closed. `settings = {sampler_interval: 60, statistics_interval: 10}` |
| viewer → server | `ClientPing{ok, data}` | echoed back |
| server → viewer | `ServerPong{ok, data}` | `ok = !closed`, `data` echoed (the viewer measures latency from it) |
| server → viewer | `ServerUpdateSamplerData{payload_id}` | after each re-upload (every window rotation in spark; every publish tick here) |
| server → viewer | `ServerUpdateStatistics{platform, system, metrics}` | dashboard refresh |

Trust model (`TrustedKeyStore`, persisted next to the artifacts as `dotspark-trust.json`): the local RSA
keypair plus the set of trusted remote SPKI keys and a `clientId → pending SPKI` map. Untrusted clients are
answered `UNTRUSTED` and must be approved out of band (`LiveSession.TrustClient`/`PendingClients`), which
sends `ServerConnectResponse{state: ACCEPTED}` to the live socket — the same flow as spark's
`/spark profiler trust-viewer --id <id>`.

Timeouts (spark's numbers, kept): 60 s for the first client to appear, then a ping at least every 30 s or
the socket is closed.

## Failure modes

| Symptom | Cause | Handling |
|---|---|---|
| no viewer URL | bytesocks `/create` failed (offline, rate limited) | `StartLiveAsync` throws; CLI prints "live session unavailable" and keeps the file artifacts |
| payload uploaded but viewer shows nothing | the payload was published **before** the channel existed, so it carries no `SocketChannelInfo` | publish the initial payload through `LiveSession.PublishSamplerAsync` (which embeds the channel info) |
| viewer connects and immediately disconnects | server frames signed with a key that does not match `channel_info.public_key` | always sign with `TrustedKeyStore.LocalKey`, never with a per-connection key |
| `UNTRUSTED` loop | the client's key changed between sessions (viewer clears local storage) | approve the new pending id |
| frames silently dropped | client sent a malformed/oversized frame | `ViewerSocket.OnText` swallows parse/RSA failures (untrusted input must not disturb the session) |

## Test coverage

`test/DotSpark.Tests/ViewerProtocolTests.cs` drives the real `ViewerSocket` through a fake
`IViewerTransport` and asserts: untrusted → pending → `ACCEPTED`, ping echo, sampler-update push,
every server frame verifies against the channel public key exactly as `SocketClient.ts` does, tampered
signatures are rejected, bytebin/bytesocks response shapes, and trust-store persistence across reopen.

Not covered yet (no upstream-compatible bytesocks on this machine): a real WebSocket round trip and a
real bytebin `POST`. Both are transport-only concerns — the packet layer, crypto and state machine are
covered above.
