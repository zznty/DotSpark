# 11 — Verification

How each contract in this repo is proven. Everything here is a test in `test/DotSpark.Tests`
(`MSTest`, `net10.0`, references `DotSpark.Common` + `DotSpark.Profiler.Abstractions`) or a command run by
CI. Nothing here asserts that code *exists*; every test asserts observable behaviour against an external
artefact (the upstream protos, the viewer's decoding rules, the benchmark's manifest).

## 0. Commands

| Purpose | Command |
|---|---|
| Unit + fidelity tests | `dotnet test test/DotSpark.Tests -c Release` |
| Whole suite | `dotnet test test/DotSpark.Tests -c Release` (55 tests, see §10) |
| Benchmark, self-profile | `dotnet run --project src/DotSpark.Bench -c Release -- --ticks 1200 --self-profile --out artifacts` |
| Benchmark, attach path | `dotnet run --project src/DotSpark.Bench -c Release -- --ticks 100000 --hold` + `dotnet run --project src/DotSpark.Cli -c Release -- collect --duration 30 --pid <bench-pid>` |
| End-to-end artifact assertions | `dotnet test test/DotSpark.Tests -c Release --filter Category=EndToEnd` (runs the bench itself via `Process`) |
| Live protocol (mock hub) | `dotnet test test/DotSpark.Tests -c Release --filter Category=LiveProtocol` |

`Category` is an `[TestCategory]` attribute value. Tests tagged `EndToEnd`/`LiveProtocol` require a writable
temp dir and loopback sockets; they must be runnable on Linux CI without root (perfmap is enabled in-process,
never via `perf_event_open`).

## 1. Spark field-number fidelity

Two layers.

### 1.1 Descriptor assertions (always run)

`Google.Protobuf` exposes the generated descriptors; the test walks `Descriptor.Fields.InFieldNumberOrder()`
and compares against this table. Any renumbering, type change, or label change fails. Field **names** are also
asserted for the messages the viewer reads by name in its own (older) proto copy.

`SamplerData` (`spark_sampler.proto`):

| # | Field | Type | Label |
|---|---|---|---|
| 1 | `metadata` | `SamplerMetadata` | singular |
| 2 | `threads` | `ThreadNode` | repeated |
| 3 | `class_sources` | `map<string,string>` | map |
| 4 | `method_sources` | `map<string,string>` | map |
| 5 | `line_sources` | `map<string,string>` | map |
| 6 | `time_windows` | `int32` | repeated |
| 7 | `time_window_statistics` | `map<int32,WindowStatistics>` | map |
| 8 | `channel_info` | `SocketChannelInfo` | singular |

`SamplerMetadata`: 1 `creator`, 2 `start_time` (int64), 3 `interval` (int32), 4 `thread_dumper`, 5
`data_aggregator`, 6 `comment` (string), 7 `platform_metadata`, 8 `platform_statistics`, 9
`system_statistics`, 10 `server_configurations` (map), 11 `end_time` (int64), 12 `number_of_ticks` (int32),
13 `sources` (map), 14 `extra_platform_metadata` (map), 15 `sampler_mode` (enum EXECUTION=0, ALLOCATION=1),
16 `sampler_engine` (enum JAVA=0, ASYNC=1), 17 `sampler_engine_version` (string), 18 `metrics`.

`SamplerMetadata.ThreadDumper`: 1 `type` (ALL=0, SPECIFIC=1, REGEX=2), 2 `ids` (repeated int64), 3 `patterns`
(repeated string). `SamplerMetadata.DataAggregator`: 1 `type` (SIMPLE=0, TICKED=1), 2 `thread_grouper`
(BY_NAME=0, BY_POOL=1, AS_ONE=2), 3 `tick_length_threshold` (int64), 4 `number_of_included_ticks` (int32).

`ThreadNode`: 1 `name` (string), 2 **reserved** (`time`), 3 `children` (repeated `StackTraceNode`), 4 `times`
(repeated double), 5 `children_refs` (repeated int32).

`StackTraceNode`: 1, 2 **reserved** (`time`, `children`), 3 `class_name`, 4 `method_name`, 5
`parent_line_number` (int32), 6 `line_number` (int32), 7 `method_desc` (string), 8 `times` (repeated double),
9 `children_refs` (repeated int32).

