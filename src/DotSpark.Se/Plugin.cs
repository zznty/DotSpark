using CringePlugins.Abstractions;
using CringePlugins.Config;
using Microsoft.Extensions.DependencyInjection;

namespace DotSpark.Se;

/// <summary>CringePlugins entry point; owns the profiling session lifetime, with game data reaching DotSpark only
/// through <see cref="SeGameAdapter"/>. The background ring profiler attaches in <see cref="Init"/> — once per
/// game session load, never at process start (design/09 §3). Lifecycle entry points never throw (an exception out
/// of <see cref="Init"/>/<see cref="Update"/> is fatal for the plugin); failures surface through <see cref="LastError"/>.</summary>
public sealed class Plugin : IPluginWithServices
{
    private const long LivePublishIntervalMs = 10_000;

    private readonly Lock _gate = new();
    private readonly Lazy<string> _pluginDirectory = new(ResolvePluginDirectory);
    private ConfigReference<SeConfig>? _configReference;
    private SeGameAdapter? _adapter;
    private SeChannelAdapter? _channels;
    private DotSparkSession? _background;
    private DotSparkSession? _foreground;
    private bool _backgroundSuspended;
    private long _lastPublishTicks;

    /// <summary>Last failure observed by a lifecycle entry point; cleared by the next successful one.</summary>
    public string LastError { get; private set; } = string.Empty;

    /// <summary>Retained history of the background ring, <c>(Windows, Nodes, Samples)</c>; null while it is not collecting (the read may race a stop).</summary>
    public (int Windows, int Nodes, long Samples)? Ring => _background?.Ring;

    public bool BackgroundRunning => _background is not null;

    public bool ForegroundRunning => _foreground is not null;

    public static void RegisterServices(IServiceCollection services) =>
        services.AddSingleton<SeGameAdapter>();

    public void Init(IPluginContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        try
        {
            _adapter = (SeGameAdapter)context.GetRequiredService(typeof(SeGameAdapter));
            _channels = new SeChannelAdapter(_adapter);
            _configReference = ResolveConfig(context);
            OnSessionLoad();
        }
        catch (Exception exception)
        {
            LastError = $"init failed: {exception.Message}";
        }
    }

    /// <summary>Attaches the background ring profiler (<c>Background = true</c>, so it never exports by itself;
    /// config-driven retention; bundled sidecar; artifacts under the plugin directory); idempotent.</summary>
    public void OnSessionLoad()
    {
        lock (_gate)
        {
            StartBackgroundLocked();
        }
    }

    /// <summary>Starts a user-started foreground profile, stopping the background profiler first (spark parity:
    /// its retained history is gone, so snapshot it first); the run exports itself, see <see cref="StopProfilerAndExport"/>.</summary>
    public void StartProfiler()
    {
        lock (_gate)
        {
            if (_foreground is not null || _channels is null)
            {
                return;
            }

            _backgroundSuspended = _background is not null;
            StopBackgroundLocked();

            var config = Config();
            _foreground = TryStart(_channels, BuildOptions(config, foreground: true), "foreground profiler");
            if (_foreground is null)
            {
                ResumeBackgroundLocked();
            }
        }
    }

    /// <summary>Stops the foreground profile, writes the spark artifacts for the finished run and resumes the
    /// background profiler <see cref="StartProfiler"/> suspended; the paths come back empty when nothing was written.</summary>
    public void StopProfilerAndExport(out string samplerPath, out string healthPath)
    {
        DotSparkSession? session;
        lock (_gate)
        {
            session = _foreground;
            _foreground = null;
        }

        samplerPath = string.Empty;
        healthPath = string.Empty;

        if (session is null)
        {
            LastError = "no foreground profile is running";
            return;
        }

        try
        {
            session.Stop();
            samplerPath = session.SaveSampler();
            healthPath = session.SaveHealth();
            LastError = string.Empty;
        }
        catch (Exception exception)
        {
            LastError = $"foreground export failed: {exception.Message}";
        }
        finally
        {
            session.Dispose();
        }

        lock (_gate)
        {
            ResumeBackgroundLocked();
        }
    }

    /// <summary>Exports the collecting session's retained history without interrupting it (the background ring,
    /// or the foreground run while a user profile is in progress); the written path, or empty on failure.</summary>
    public string TakeProfile()
    {
        var session = _foreground ?? _background;
        if (session is null)
        {
            LastError = "no profile session is collecting";
            return string.Empty;
        }

        try
        {
            var path = session.TakeSnapshot();
            LastError = string.Empty;
            return path;
        }
        catch (Exception exception)
        {
            LastError = $"snapshot failed: {exception.Message}";
            return string.Empty;
        }
    }

