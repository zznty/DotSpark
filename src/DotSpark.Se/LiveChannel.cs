using NLog;

namespace DotSpark.Se;

internal sealed class LiveChannel(Profiler profiler)
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private const long PublishIntervalMs = 10_000;

    private long _lastPublish;

    public (string? Url, string? Error) Start()
    {
        if (!profiler.HasForeground)
            profiler.AttachBackground();
        var session = profiler.Active;
        if (session is null)
            return (null, "no profile session is collecting");
        try
        {
            var url = session.StartLiveAsync().GetAwaiter().GetResult().ViewerUrl;
            Log.Info("live viewer channel: {Url}", url);
            return (url, null);
        }
        catch (Exception e)
        {
            return (null, $"live channel failed: {e.Message}");
        }
    }

    public string? PublishIfDue()
    {
        var session = profiler.Active;
        if (session?.Live is null)
            return null;
        var now = Environment.TickCount64;
        if (now - _lastPublish < PublishIntervalMs)
            return null;
        _lastPublish = now;
        try
        {
            session.PublishLiveAsync().GetAwaiter().GetResult();
            return null;
        }
        catch (Exception e)
        {
            Log.Warn(e, "live publish failed");
            return e.Message;
        }
    }
}
