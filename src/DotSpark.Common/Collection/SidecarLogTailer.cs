using DotSpark.Game;
using DotSpark.Sampling;

namespace DotSpark.Collection;

/// <summary>Tails the sidecar's event log so GC reasons and suspension bands reach the timeline while the run is
/// in progress. Lines are `&lt;unixMs&gt;\t&lt;kind&gt;\t&lt;detail&gt;`; unknown kinds are ignored, which keeps
/// this parser independent of sidecar versions.</summary>
/// <remarks>Bands are the pause windows the sampler cannot see: `suspend-started` → `resume-finished`, with the
/// reason deciding `gc_pause` (the GC suspended us) versus `ee_suspend` (anything else).</remarks>
public sealed class SidecarLogTailer : IDisposable
{
    private readonly TickTimelineModel _timeline;
    private readonly string _path;
    private readonly Timer? _timer;
    private readonly List<string> _gcReasons = [];
    private long _offset;
    private long _suspendStartUnixMs;
    private string _suspendReason = string.Empty;

    public SidecarLogTailer(string path, TickTimelineModel timeline, int intervalSeconds = 5)
    {
        _path = path;
        _timeline = timeline;
        if (path.Length != 0)
        {
            Poll();
            _timer = new Timer(_ => Poll(), null, TimeSpan.FromSeconds(intervalSeconds), TimeSpan.FromSeconds(intervalSeconds));
        }
    }

    /// <summary>GC reasons seen so far, in order, for the pause records the event stream could not name.</summary>
    public IReadOnlyList<string> GcReasons => _gcReasons;

    public int SuspendBands { get; private set; }

    public void Poll()
    {
        if (_path.Length == 0 || !File.Exists(_path))
        {
            return;
        }

        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length < _offset)
            {
                _offset = 0;
            }

            stream.Seek(_offset, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                _offset = stream.Position;
                Handle(line);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void Handle(string line)
    {
        var parts = line.Split('\t');
        if (parts.Length < 3 || !long.TryParse(parts[0], out var unixMs))
        {
            return;
        }

        var detail = parts[2].Trim();
        switch (parts[1])
        {
            case "gc-started":
            {
                var space = detail.IndexOf(' ');
                _gcReasons.Add(space > 0 ? detail[..space] : detail);
                break;
            }

            case "suspend-started":
                _suspendStartUnixMs = unixMs;
                _suspendReason = detail.Length != 0 ? detail : "other";
                break;

            case "resume-finished":
            case "suspend-aborted":
            {
                if (_suspendStartUnixMs == 0)
                {
                    break;
                }

                var band = _suspendReason.StartsWith("gc", StringComparison.OrdinalIgnoreCase) ? "gc_pause" : "ee_suspend";
                _timeline.AddBand(_suspendStartUnixMs, unixMs, band, PhaseKind.ProfilerEvent);
                _suspendStartUnixMs = 0;
                SuspendBands++;
                break;
            }
        }
    }

    public void Dispose() => _timer?.Dispose();
}