    /// <summary>Stops the background ring profiler and discards its retained history (snapshot first via
    /// <see cref="TakeProfile"/>); idempotent, and a foreground run does not resume it.</summary>
    public void StopBackgroundProfiler()
    {
        lock (_gate)
        {
            _backgroundSuspended = false;
            StopBackgroundLocked();
        }
    }

    /// <summary>Opens the live viewer channel of the collecting session, attaching the background profiler when nothing collects; the viewer URL, or empty on failure.</summary>
    public string StartLive()
    {
        DotSparkSession session;
        lock (_gate)
        {
            if (_foreground is null)
            {
                StartBackgroundLocked();
            }

            var active = _foreground ?? _background;
            if (active is null)
            {
                LastError = "no profile session is collecting";
                return string.Empty;
            }

            session = active;
        }

        try
        {
            var url = session.StartLiveAsync().GetAwaiter().GetResult().ViewerUrl;
            LastError = string.Empty;
            return url;
        }
        catch (Exception exception)
        {
            LastError = $"live channel failed: {exception.Message}";
            return string.Empty;
        }
    }

    /// <summary>Live-statistics pump, called once per launcher frame. Never throws.</summary>
    public void Update()
    {
        var session = _foreground ?? _background;
        if (session?.Live is null)
        {
            return;
        }

        var now = System.Environment.TickCount64;
        if (now - _lastPublishTicks < LivePublishIntervalMs)
        {
            return;
        }

        _lastPublishTicks = now;
        try
        {
            session.PublishLiveAsync().GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            LastError = exception.Message;
        }
    }

    public void Dispose()
    {
        DotSparkSession? background;
        DotSparkSession? foreground;
        SeGameAdapter? adapter;
        ConfigReference<SeConfig>? config;
        lock (_gate)
        {
            background = _background;
            foreground = _foreground;
            adapter = _adapter;
            config = _configReference;
            _background = null;
            _foreground = null;
            _channels = null;
            _adapter = null;
            _configReference = null;
            _backgroundSuspended = false;
        }

        Stop(background, "background");
        Stop(foreground, "foreground");
        config?.Dispose();
        adapter?.Dispose();
    }

    private void StartBackgroundLocked()
    {
        if (_background is not null || _channels is null)
        {
            return;
        }

        var config = Config();
        if (!config.BackgroundProfiler)
        {
            return;
        }

        _background = TryStart(_channels, BuildOptions(config, foreground: false), "background profiler");
    }

    private void StopBackgroundLocked()
    {
        var session = _background;
        _background = null;
        Stop(session, "background");
    }

    private void ResumeBackgroundLocked()
    {
        if (!_backgroundSuspended)
        {
            return;
        }

        _backgroundSuspended = false;
        StartBackgroundLocked();
    }

    private void Stop(DotSparkSession? session, string what)
    {
        if (session is null)
        {
            return;
        }

        try
        {
            session.Stop();
        }
        catch (Exception exception)
        {
            LastError = $"{what} stop failed: {exception.Message}";
        }
        finally
        {
            session.Dispose();
        }
    }

    private DotSparkSession? TryStart(SeChannelAdapter channels, DotSparkOptions options, string what)
    {
        DotSparkSession? session = null;
        try
        {
            session = new DotSparkSession(channels, options);
            session.Start();
            return session;
        }
        catch (Exception exception)
        {
            session?.Dispose();
            LastError = $"{what} could not start: {exception.Message}";
            return null;
        }
    }

    private DotSparkOptions BuildOptions(SeConfig config, bool foreground)
    {
        // the artifacts and the sidecar log live here, and the attached sidecar resolves the log path in this process
        var output = Path.Combine(_pluginDirectory.Value, "dotspark");
        Directory.CreateDirectory(output);

        var options = new DotSparkOptions
        {
            OutputDirectory = output,
            ServerName = System.Environment.MachineName,
            Background = !foreground,
            BackgroundWindows = config.BackgroundProfilerWindows,
            PruneIntervalSeconds = config.BackgroundProfilerPruneSeconds,
            EnableProfilerSidecar = config.SidecarEnabled
        };

        if (foreground)
        {
            options.IntervalMicros = config.ForegroundProfilerIntervalMicros;
        }

        return options;
    }

    private SeConfig Config() => _configReference?.Value ?? SeConfig.Default;

    private static ConfigReference<SeConfig>? ResolveConfig(IPluginContext context)
    {
        try
        {
            var handler = (ConfigHandler)context.GetRequiredService(typeof(ConfigHandler));
            return handler.RegisterConfig("dotspark", SeConfig.Default);
        }
        catch (Exception)
        {
            // a host without the launcher's config service still gets the profiler, with the same defaults
            return null;
        }
    }

    private static string ResolvePluginDirectory()
    {
        var location = typeof(Plugin).Assembly.Location;
        var directory = location.Length != 0 ? Path.GetDirectoryName(location) : null;
        return string.IsNullOrEmpty(directory) ? AppContext.BaseDirectory : directory;
    }
}
