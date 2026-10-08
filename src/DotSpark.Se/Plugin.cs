using CringePlugins.Abstractions;
using CringePlugins.Config;
using DotSpark.Sampling;
using Microsoft.Extensions.DependencyInjection;
using NLog;
using Sandbox.Game.World;

namespace DotSpark.Se;

public sealed class Plugin : IPluginWithServices
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private ConfigReference<SeConfig> _config = null!;
    internal Profiler? Profiler;
    internal LiveChannel? Live;
    internal SeGameAdapter? Adapter;
    internal PingStatistics? Pings;
    private IPluginContext _context = null!;
    internal static Plugin Instance = null!;

    public static void RegisterServices(IServiceCollection services) {}

    public void Init(IPluginContext context)
    {
        Instance = this;
        _context = context;
        _config = context.GetRequiredService<ConfigHandler>().RegisterConfig("dotspark", SeConfig.Default);

        OnSessionReady();
    }

    private void OnSessionReady()
    {
        try
        {
            var adapter = new SeGameAdapter(_context);
            Adapter = adapter;
            Pings = new PingStatistics(adapter.PollPings);
            SeTimelinePatches.Apply(adapter.Timeline);
            var dir = Directory.CreateDirectory("dotspark");
            Profiler = new Profiler(adapter, _config, dir.FullName);
            Live = new LiveChannel(Profiler);
            Log.Info("dotspark ready, artifacts in {Dir}", dir);
            Profiler.AttachBackground();
        }
        catch (Exception e)
        {
            Log.Error(e, "dotspark init failed");
        }
    }

    public void Update()
    {
        try
        {
            Live?.PublishIfDue();
        }
        catch (Exception e)
        {
            Log.Warn(e, "dotspark live publish failed");
        }

        try
        {
            Pings?.PollIfDue(DateTimeOffset.UtcNow);
        }
        catch (Exception e)
        {
            Log.Warn(e, "dotspark ping poll failed");
        }
    }

    public void Dispose()
    {
        SeTimelinePatches.Remove();
        Profiler?.Dispose();
        _config?.Dispose();
    }
}
