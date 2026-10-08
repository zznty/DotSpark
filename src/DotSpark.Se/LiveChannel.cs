using System.Diagnostics;
using System.Net;
using DotSpark.Viewer;
using NLog;

namespace DotSpark.Se;

internal sealed class LiveChannel(Profiler profiler)
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private const long PublishIntervalMs = 10_000;

    private long _lastPublish;
    private DateTimeOffset? _warnedPause;

    public async ValueTask<LiveSession> StartAsync()
    {
        if (!profiler.HasForeground)
            profiler.AttachBackground();
        var session = profiler.Active;
        if (session is null)
            throw new InvalidOperationException("no profile session is collecting");
        
        var liveSession = await session.StartLiveAsync();
        Log.Info("live viewer channel: {Url}", liveSession.ViewerUrl);
        return liveSession;
    }

    public async void PublishIfDue()
    {
        var session = profiler.Active;
        if (session?.Live is null) return;
        var now = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(_lastPublish, now) < TimeSpan.FromMilliseconds(PublishIntervalMs)) 
            return;
        _lastPublish = now;
        
        try
        {
            await session.PublishLiveAsync();
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var pausedUntil = session.Live?.UploadsPausedUntil;
            if (pausedUntil is not null && pausedUntil != _warnedPause)
            {
                _warnedPause = pausedUntil;
                Log.Warn("bytebin rate-limited the live upload, sampler re-uploads paused until {Until} (statistics keep flowing)", pausedUntil);
            }
        }
        catch (Exception e)
        {
            Log.Warn(e, "live publish failed");
        }
    }
}
