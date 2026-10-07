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
    private bool _resumeBackground;
    private bool _disposed;

    public (int Windows, int Nodes, long Samples)? Ring => _background?.Ring;

    public bool HasBackground => _background is not null;

    public bool HasForeground => _foreground is not null;

    internal DotSparkSession? Active => _foreground ?? _background;

    public string? AttachBackground()
    {
        if (_background is not null || _disposed)
            return null;
        if (!config.Value.BackgroundProfiler)
        {
            Log.Info("background profiler disabled by config");
            return null;
        }

        var (session, error) = Start(Options(config.Value, foreground: false), "background");
        _background = session;
        return error;
    }

    public string? StartForeground()
    {
        if (_foreground is not null)
            return null;
        _resumeBackground = _background is not null;
        StopSession(ref _background, "background");

        var (session, error) = Start(Options(config.Value, foreground: true), "foreground");
        _foreground = session;
        if (session is not null)
            return null;
        if (_resumeBackground)
        {
            _resumeBackground = false;
            AttachBackground();
        }

        return error;
    }

    public (string? Sampler, string? Health, string? Error) StopForeground()
    {
        var session = _foreground;
        _foreground = null;
        if (session is null)
            return (null, null, "no foreground profile is running");
        try
        {
            session.Stop();
            var sampler = session.SaveSampler();
            var health = session.SaveHealth();
            Log.Info("foreground profile exported: {Sampler}", sampler);
            return (sampler, health, null);
        }
        catch (Exception e)
        {
            return (null, null, $"foreground export failed: {e.Message}");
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

    public (string? Path, string? Error) Snapshot()
    {
        var session = Active;
        if (session is null)
            return (null, "no profile session is collecting");
        try
        {
            return (session.TakeSnapshot(), null);
        }
        catch (Exception e)
        {
            return (null, $"snapshot failed: {e.Message}");
        }
    }

    public string? StopBackground()
    {
        _resumeBackground = false;
        return StopSession(ref _background, "background");
    }

    public void Dispose()
    {
        _disposed = true;
        _resumeBackground = false;
        StopSession(ref _background, "background");
        StopSession(ref _foreground, "foreground");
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

    private (DotSparkSession? Session, string? Error) Start(DotSparkOptions options, string what)
    {
        DotSparkSession? session = null;
        try
        {
            session = new DotSparkSession(adapter, options);
            session.Start();
            Log.Info("{What} profiler started in {Dir}", what, options.OutputDirectory);
            return (session, null);
        }
        catch (Exception e)
        {
            session?.Dispose();
            Log.Error(e, "{What} profiler could not start", what);
            return (null, $"{what} could not start: {e.Message}");
        }
    }

    private static string? StopSession(ref DotSparkSession? session, string what)
    {
        using var current = session;
        session = null;
        if (current is null)
            return null;
        try
        {
            current.Stop();
            Log.Info("{What} profiler stopped", what);
            return null;
        }
        catch (Exception e)
        {
            Log.Error(e, "{What} profiler stop failed", what);
            return $"{what} stop failed: {e.Message}";
        }
    }
}
