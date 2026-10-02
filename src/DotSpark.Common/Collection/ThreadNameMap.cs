using System.Globalization;

namespace DotSpark.Collection;

/// <summary>
/// Maps native thread ids to names. .NET's ThreadCreated event carries no name, and the sample
/// profiler identifies threads by native tid, so on Linux the names come from
/// /proc/{pid}/task/{tid}/comm (the same source ultra uses); elsewhere names degrade to "Thread {tid}".
/// </summary>
public sealed class ThreadNameMap : IDisposable
{
    private readonly int _pid;
    private readonly Dictionary<int, string> _names = [];
    private readonly Timer? _timer;
    private readonly bool _linux = OperatingSystem.IsLinux();

    public ThreadNameMap(int pid)
    {
        _pid = pid;
        Refresh();
        if (_linux)
        {
            _timer = new Timer(_ => Refresh(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        }
    }

    public void Refresh()
    {
        if (!_linux)
        {
            return;
        }

        var taskDirectory = $"/proc/{_pid}/task";
        if (!Directory.Exists(taskDirectory))
        {
            return;
        }

        lock (_names)
        {
            foreach (var directory in Directory.EnumerateDirectories(taskDirectory))
            {
                var name = Path.GetFileName(directory);
                if (!int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var tid))
                {
                    continue;
                }

                var commPath = $"{directory}/comm";
                try
                {
                    if (File.Exists(commPath))
                    {
                        _names[tid] = File.ReadAllText(commPath).Trim();
                    }
                }
                catch (IOException)
                {
                }
            }
        }
    }

    public string Get(int tid)
    {
        lock (_names)
        {
            return _names.TryGetValue(tid, out var name) ? name : $"Thread {tid}";
        }
    }

    public void Dispose() => _timer?.Dispose();
}
