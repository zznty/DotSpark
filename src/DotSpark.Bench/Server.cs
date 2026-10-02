using System.Diagnostics;
using DotSpark.Game;

namespace DotSpark.Bench;

internal struct Vec3
{
    public float X;
    public float Y;
    public float Z;

    public Vec3(float x, float y, float z)
    {
        X = x;
        Y = y;
        Z = z;
    }

    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    public static Vec3 operator *(Vec3 a, float s) => new(a.X * s, a.Y * s, a.Z * s);

    public float LengthSq => X * X + Y * Y + Z * Z;
}

internal struct SimEntity
{
    public Vec3 Position;
    public Vec3 Velocity;
    public float Health;
    public int Id;
    public int Type;
}

/// <summary>Per-tick small object graph: deliberate allocation so the sampler sees GC churn on the tick thread.</summary>
internal sealed class TickReport
{
    public readonly long Tick;
    public readonly int EntityCount;
    public readonly int Cells;
    public readonly int Collisions;
    public readonly int Dirty;

    public TickReport(long tick, int entityCount, int cells, int collisions, int dirty)
    {
        Tick = tick;
        EntityCount = entityCount;
        Cells = cells;
        Collisions = collisions;
        Dirty = dirty;
    }
}

/// <summary>Fixed-tick game loop and its world; the loop owns a dedicated thread and everything the
/// collector observes is published through <see cref="BenchModule"/>.</summary>
internal sealed class Server : IDisposable
{
    private const float WorldSize = 256f;

    private readonly BenchOptions _options;
    private readonly BenchModule _module;
    private readonly SimEntity[] _entities;
    private readonly int[] _bucketNext;
    private readonly Dictionary<long, int> _cells;
    private readonly Dictionary<int, int> _entityIndex;
    private readonly List<int> _dirty;
    private readonly CancellationTokenSource _cts = new();
    private Task[] _workers = [];
    private PhaseSpans _spans;
    private double _sink;
    private int _disposed;

    public Server(BenchOptions options, BenchModule module)
    {
        _options = options;
        _module = module;
        _entities = new SimEntity[Math.Max(0, options.Entities)];
        _bucketNext = new int[_entities.Length];
        _cells = new Dictionary<long, int>(Math.Max(16, _entities.Length));
        _entityIndex = new Dictionary<int, int>(Math.Max(16, _entities.Length));
        _dirty = new List<int>(Math.Max(16, _entities.Length / 8));

        var rng = new Random(12345);
        for (var i = 0; i < _entities.Length; i++)
        {
            _entities[i] = new SimEntity
            {
                Id = i,
                Type = i & 7,
                Health = 100f,
                Position = new Vec3(rng.NextSingle() * WorldSize, rng.NextSingle() * WorldSize, rng.NextSingle() * WorldSize),
                Velocity = new Vec3(rng.NextSingle() * 2f - 1f, rng.NextSingle() * 2f - 1f, rng.NextSingle() * 2f - 1f)
            };
            _entityIndex[i] = i;
        }
    }

    public long TicksExecuted { get; private set; }

    public double MaxTickMs { get; private set; }

    public double TotalTickMs { get; private set; }

    public long MaxTickNumber { get; private set; }

    public long StalledTicks { get; private set; }

