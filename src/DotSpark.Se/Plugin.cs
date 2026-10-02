using CringePlugins.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace DotSpark.Se;

/// <summary>
/// CringePlugins entry point. Owns the profiling session lifetime; game data reaches DotSpark only
/// through <see cref="SeGameAdapter"/>.
/// </summary>
public sealed class Plugin : IPluginWithServices
{
    private const long LivePublishIntervalMs = 10_000;

    private readonly Lock _gate = new();
    private readonly Lazy<string> _pluginDirectory = new(ResolvePluginDirectory);
    private SeGameAdapter? _adapter;
    private DotSparkOptions? _options;
    private volatile DotSparkSession? _session;
    private bool _running;
    private long _lastPublishTicks;

    /// <summary>Last failure observed by <see cref="Update"/>, which must never throw.</summary>
    public string LastError { get; private set; } = string.Empty;

    public static void RegisterServices(IServiceCollection services) =>
        services.AddSingleton<SeGameAdapter>();

    public void Init(IPluginContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var adapter = (SeGameAdapter)context.GetRequiredService(typeof(SeGameAdapter));
        _adapter = adapter;
        _options = new DotSparkOptions
        {
            OutputDirectory = Path.Combine(_pluginDirectory.Value, "dotspark"),
            ServerName = Environment.MachineName
        };
    }

    /// <summary>Starts collection. Idempotent while a session is running.</summary>
    public void StartProfiler()
    {
        lock (_gate)
        {
            var session = EnsureSession();
            if (_running)
            {
                return;
            }

            session.Start();
            _running = true;
        }
    }

    /// <summary>Stops collection and writes the spark artifacts for the finished run.</summary>
    public void StopProfilerAndExport(out string samplerPath, out string healthPath)
    {
        DotSparkSession session;
        lock (_gate)
        {
            session = _session ?? throw new InvalidOperationException("Profiling has not been started.");
            _session = null;
            _running = false;
        }

        try
        {
            session.Stop();
            samplerPath = session.SaveSampler();
            healthPath = session.SaveHealth();
        }
        finally
        {
            session.Dispose();
        }
    }

    /// <summary>Opens the live viewer channel and returns its URL, starting collection if needed.</summary>
    public string StartLive()
    {
        DotSparkSession session;
        lock (_gate)
        {
            session = EnsureSession();
            if (!_running)
            {
                session.Start();
                _running = true;
            }
        }

        return session.StartLiveAsync().GetAwaiter().GetResult().ViewerUrl;
    }

    public void Update()
    {
        var session = _session;
        if (session?.Live is null)
        {
            return;
        }

        var now = Environment.TickCount64;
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
        DotSparkSession? session;
        SeGameAdapter? adapter;
        lock (_gate)
        {
            session = _session;
            adapter = _adapter;
            _session = null;
            _adapter = null;
            _options = null;
            _running = false;
        }

        if (session is not null)
        {
            session.Dispose();
        }
        else
        {
            adapter?.Dispose();
        }
    }

    private DotSparkSession EnsureSession()
    {
        if (_session is { } session)
        {
            return session;
        }

        var adapter = _adapter ?? throw new InvalidOperationException("Init has not been called.");
        var options = _options ?? throw new InvalidOperationException("Init has not been called.");
        Directory.CreateDirectory(options.OutputDirectory);
        return _session = new DotSparkSession(adapter, options);
    }

    private static string ResolvePluginDirectory()
    {
        var location = typeof(Plugin).Assembly.Location;
        var directory = location.Length != 0 ? Path.GetDirectoryName(location) : null;
        return string.IsNullOrEmpty(directory) ? AppContext.BaseDirectory : directory;
    }
}
