using CringePlugins.Config;
using DotSpark.Game;
using NLog;

namespace DotSpark.Se;

internal sealed class Profiler(IGameAdapter adapter, ConfigReference<SeConfig> config, string artifactsDir)
    : IDisposable
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private DotSparkSession? _background;
    private DotSparkSession? _foreground;
    private Timer? _foregroundTimer;
    private DateTimeOffset? _foregroundDeadline;
    private bool _resumeBackground;
    private bool _disposed;

    public (int Windows, int Nodes, long Samples)? Ring => _background?.Ring;

    public bool HasBackground => _background is not null;

    public bool HasForeground => _foreground is not null;

    internal string ArtifactsDir => artifactsDir;

    internal DateTimeOffset? ForegroundDeadline => _foregroundDeadline;

    internal DotSparkSession? Active => _foreground ?? _background;

    public void AttachBackground()
    {
        if (_background is not null || _disposed) return;
        if (!config.Value.BackgroundProfiler)
        {
            Log.Info("background profiler disabled by config");
            return;
        }

        try
        {
            _background = Start(Options(config.Value, foreground: false), "background");
        }
        catch (Exception e)
        {
            Log.Warn(e, "background profiler failed to start; foreground runs remain available");
        }
    }

    public void StartForeground(Action<DotSparkOptions>? configure = null, TimeSpan? timeout = null)
    {
        if (_foreground is not null) return;

        _resumeBackground = _background is not null;
        StopSession(ref _background, "background");

        try
        {
            var options = Options(config.Value, foreground: true);
            configure?.Invoke(options);
            _foreground = Start(options, "foreground");
            if (timeout is { } span)
            {
                _foregroundDeadline = DateTimeOffset.UtcNow + span;
                _foregroundTimer = new Timer(_ => OnForegroundTimeout(), null, span, Timeout.InfiniteTimeSpan);
            }
        }
        catch
        {
            if (_resumeBackground)
            {
                _resumeBackground = false;
                AttachBackground();
            }

            throw;
        }
    }

    public void CancelForeground()
    {
        var session = _foreground;
        _foreground = null;
        ClearForegroundTimer();
        _resumeBackground = false;
        if (session is null)
            throw new InvalidOperationException("no foreground profile is running");

        session.Stop();
        session.Dispose();
    }

    public (string? Sampler, string? Health) StopForeground()
    {
        var session = _foreground;
        _foreground = null;
        ClearForegroundTimer();
        if (session is null)
            throw new InvalidOperationException("no foreground profile is running");
        
        try
        {
            session.Stop();
            var sampler = session.SaveSampler();
            var health = session.SaveHealth();
            Log.Info("foreground profile exported: {Sampler}", sampler);
            return (sampler, health);
        }
        finally
        {
            session.Dispose();
            if (_resumeBackground)
            {
                _resumeBackground = false;
                AttachBackground();
            }
        }
    }

    public string? TakeSnapshot()
    {
        var session = Active;
        return session is null
            ? throw new InvalidOperationException("no profile session is collecting")
            : session.TakeSnapshot();
    }

    public void StopBackground()
    {
        _resumeBackground = false;
        StopSession(ref _background, "background");
    }

    public void Dispose()
    {
        _disposed = true;
        _resumeBackground = false;
        ClearForegroundTimer();
        StopSession(ref _background, "background");
        StopSession(ref _foreground, "foreground");
    }

    private void OnForegroundTimeout()
    {
        try
        {
            StopForeground();
        }
        catch (Exception e)
        {
            Log.Warn(e, "timed foreground run failed to stop");
        }
    }

    private void ClearForegroundTimer()
    {
        _foregroundTimer?.Dispose();
        _foregroundTimer = null;
        _foregroundDeadline = null;
    }

    private DotSparkOptions Options(SeConfig config, bool foreground)
    {
        var options = new DotSparkOptions
        {
            OutputDirectory = artifactsDir,
            ServerName = Environment.MachineName,
            Background = !foreground,
            BackgroundWindows = config.BackgroundProfilerWindows,
            PruneIntervalSeconds = config.BackgroundProfilerPruneSeconds,
            EnableProfilerSidecar = config.SidecarEnabled,
        };
        if (foreground)
            options.IntervalMicros = config.ForegroundProfilerIntervalMicros;
        return options;
    }

    private DotSparkSession Start(DotSparkOptions options, string what)
    {
        var session = new DotSparkSession(adapter, options);
        try
        {
            session.Start();
            Log.Info("{What} profiler started in {Dir}", what, options.OutputDirectory);
            return session;
        }
        catch (Exception e)
        {
            session.Dispose();
            Log.Error(e, "{What} profiler failed to start", what);
            throw;
        }
    }

    private static void StopSession(ref DotSparkSession? session, string what)
    {
        using var current = session;
        session = null;
        if (current is null) return;
        
        current.Stop();
        Log.Info("{What} profiler stopped", what);
    }
}