`HeapData` / `HeapMetadata` / `HeapEntry` (`spark_heap.proto`): `HeapData` 1 `metadata`, 2 `entries`
(repeated). `HeapMetadata` 1 `creator`, 2 `platform_metadata`, 3 `platform_statistics`, 4
`system_statistics`, 5 `generated_time` (int64), 6 `server_configurations` (map), 7 `sources` (map), 8
`extra_platform_metadata` (map), 9 `metrics`. `HeapEntry` 1 `order` (int32), 2 `instances` (int32), 3 `size`
(int64), 4 `type` (string).

`HealthData` (`spark.proto`): 1 `metadata`, 2 `time_window_statistics` (map<int32,WindowStatistics>), 3
`channel_info`. `HealthMetadata`: 1 `creator`, 2 `platform_metadata`, 3 `platform_statistics`, 4
`system_statistics`, 5 `generated_time`, 6 `server_configurations`, 7 `sources`, 8 `extra_platform_metadata`,
9 `metrics`.

`PlatformMetadata`: 1 `type` (SERVER=0, CLIENT=1, PROXY=2, APPLICATION=3), 2 `name`, 3 `version`, 4
`minecraft_version`, 5/6 **reserved**, 7 `spark_data_version` (int32), 8 `brand`, 9 `spark_version` (string).
The **viewer's** copy (`/tmp/spark-viewer/proto/spark.proto`) declares field 7 as `int32 sparkVersion` and has
no field 9; the version gate is `metadata.platform.sparkVersion >= 2`
(`src/viewer/sampler/components/Sampler.tsx`), so field 7 must be `2` (`SparkMetadataBuilders.DataVersion`).

`WindowStatistics`: 1 `ticks` (int32), 2 `cpu_process`, 3 `cpu_system`, 4 `tps`, 5 `mspt_median`, 6
`mspt_max` (doubles), 7 `players`, 8 `entities`, 9 `tile_entities`, 10 `chunks` (int32), 11 `start_time`
(int64), 12 `end_time` (int64), 13 `duration` (int32).

`SystemStatistics`: 1 `cpu`, 2 `memory`, 3 `gc` (map<string,Gc>), 4 `disk`, 5 `os`, 6 `java`, 7 `uptime`
(int64), 8 `net` (map), 9 `jvm`. `SystemStatistics.Cpu`: 1 `threads` (int32), 2 `process_usage`, 3
`system_usage`, 4 `model_name`; `Usage`: 1 `last1m`, 2 `last15m` (double). `SystemStatistics.Memory`: 1
`physical`, 2 `swap`; `MemoryPool`: 1 `used`, 2 `total` (int64). `SystemStatistics.Gc`: 1 `total` (int64), 2
`avg_time`, 3 `avg_frequency` (double). `SystemStatistics.Os`: 1 `arch`, 2 `name`, 3 `version`. `Jvm`: 1
`name`, 2 `vendor`, 3 `version`.

`PlatformStatistics`: 1 `memory`, 2 `gc` (map), 3 `uptime` (int64), 4 `tps`, 5 `mspt`, 6 `ping`, 7
`player_count` (int64), 8 `world`, 9 `online_mode` (UNKNOWN=0, OFFLINE=1, ONLINE=2). `PlatformStatistics.Memory`:
1 `heap`, 2 `non_heap`, 3 `pools` (repeated), 4/5/6 `alloc_bps_last1m/5m/15m`; `MemoryPool`: 1 `name`, 2
`usage`, 3 `collection_usage`. `Tps`: 1 `last1m`, 2 `last5m`, 3 `last15m` (double), 4 `game_target_tps`
(int32). `Mspt`: 1 `last1m`, 2 `last5m`, 3 `game_max_ideal_mspt` (int32). `Ping`: 1 `last15m`.
`WorldStatistics`: 1 `total_entities` (int32), 2 `entity_counts` (map), 3 `worlds`, 4 `game_rules`, 5
`data_packs`.