    public void Run()
    {
        var budgetMs = _options.Tps > 0 ? 1000.0 / _options.Tps : 0;
        var budgetTicks = _options.Tps > 0 ? Math.Max(1, Stopwatch.Frequency / _options.Tps) : 0;
        var spinTicks = Stopwatch.Frequency / 1000;
        var start = Stopwatch.GetTimestamp();
        var durationMs = _options.EffectiveDurationMs;
        var deadlineTs = double.IsPositiveInfinity(durationMs)
            ? long.MaxValue
            : start + (long)(durationMs / 1000.0 * Stopwatch.Frequency);
        var maxTicks = _options.TicksSet ? _options.Ticks : long.MaxValue;

        _workers = Jobs.StartWorkers(_cts.Token, 2);
        try
        {
            long tick = 0;
            var next = start;
            while (tick < maxTicks && Stopwatch.GetTimestamp() < deadlineTs)
            {
                _spans.TickStart = Stopwatch.GetTimestamp();
                Workload(tick, ref _spans);
                _spans.TickEnd = Stopwatch.GetTimestamp();
                tick++;

                var endUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var sample = TickPhaseTimeline.Create(tick, endUnixMs, in _spans);
                var duration = sample.FrameMs;
                TicksExecuted = tick;
                TotalTickMs += duration;
                if (duration > MaxTickMs)
                {
                    MaxTickMs = duration;
                    MaxTickNumber = tick;
                }

                if (budgetMs > 0 && duration > budgetMs * 2)
                {
                    Console.WriteLine($"  tick {tick,6}: {duration,8:F1} ms");
                }

                _module.PublishTick(tick, duration, endUnixMs, in sample);
                _module.PublishWorld(WorldSnapshot(tick));

                if (budgetTicks == 0)
                {
                    continue;
                }

                next += budgetTicks;
                var now = Stopwatch.GetTimestamp();
                if (now > next + budgetTicks)
                {
                    next = now + budgetTicks;
                }

                var remaining = next - now;
                if (remaining > spinTicks)
                {
                    Thread.Sleep((int)((remaining - spinTicks) * 1000 / Stopwatch.Frequency));
                }

                while (Stopwatch.GetTimestamp() < next)
                {
                }
            }
        }
        finally
        {
            _cts.Cancel();
            foreach (var worker in _workers)
            {
                try
                {
                    worker.Wait(TimeSpan.FromSeconds(2));
                }
                catch (AggregateException)
                {
                }
            }
        }
    }

    private void Workload(long tick, ref PhaseSpans spans)
    {
        var number = tick + 1;

        spans.UpdateStart = Stopwatch.GetTimestamp();

        spans.PhysicsStart = Stopwatch.GetTimestamp();
        var dt = _options.Tps > 0 ? 1f / _options.Tps : 1f / 20f;
        IntegrateRange(0, _entities.Length, dt);
        BuildCells();
        var collisions = ResolveCollisions();
        spans.PhysicsEnd = Stopwatch.GetTimestamp();

        spans.ScriptsStart = Stopwatch.GetTimestamp();
        if (_options.StallEvery > 0 && number % _options.StallEvery == 0)
        {
            Stall();
            StalledTicks++;
        }

        if (_entities.Length > 0 && _entityIndex.TryGetValue((int)(number % _entities.Length), out var probe))
        {
            _sink += probe;
        }

        if (number % 100 == 0)
        {
            _entityIndex.Clear();
            for (var i = 0; i < _entities.Length; i++)
            {
                _entityIndex[_entities[i].Id] = i;
            }
        }

        if (number % 50 == 0)
        {
            for (var i = 0; i < _entities.Length; i += 500)
            {
                _entities[i].Velocity = new Vec3((float)(_sink % 3) - 1f, 1f, -1f);
            }
        }

        var report = new TickReport(number, _entities.Length, _cells.Count, collisions, _dirty.Count);
        _sink += report.Collisions;
        if ((number & 15) == 0)
        {
            var status = $"tick {report.Tick} entities={report.EntityCount} cells={report.Cells} collisions={report.Collisions} dirty={report.Dirty} sink={_sink:F0}";
            _sink += status.Length;
        }

        ApplyGcPressure(number);
        spans.ScriptsEnd = Stopwatch.GetTimestamp();

        spans.NetworkStart = Stopwatch.GetTimestamp();
        if (number % 25 == 0)
        {
            var tasks = Jobs.StartBurst(Math.Max(4, Environment.ProcessorCount * 2), 400);
            spans.WaitStart = Stopwatch.GetTimestamp();
            Jobs.BurstWaitAll(tasks);
            spans.WaitEnd = Stopwatch.GetTimestamp();
        }
        else
        {
            spans.WaitStart = spans.NetworkStart;
            spans.WaitEnd = spans.NetworkStart;
        }

        spans.NetworkEnd = Stopwatch.GetTimestamp();
        spans.UpdateEnd = Stopwatch.GetTimestamp();
    }

    private void IntegrateRange(int lo, int hi, float dt)
    {
        if (hi - lo <= 64)
        {
            for (var i = lo; i < hi; i++)
            {
                ref var e = ref _entities[i];
                e.Position += e.Velocity * dt;
                if (e.Position.X < 0f || e.Position.X > WorldSize)
                {
                    e.Velocity.X = -e.Velocity.X;
                }

                if (e.Position.Y < 0f || e.Position.Y > WorldSize)
                {
                    e.Velocity.Y = -e.Velocity.Y;
                }

                if (e.Position.Z < 0f || e.Position.Z > WorldSize)
                {
                    e.Velocity.Z = -e.Velocity.Z;
                }

                e.Health -= 0.01f;
                if (e.Health < 0f)
                {
                    e.Health = 100f;
                }
            }

            return;
        }

        var mid = (lo + hi) >> 1;
        IntegrateRange(lo, mid, dt);
        IntegrateRange(mid, hi, dt);
    }

