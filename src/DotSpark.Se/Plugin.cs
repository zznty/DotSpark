using CringePlugins.Abstractions;
using CringePlugins.Config;
using Microsoft.Extensions.DependencyInjection;
using NLog;
using Sandbox.Game.World;

namespace DotSpark.Se;

public sealed class Plugin : IPluginWithServices
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private ConfigReference<SeConfig> _config = null!;
    private Profiler? _profiler;
    private LiveChannel? _live;
    private IPluginContext _context = null!;

    public static void RegisterServices(IServiceCollection services) {}

    public void Init(IPluginContext context)
    {
        _context = context;
        _config = context.GetRequiredService<ConfigHandler>().RegisterConfig("dotspark", SeConfig.Default);
        
        MySession.BeforeLoading += OnSessionReady;
    }

    private void OnSessionReady()
    {
        try
        {
            var adapter = new SeGameAdapter(_context);
            var dir = Directory.CreateDirectory("dotspark");
            _profiler = new Profiler(adapter, _config, dir.FullName);
            _live = new LiveChannel(_profiler);
            Log.Info("dotspark ready, artifacts in {Dir}", dir);
            _profiler.AttachBackground();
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
            _live?.PublishIfDue();
        }
        catch (Exception e)
        {
            Log.Warn(e, "dotspark live publish failed");
        }
    }

    public void Dispose()
    {
        _profiler?.Dispose();
        _config?.Dispose();
    }
}