`Metrics`: 1 `tps` (`DoubleMetricSeries`), 2 `tick_duration` (`AveragesMetricSeries`), 3
`cpu_usage_process`, 4 `cpu_usage_system`, 5 `memory_usage_heap`, 6 `memory_usage_non_heap`, 7
`memory_allocation` (DoubleMetricSeries), 8 `world_info` (`WorldInfoMetricSeries`), 9 `player_ping`
(`AveragesMetricSeries`). Series shape: 1 `start_timestamp_ms` (int64), 2 `timestamp_deltas_ms` (repeated
uint32), 3 `values`. `WorldInfoMetricSeries.Values`: 1 `players`, 2 `entities`, 3 `tile_entities`, 4 `chunks`.
`MemoryUsage`: 1 `used`, 2 `committed`, 3 `init`, 4 `max` (int64). `RollingAverageValues`: 1 `mean`, 2 `max`,
3 `min`, 4 `median`, 5 `percentile95` (double).

`RawPacket` (`spark_ws.proto`): 1 `version` (int32), 2 `public_key` (bytes), 3 `signature` (bytes), 4
`message` (bytes). `PacketWrapper` oneof: 1 `server_pong`, 2 `server_connect_response`, 3
`server_update_sampler`, 4 `server_update_statistics`, 10 `client_ping`, 11 `client_connect`. `ServerPong`: 1
`ok` (bool), 2 `data` (int32). `ServerConnectResponse`: 1 `client_id`, 2 `state` (ACCEPTED=0, UNTRUSTED=1,
REJECTED=2), 3 `settings`, 4 `last_payload_id`; `Settings`: 1 `statistics_interval` (int32), 2
`sampler_interval` (int32). `ServerUpdateSamplerData`: 1 `payload_id`. `ServerUpdateStatistics`: 1
`platform`, 2 `system`, 3 `metrics`. `ClientConnect`: 1 `client_id`, 2 `description`. `ClientPing`: 1 `ok`,
2 `data`.

`CommandSenderMetadata`: 1 `type` (OTHER=0, PLAYER=1), 2 `name`, 3 `unique_id`. `PluginOrModMetadata`: 1
`name`, 2 `version`, 3 `author`, 4 `description`, 5 `builtin`. `SocketChannelInfo`: 1 `channel_id` (string),
2 `public_key` (bytes).

### 1.2 Upstream text comparison — **not implemented**

No test reads the upstream tree and there is no `SPARK_UPSTREAM_PROTO_DIR` switch; this is the one gap in the
field-number guard. What is enforced today is the descriptor table in §1.1
(`SparkFormatTests.FieldNumbersMatchUpstreamWireContract`), which pins every message/field number the exporter
touches to the values transcribed from upstream (54 assertions). The cheap addition, if a second opinion is
wanted, is a test that parses `Proto/*.proto` text into `(message, field, number, type)` triples and compares
them to that table — the table is the contract and must never be regenerated from our own `.proto` files (that
would make the guard circular).

## 2. Protobuf round-trip

| Test | Assertion |
|---|---|
| Sampler round-trip | `SamplerData.Parser.ParseFrom(data.ToByteArray())` byte-equal to `data` (`ByteString` equality), and re-serialisation is stable under a second pass |
| Heap / health round-trip | same for `HeapData`, `HealthData` |
| Wrapper round-trip | `PacketWrapper` for every `oneof` case (both directions: server packets and client packets) round-trips and preserves `PacketCase` |
| Map/int32-key map | `SamplerData.time_window_statistics` keys survive (negative keys and keys above `int.MaxValue`/60000 are rejected at build time, not on the wire; assert key set equality) |
| Empty message | an empty `SamplerData` serialises to zero bytes and parses back to an empty message (guards against accidental required fields in the builders) |
| Determinism | `ToByteArray()` twice on the same message yields identical bytes (no map iteration order dependence in the payloads the tests build) |

## 3. Tree and `childrenRefs` semantics

The viewer's decoder is `src/viewer/sampler/data/Preprocessing.ts` and `proto/nodes.ts`; the test port must
mirror it *including the early return*.

### 3.1 `unflatten`

```
unflatten(threadNodes):
  visit(nodes, flatArray):
    for node in nodes:
      node.children = node.childrenRefs.map(ref => flatArray[ref])
      visit(node.children, flatArray)          // same flatArray, recursed
  for threadNode in threadNodes:
    if threadNode.childrenRefs.length: visit([threadNode], threadNode.children)
```

