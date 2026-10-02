using System.Diagnostics;
using System.Reflection;
using DotSpark.Game;

namespace DotSpark.Se;

/// <summary><see cref="IGameAdapter"/> for Space Engineers. Members that require a game hook or game data
/// throw <see cref="NotImplementedException"/> naming the hook (see <see cref="SeProfilerTargets"/>) — that is
/// deliberate; the rest are host facts readable from the launcher process without touching the game.</summary>
public sealed class SeGameAdapter : IGameAdapter
{
    private const string GameAssemblyName = "Sandbox.Game";

    private static readonly string[] GameExecutables = ["SpaceEngineersDedicated.exe", "SpaceEngineers.exe"];

    private readonly Lazy<string> _version = new(ResolveVersion);
    private readonly Dictionary<string, string> _extraMetadata;
    private bool _disposed;

    public SeGameAdapter()
    {
        _extraMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["dotspark.adapter"] = Name,
            ["dotspark.platform"] = "server",
            ["dotspark.game.version"] = Version,
            ["dotspark.plugin.version"] = PluginVersion
        };
    }

    public string Name => "Space Engineers";

    public string Version => _version.Value;

    public PlatformType PlatformType => PlatformType.Server;

    public IReadOnlyList<SourceEntry> KnownSources =>
        throw Missing(nameof(KnownSources), SeProfilerTargets.PluginRegistry);

    public long CurrentTick => throw Missing(nameof(CurrentTick), SeProfilerTargets.TickCounter);

    public double LastTickDurationMs => throw Missing(nameof(LastTickDurationMs), SeProfilerTargets.TickCounter);

    public event Action<TickRecord>? TickCompleted
    {
        add => throw Missing(nameof(TickCompleted), SeProfilerTargets.TickCounter);
        remove => throw Missing(nameof(TickCompleted), SeProfilerTargets.TickCounter);
    }

    public WorldInfo? PollWorldInfo() => throw Missing(nameof(PollWorldInfo), SeProfilerTargets.WorldCensus);

    public int PlayerCount => throw Missing(nameof(PlayerCount), SeProfilerTargets.WorldCensus);

    public IReadOnlyDictionary<string, string> ServerConfigurations =>
        throw Missing(nameof(ServerConfigurations), SeProfilerTargets.ServerConfig);

    public IReadOnlyDictionary<string, string> ExtraMetadata => _extraMetadata;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
    }

    private static NotImplementedException Missing(string member, string hook) =>
        new($"{member} requires the Space Engineers hook \"{hook}\", which this iteration does not install");

    private static string PluginVersion =>
        typeof(SeGameAdapter).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(SeGameAdapter).Assembly.GetName().Version?.ToString()
        ?? string.Empty;

    private static string ResolveVersion()
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!string.Equals(assembly.GetName().Name, GameAssemblyName, StringComparison.Ordinal))
            {
                continue;
            }

            var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrEmpty(informational))
            {
                return informational;
            }

            var fileVersion = assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
            if (!string.IsNullOrEmpty(fileVersion))
            {
                return fileVersion;
            }
        }

        foreach (var executable in GameExecutables)
        {
            var path = Path.Combine(AppContext.BaseDirectory, executable);
            if (!File.Exists(path))
            {
                continue;
            }

            var fileVersion = FileVersionInfo.GetVersionInfo(path).FileVersion;
            if (!string.IsNullOrEmpty(fileVersion))
            {
                return fileVersion;
            }
        }

        return string.Empty;
    }
}