    private void BuildCells()
    {
        _cells.Clear();
        for (var i = 0; i < _entities.Length; i++)
        {
            var key = CellKey(_entities[i].Position);
            _bucketNext[i] = _cells.TryGetValue(key, out var head) ? head : -1;
            _cells[key] = i;
        }
    }

    private int ResolveCollisions()
    {
        _dirty.Clear();
        var collisions = 0;
        for (var i = 0; i < _entities.Length; i++)
        {
            var key = CellKey(_entities[i].Position);
            if (!_cells.TryGetValue(key, out var head))
            {
                continue;
            }

            for (var j = head; j >= 0; j = _bucketNext[j])
            {
                if (j == i)
                {
                    continue;
                }

                var delta = _entities[i].Position + (_entities[j].Position * -1f);
                if (delta.LengthSq < 1f)
                {
                    collisions++;
                    _dirty.Add(i);
                    var bounce = _entities[i].Type == 0 ? 0.5f : 0.75f;
                    _entities[i].Velocity = _entities[i].Velocity * bounce;
                    break;
                }
            }
        }

        return collisions;
    }

    private static long CellKey(Vec3 p)
    {
        var x = (long)(p.X * 0.25f) & 0x1FFFFF;
        var y = (long)(p.Y * 0.25f) & 0x1FFFFF;
        var z = (long)(p.Z * 0.25f) & 0x1FFFFF;
        return (x << 42) | (y << 21) | z;
    }

    private void ApplyGcPressure(long number)
    {
        var mb = _options.GcPressureMb;
        for (var i = 0; i < mb; i++)
        {
            var buffer = new byte[64 * 1024];
            buffer[0] = 1;
            _sink += buffer.Length;
        }

        if (number % 100 == 0)
        {
            var big = new byte[4 * 1024 * 1024];
            big[0] = 1;
            _sink += big.Length;
        }
    }

    /// <summary>Burns <c>StallMs</c> of CPU inside a deep recursive chain (no sleeps) so the profiler gets a distinct hot subtree.</summary>
    private void Stall()
    {
        var budget = (long)(_options.StallMs / 1000.0 * Stopwatch.Frequency);
        var start = Stopwatch.GetTimestamp();
        var seed = 0;
        while (Stopwatch.GetTimestamp() - start < budget)
        {
            _sink += DeepChain(20, 2048, seed++);
        }
    }

    private static double DeepChain(int depth, int iterations, int seed)
    {
        var acc = seed + 1.0;
        for (var i = 0; i < iterations; i++)
        {
            acc += Math.Sqrt(i + 1) * 1.000001;
            if ((i & 15) == 0)
            {
                acc = Math.Max(acc, acc * 0.999999);
            }
        }

        return depth <= 0 ? acc : acc + DeepChain(depth - 1, iterations, seed + depth);
    }

    private WorldInfo WorldSnapshot(long number)
    {
        var players = 1 + (int)(3 + 3 * Math.Sin(number / 60.0));
        return new WorldInfo(players, _entities.Length, _entities.Length / 8, _entities.Length / 64 + 1);
    }

    public void Report()
    {
        var average = TicksExecuted > 0 ? TotalTickMs / TicksExecuted : 0;
        Console.WriteLine($"ticks executed: {TicksExecuted}");
        Console.WriteLine($"avg tick: {average:F2} ms");
        Console.WriteLine($"max tick: {MaxTickMs:F1} ms (tick {MaxTickNumber})");
        Console.WriteLine($"stalled ticks: {StalledTicks}");
        var withinBudget = StalledTicks == 0 || Math.Abs(MaxTickMs - _options.StallMs) <= _options.StallMs * 0.15;
        Console.WriteLine($"max tick within 15% of stall {_options.StallMs} ms: {withinBudget}");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();
        foreach (var worker in _workers)
        {
            try
            {
                worker.Wait(TimeSpan.FromSeconds(1));
            }
            catch (AggregateException)
            {
            }
        }

        _cts.Dispose();
    }
}