| Contract | Consequence for the export |
|---|---|
| `ThreadNode.children` is the thread's **flat** `StackTraceNode[]` | it is not a tree; nodes appear in export order |
| Every `childrenRefs` entry is an index into that thread's flat array, for thread nodes and stack nodes alike | refs are per-thread, never global; two threads may use index 0 |
| The flat array must contain every referenced node and nothing outside `[0, flatArray.length)` | an out-of-range ref yields `undefined` in the viewer, which surfaces as a `TypeError` when the node map is walked |
| `visit` is skipped entirely when `childrenRefs.length == 0` (a thread with no samples) | an empty thread node is legal and renders as an empty thread |
| Recursion order does not matter for correctness (ids are assigned afterwards) | export may use the post-order used by `SparkDataBuilders.ExportNode` |

Test (`SamplerTreeTests.UnflattenMirrorsViewer`): build a `SamplerData` with ≥ 2 threads, ≥ 3 frames deep, and
replay `unflatten` in C#; assert (a) every `childrenRefs` value is in range, (b) the set of nodes reachable
from each thread equals exactly the thread's flat array, (c) node identities (`class_name`+`method_name`+
`method_desc`) match the expected stack paths.

### 3.2 `calculateTotalTimes` and the empty-times trap

```
calculateTotalTimes(nodes):
  for n in nodes:
    if (!n.times.length) return        // ← early RETURN, not continue
    n.time = n.times.reduce(sum)
```

