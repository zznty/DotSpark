using System.Collections.Concurrent;
using DotSpark.Game;

namespace DotSpark.Se;

/// <summary>Degrading view of <see cref="SeGameAdapter"/> for the collector: the adapter's game members are
/// deliberate <see cref="NotImplementedException"/> stubs, but Common reads them synchronously, so an unguarded
/// stub would take the whole session down instead of one channel.
///
/// Each member is probed and degraded to the design/09 §5 contract, recording `available`/`unavailable:
/// &lt;exception&gt;` in <see cref="ExtraMetadata"/> under <c>dotspark.channel.&lt;member&gt;</c> — the key, not
/// the placeholder value, tells a profile the channel was missing. Only the stub signature is degraded; any other
/// failure propagates, and <see cref="Dispose"/> is deliberately not forwarded (the plugin owns the shared
/// adapter instance it hands to both sessions).</summary>
internal sealed class SeChannelAdapter : IGameAdapter
{
    internal const string Available = "available";

    internal const string Unavailable = "unavailable";

    private static readonly IReadOnlyDictionary<string, string> NoConfigurations = new Dictionary<string, string>();

    private static readonly IReadOnlyList<SourceEntry> NoSources = [];

    private readonly SeGameAdapter _inner;
    private readonly ConcurrentDictionary<string, string> _metadata;
    private readonly bool _tickChannel;

    public SeChannelAdapter(SeGameAdapter inner)
    {
        _inner = inner;

        // concurrent: the collector reads the members that still throw while the UI reads ExtraMetadata
        _metadata = new ConcurrentDictionary<string, string>(ProbeMetadata(), StringComparer.Ordinal);

        // probe every member up front so the provenance table is complete even for the ones a session never reads
        Probe(nameof(KnownSources), static adapter => adapter.KnownSources, NoSources);
        Probe(nameof(CurrentTick), static adapter => adapter.CurrentTick, 0L);
        Probe(nameof(LastTickDurationMs), static adapter => adapter.LastTickDurationMs, 0.0);
        Probe(nameof(PollWorldInfo), static adapter => adapter.PollWorldInfo(), (WorldInfo?)null);
        Probe(nameof(PlayerCount), static adapter => adapter.PlayerCount, 0);
        Probe(nameof(ServerConfigurations), static adapter => adapter.ServerConfigurations, NoConfigurations);
        _tickChannel = ProbeTickChannel();
    }

    public string Name => _inner.Name;

    public string Version => _inner.Version;

    public PlatformType PlatformType => _inner.PlatformType;

    public IReadOnlyList<SourceEntry> KnownSources =>
        Probe(nameof(KnownSources), static adapter => adapter.KnownSources, NoSources);

    public long CurrentTick => Probe(nameof(CurrentTick), static adapter => adapter.CurrentTick, 0L);

    public double LastTickDurationMs =>
        Probe(nameof(LastTickDurationMs), static adapter => adapter.LastTickDurationMs, 0.0);

    /// <summary>With the game hook missing this never fires rather than throwing: the subscription must not abort <c>DotSparkSession.Start()</c>.</summary>
    public event Action<TickRecord>? TickCompleted
    {
        add
        {
            if (_tickChannel)
            {
                _inner.TickCompleted += value;
            }
        }

        remove
        {
            if (_tickChannel)
            {
                _inner.TickCompleted -= value;
            }
        }
    }

    public WorldInfo? PollWorldInfo() =>
        Probe(nameof(PollWorldInfo), static adapter => adapter.PollWorldInfo(), (WorldInfo?)null);

    public int PlayerCount => Probe(nameof(PlayerCount), static adapter => adapter.PlayerCount, 0);

    public IReadOnlyDictionary<string, string> ServerConfigurations =>
        Probe(nameof(ServerConfigurations), static adapter => adapter.ServerConfigurations, NoConfigurations);

    public IReadOnlyDictionary<string, string> ExtraMetadata => _metadata;

    public void Dispose()
    {
    }

    private T Probe<T>(string member, Func<SeGameAdapter, T> read, T fallback)
    {
        var key = Key(member);
        try
        {
            var value = read(_inner);
            _metadata[key] = Available;
            return value;
        }
        catch (NotImplementedException exception)
        {
            _metadata[key] = Describe(exception);
            return fallback;
        }
    }

    /// <summary>Seeds the metadata with the adapter's own entries, degrading a throwing accessor to an empty map so a stubbed member cannot abort session construction.</summary>
    private Dictionary<string, string> ProbeMetadata()
    {
        try
        {
            var entries = new Dictionary<string, string>(_inner.ExtraMetadata, StringComparer.Ordinal);
            entries[Key(nameof(ExtraMetadata))] = Available;
            return entries;
        }
        catch (NotImplementedException exception)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [Key(nameof(ExtraMetadata))] = Describe(exception)
            };
        }
    }

    private bool ProbeTickChannel()
    {
        Action<TickRecord> probe = static _ => { };
        try
        {
            _inner.TickCompleted += probe;
            _inner.TickCompleted -= probe;
            _metadata[Key(nameof(TickCompleted))] = Available;
            return true;
        }
        catch (NotImplementedException exception)
        {
            _metadata[Key(nameof(TickCompleted))] = Describe(exception);
            return false;
        }
    }

    /// <summary>The stub message names the Space Engineers hook to install, so it is the value a profile records for a missing channel.</summary>
    private static string Describe(NotImplementedException exception) =>
        $"{Unavailable}: {exception.GetType().Name}: {exception.Message}";

    private static string Key(string member) => $"dotspark.channel.{char.ToLowerInvariant(member[0])}{member[1..]}";
}