| Contract | Consequence |
|---|---|
| Every node visited before the first empty-`times` node gets `time`; **the node with empty `times` and every node after it in `NodeMap.allNodes` order keeps `time === undefined`** | a single node without `times` silently breaks the flame graph from that node onwards — no error, no warning |
| `NodeMap.allNodes` order is: all `ThreadNode`s (ids `0..T-1`, input order), then every stack node in the order assigned by `assign()` (per thread: all level-1 children, then recursion into each child's subtree) | the "nodes after it" set is the id order, so the trap is order-dependent |
| Therefore every `ThreadNode` and every `StackTraceNode` MUST carry a non-empty `times` array, dense, with `length == time_windows.length` | `SparkDataBuilders.BuildSampler` emits exactly `windows.Length` doubles per node; a node is only created with `Times = new long[_capacity]` and grown on demand, so length is guaranteed by construction |

Test (`SamplerTreeTests.NoEmptyTimesTrap`): replay both `unflatten` and `calculateTotalTimes` (with the early
return) over the produced `SamplerData` and assert that **no** node ends with an undefined total, i.e. every
node's `times.length > 0` and equals `time_windows.length`. A second test builds a deliberately malformed
payload (one node with zero `times`) and asserts the port *does* reproduce the trap — proving the assertion
has teeth rather than being vacuously green.

### 3.3 Index alignment

`useTimeSelector.getTime` filters `node.times` by index `i → timeWindows[i]`, and
`RefineGraph` plots `x = time − maxTime` over `times` sorted ascending. Assertions:

* `time_windows` is sorted ascending and contiguous (`windows[i+1] == windows[i] + 1`) for a single session;
* for every window index `i`, the sum of the thread's root node times equals the thread's `times[i]` within
  1 µs of accumulated rounding (`times` are milliseconds doubles, sources are µs longs);
* the sum over `i` of all thread times equals the model's total sampled micros / 1000 within 1 %.

## 4. Viewer-contract checks

Asserted on artifacts produced by the benchmark (doc 08) and on unit fixtures.

| # | Contract | Source of truth | Test |
|---|---|---|---|
| V1 | Every id in `time_windows` has an entry in `time_window_statistics` | `useTimeSelector.getTicksInRange`/`getMillisInRange` index unguarded | `Assert.IsTrue(data.TimeWindowStatistics.ContainsKey(w))` per window |
| V2 | `duration > 0` and `start_time < end_time` for every window entry | `getMillisInRange` sums `duration`; a `0` renders as an empty range | per entry |
| V3 | Unmeasured metrics are `-1`, never `0` | `RefineGraph` filters `value != -1` and `IGNORED_KEYS = [ticks,startTime,endTime,duration,msptMax]` | per entry: `tps`, `mspt_median`, `mspt_max`, `cpu_process`, `cpu_system`, and world counts are `-1` exactly when the corresponding channel was unavailable in `run.json` |
| V4 | `ClassSources` is non-empty, keys are non-empty class names, values are non-empty short module names | `SourcesMap.create` returns an empty map when all three source maps are absent; `hasSources()` then gates the sources view off (`sampler/components/Sampler.tsx` lines around `data.sources.hasSources()`) | `Assert.IsNotEmpty(data.ClassSources)` and every key/value non-empty |
| V5 | At least one stack node has a `class_name` present in `ClassSources` with a value not in `{minecraft, java}`, so `idToSource` is non-empty | `SourcesMap.create`: `idToSource.set(node.id, source)` only when `className` non-empty, source found, and source not `minecraft`/`java` | port `SourcesMap.create` and assert `hasSources() == true` |
| V6 | Every node's `times` length equals `time_windows` length | `SamplerTreeTests.NoEmptyTimesTrap` | — |
| V7 | `PlatformMetadata.spark_data_version == 2` | viewer version gate (`sparkVersion >= 2`) | all three artifacts |
| V8 | `ThreadNode.name` non-empty | `ThreadNode.name` is the flat/thread-list label | — |
| V9 | `interval` is the sampling interval in µs and `sampler_engine == ASYNC(1)` | viewer metadata panel | — |
| V10 | `HeapEntry.order == index + 1` and entries are ordered by `size` descending | `HeapTable` renders in stream order and prints `#{order}` | heap artifact |
| V11 | `HealthData.metadata` present and `time_window_statistics` non-empty | `health/HealthData.ts` dereferences `metadata!` | health artifact |
| V12 | `SocketChannelInfo.channel_id` non-empty and `public_key` is a 2048-bit SPKI (`RSAPublicKey` SEQUENCE with `modulusLength == 2048` when re-imported via `RSA.ImportSubjectPublicKeyInfo`) | viewer `importPublicKey(channel.publicKey, ['verify'])` with `RSASSA-PKCS1-v1_5`/SHA-256 | live artifact |
| V13 | `sources` map keys are the lowercased source names | spark lowercases (`SparkMetadata.writeTo`: `source.getName().toLowerCase(Locale.ROOT)`) | [low impact] assert case-insensitively for now; the viewer only reads the values |
| V14 | `time_windows.length > 1` → refine graph enabled; the `long` bench scenario must produce ≥ 2 windows | `useTimeSelector.supported = timeWindows.length > 1` | bench `long` scenario |
| V15 | No exported `StackTraceNode` carries `line_number < 0` or `parent_line_number < 0`; unknown lines are written as `0` (proto3 default, i.e. left unset) | spark's exporter only calls `setLineNumber`/`setParentLineNumber` when the value is `>= 0` (`JavaNodeExporter.export`); the viewer's `tree/LineNumber.tsx` renders `parentLineNumber` behind a truthiness test and `-1` is truthy in JS, so `-1` renders `:-1` on every frame | assert `>= 0` for both fields on every node of every bench artifact. Today `SparkDataBuilders.ExportNode` writes `ParentLineNumber = -1` unconditionally and passes `LineNumber` straight through — this test pins the fix |

## 5. Live protocol

All framing facts are from `src/viewer/common/ws/*` (the *client*) and
`spark-common/src/main/java/me/lucko/spark/common/ws/*` (the reference *server*).

### 5.1 Transport

| Fact | Detail |
|---|---|
| URL | `wss://<host>/<channelId>`; channel created by `GET https://<host>/create`, key in the `Location` header (fallback: JSON body `{"key": ...}`) — `BytesocksClient.CreateChannelAsync` |
| Frame | text frame whose UTF-8 payload is the **base64** of `RawPacket` bytes (spark server: `Base64.getEncoder().encodeToString(packet.toByteArray())`; viewer: `base64Decode(e.data)` then `RawPacket.fromBinary`) |
| Payload | bytesocks re-sends raw payload bytes, so frame type is not trusted — always treat as base64 text |
| Version | `RawPacket.version == 1`; the viewer throws on any other value (`SocketClient.VERSION = 1`) |

### 5.2 Server packets (signed)

Every server packet is signed with the channel private key; the viewer verifies with the public key from
`SocketChannelInfo.public_key` (SPKI, RSA-2048, `RSASSA-PKCS1-v1_5`/`SHA-256`) and **silently drops** a packet
whose signature fails. Therefore a mock-hub test must verify the signature, not just decode it.

| Packet | Test |
|---|---|
| `ServerConnectResponse{client_id, state, settings, last_payload_id}` | respond to `ClientConnect` with `client_id` echoed verbatim (the viewer's `InitialisationTask` ignores responses whose `clientId` differs), `state = UNTRUSTED (1)` on first contact, then `state = ACCEPTED (0)` after `ViewerSocket.TrustClient(clientId)`; `settings.sampler_interval = 60`, `settings.statistics_interval = 10` (60 s window / 10 s stats, matching `ProfilingWindowUtils.WINDOW_SIZE_SECONDS` and `Metrics.INTERVAL_MILLIS`); `last_payload_id` only when a payload was already published |
| `ServerPong{ok, data}` | answer `ClientPing{ok=true, data=N}` with `data = N` verbatim (the viewer matches pings by `serverPong.data`); `ok=false` means "server closing" and makes the viewer disconnect and stop listening |
| `ServerUpdateSamplerData{payload_id}` | triggers `fetchUpdatedData(payloadId)` in `sampler/hooks/useSocketBindings.ts` |
| `ServerUpdateStatistics{platform, system, metrics}` | replaces `platformStatistics`/`systemStatistics`/`metrics` in the viewer's metadata and preserves `world` from the previous metadata (`...platform, world: metadata.platformStatistics?.world`) — the test asserts the server sends `world` on every update or the viewer loses it |

### 5.3 Mock hub

`test/DotSpark.Tests/Live/MockBytesocksHub.cs`: a `TcpListener` on `127.0.0.1:0` speaking the WebSocket
handshake by hand (HTTP `GET /create` → `302`/`200` with `Location: /<key>`; `GET /<key>` → `101` with
`Sec-WebSocket-Accept`), then frames in both directions. It must:

1. accept a client-side `ClientWebSocket` (used by `BytesocksClient`) and the test's own viewer-side socket
   simultaneously, and forward text frames between sockets in the channel without echoing to the sender;
2. expose `LastTextFrame` so the test can decode exactly what `ViewerSocket` sent;
3. be able to send a malicious frame (bad version, bad signature, non-base64) to assert the viewer-side
   decoder drops it without throwing.

`test/DotSpark.Tests/Live/ViewerSideVerifier.cs` acts as a minimal viewer: it generates an RSA-2048 keypair
(`SparkCrypto.CreateKeyPair`), sends `ClientConnect{clientId, description}` as base64 `RawPacket`, verifies the
server's signatures with the SPKI key from `BuildChannelInfo()`, and drives ping/pong.

### 5.4 Test matrix

| Test | Assertion |
|---|---|
| `ChannelInfoIsSpki2048` | `BuildChannelInfo().PublicKey` re-imports via `RSA.ImportSubjectPublicKeyInfo` and reports `KeySize == 2048` |
| `RawPacketFraming` | the text frame the hub receives is valid base64; `RawPacket.Parser.ParseFrom` yields `version == 1`, non-empty `signature`, non-empty `message`; `SparkCrypto.Verify(localPublicKey, message, signature)` is true |
| `ClientConnectUntrustedThenTrusted` | first `ServerConnectResponse.state == Untrusted` and `Settings.SamplerInterval == 60`, `Settings.StatisticsInterval == 10`; after `TrustClient(clientId)` the response is `Accepted` with the same `client_id` and carries `last_payload_id` when set |
| `PingPongEchoesData` | `ClientPing{data = 12345}` → `ServerPong{ok = true, data = 12345}`; a subsequent `Close()` emits `ServerPong{ok = false}` |
| `UpdateSamplerCarriesPayloadId` | `SendSamplerUpdateAsync("abc")` delivers `ServerUpdateSampler.payload_id == "abc"` |
| `UpdateStatisticsPreservesWorld` | `SendStatisticsAsync(...)` packet decodes and its `platform` carries the world statistics (V-test for the viewer's merge behaviour) |
| `BadSignatureIsDropped` | a `RawPacket` with a flipped signature byte is ignored by the viewer-side decoder and produces no response |
| `UnknownPacketCaseIgnored` | a `PacketWrapper` with no `oneof` case set is ignored (server side: `switch (wrapper.PacketCase)` default does nothing) |

## 6. Symbolication

| Test | Assertion |
|---|---|
| `PerfMapLineFormats` | the parser accepts `%p %zx name` lines with and without a tier suffix (`[OptimizedTier1OSR]`, `[QuickJitted]`, `[PreJit-cold]`), rejects blank lines, `#` comments, zero-size entries, truncated lines, non-hex addresses |
| `PerfMapManagedName` | `[System.Private.CoreLib] System.String::Concat(System.String, System.String)` → `Module = "System.Private.CoreLib"`, `ClassName = "System.String"`, `MethodName = "Concat"`, `MethodDesc = "(System.String, System.String)"`, `Kind = Jit`; a generic declaring type (`Ns.List\`1[System.Int32]::Add(T)`) does not lose its assembly tag |
| `PerfMapInterpreterFallback` | `[Interpreter] foo` (no `::`) resolves with `Kind = Native` and `MethodName` preserved |
| `PerfMapRangeExactness` | an IP one byte past `start + size` does **not** resolve via perfmap (falls through to the next resolver) |
| `ElfDynsymFixture` | a hand-built ELF64 with a `r--` PT_LOAD at `p_vaddr = 0` and a `r-x` PT_LOAD at `p_vaddr = 0x1000` resolves an IP in the exec segment through both anchors; a symbol table address more than 16 MiB below the IP does not resolve |
| `NativeModuleMapParsing` | `/proc/self/maps` lines: exec mapping kept, private read-only mapping kept, shared/writable/anonymous/`[heap]` dropped, same-path ranges merged into one `Base..End` |
| `ChainOrderWins` | with a table returning `MethodName = "exact"` placed before a resolver returning `"fuzzy"`, `Resolve` returns `exact`; with the fuzzy resolver first it wins — the order is data, not luck |
| `ChainNeverThrows` | a resolver that throws `InvalidOperationException` is skipped and the next resolver answers; a chain whose only resolver throws returns `SymbolResult.Unknown(ip)` |
| `UnknownShape` | `UnknownSymbolResolver` returns `MethodName == $"0x{ip:X16}"`, `LineNumber == -1`, `Kind == Unknown`, `Resolver == "unknown"`, and `true` |
| `FrameBridge` | `SymbolicatedFrameFactory.Create` maps `Kind` to `FrameCategory` and copies all five name/line fields; `Frame.Source` falls back to the category label only when `Module` is empty |
| End-to-end | doc 08 A3: `run.json.expected.managedFrameRatio` holds for the `steady` scenario |

## 7. Heap and health

| Test | Assertion |
|---|---|
| `SparkFormatTests.HeapAndHealthArtifactsCarryMetadataAndEntries` | `BuildHeap` entries are ranked `order = 1..n` with the given counts/sizes/types; `HeapMetadata`/`HealthMetadata` carry `platform_metadata` (with `spark_data_version = 2`) and both re-parse through the generated parser |
| `SparkFormatTests.SamplerExportPreservesTreeWindowsAndViewerInvariants` | window maps agree with `time_windows`; every id has statistics with `duration > 0` |

Verified outside the unit suite (throwaway parsers; artifacts under `artifacts/ipc/`): `dotspark-ipc heap --gcdump`
produced 263 entries / 989 695 instances / 65 520 944 bytes, and a second run matched `dotnet-gcdump report`'s
`GC Heap bytes` **bit-for-bit**; `heap --pid` (ClrMD live attach) produced 190 ranked entries whose top entries
(System.Byte[], System.String, probe type) match the target's allocation pattern; `heap --dump` produced 245
entries from a core dump.

Not covered: no unit test parses a `.gcdump` or walks a live heap. A ClrMD walk of the test host's own heap is
deliberately avoided (`suspend: true` on self can deadlock), so any future test must spawn a child process.

## 8. Benchmark end-to-end

`DotSpark.Bench` **is** the harness: it asserts its own invariants in-process and exits non-zero when they fail,
so the evidence is the printed run summary rather than a separate test project (`BenchRunTests.cs`, `run.json`,
`--seed` and `--self-profile` never existed; the bench's real flags are design/08 §5).

Asserted on every `--collect` run: exit 0 only if samples > 1000, managed methods > 100, the written
`.sparkprofile` re-parses as `SamplerData` with non-empty `time_windows` and a statistics entry for every id, and
(for the stall scenario) the maximum tick duration is within 15% of `--stall-ms`.

Background/ring mode (design/08 §10, R1–R5) adds per-snapshot assertions: parseable `SamplerData`,
`0 < retained windows <= cap`, sample count strictly increasing between snapshots, node count not strictly
increasing once rotation is observed, and ticks > 0 in the newest window.

Recorded evidence (raw output in the design/08 acceptance table and this session's log):

| Run | Result |
|---|---|
| `--ticks 600 --collect` | 466 201 samples, 4 399 managed methods, 283 535-byte profile; `ticks 306 + 294 = 600`; `tps 20.10`; max tick = the 300.8 ms stall |
| `--ticks 400 --background --retain 60 --snapshot-every 5` | 4 snapshots; samples 47 254 → 124 456 → 211 299 → 292 034 (strictly increasing: snapshots do not interrupt collection) |
| `--background --retain 2 --snapshot-every 45 --duration 200` | retained windows exactly 2 throughout; nodes 2629 → 1205 → 1271 → 1029 → 839 (eviction working); newest window ticks 93 |
| CLI attach, `--retain 2 --snapshot-every 30 --duration 170` | retained ≤ 2 windows; nodes 657 → 1251 → 1264 → 646 → 655 (drop at eviction); 2 978 719 samples, 1.3 % dropped |

## 9. Not covered here

| Area | Where |
|---|---|
| Profiler sidecar callbacks, COM contract, `COR_PRF_MONITOR` mask, load ordering | `design/02-profiler-sidecar.md` (its own validation plan) |
| Attach/executor permission matrix, container constraints, dump staging | `design/03-ipc-attach-executor.md` |
| EventPipe session providers/keywords/buffer sizes, in-process counter mapping | `design/01-collection.md` |
| Viewer round-trip through bytebin, RSA trust store persistence, SparkViewer end-to-end in a browser | `design/06-live-viewer-protocol.md` |
| SE in-game smoke test (Windows, manual) | `design/09-se-integration.md` §10 |

## 10. Test inventory (what actually exists)

`dotnet test test/DotSpark.Tests -c Release` — **68 tests**, 0 warnings (warnings are errors). This table is the
map from subsystem to suite, and it is the list to extend.

| Suite | Covers |
|---|---|
| `SparkFormatTests` | field-number/wire contract for every message the exporters touch (the enforced part of §1), sampler tree↔window invariants (§3.3, §4), heap/health metadata, thread grouping, tick filter |
| `ViewerProtocolTests` | RSA key/signature round-trip, `RawPacket` framing exactly as `SocketClient.ts` decodes it, `ViewerSocket` state machine (untrusted → pending → accepted, ping echo, sampler-update push), tampered-signature rejection, trust-store persistence (§5) |
| `Symbolication/*` | perfmap parsing including tier suffixes, ELF dynsym against a real `.so`, module map, managed table, chain ordering and fallback |
| `SidecarBundleTests` | profiler identity (GUID, library name), RID mapping, bundled-library discovery under `runtimes/<rid>/native/`, missing-path and dead-pid attach failures |
| `RingBufferTests` | exact-N retention, leaf/thread eviction when a window leaves the ring, export after pruning (windows, statistics, surviving time), `RetainedWindowCount` bound |
| `CompatSchemaTests` | the frozen compat schema vs the extended one: identical field numbers for every shared field (incl. nested types), extension appended only, upstream-visible bytes are a prefix, known projection byte-identical (design/12 §3) |
| `TimelineModelTests` | pulse attribution to the tick **period** vs the measured **body**, per-tick bands vs timestamped pauses (no double counting), `idle_ms` partition, union dedupe across sources, residual + violation reporting, nesting counted once, padding for late-discovered series, retention, flow percentiles (design/12 §0–§1) |

Deliberately not unit-tested (verified by hand, evidence recorded in the subsystem doc): live EventPipe collection,
live ClrMD heap walks, the real bytebin/bytesocks round trip, and the SE plugin (needs Windows + the launcher).
