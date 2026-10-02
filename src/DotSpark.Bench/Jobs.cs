namespace DotSpark.Bench;

/// <summary>Pool work the server injects into the loop: allocation bursts that land on pool threads (so the
/// thread grouper sees them) plus two long-running workers doing periodic CPU work for the whole run.</summary>
internal static class Jobs
{
    public static Task[] StartWorkers(CancellationToken token, int count)
    {
        var workers = new Task[count];
        for (var i = 0; i < count; i++)
        {
            var id = i;
            workers[i] = Task.Factory.StartNew(
                () => WorkerLoop(token, id),
                token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        return workers;
    }

    /// <summary>The returned tasks are joined by the tick thread; that join gap is the timeline's
    /// <c>parallel_wait</c> band and must not be folded into <see cref="BurstWaitAll"/>.</summary>
    public static Task[] StartBurst(int taskCount, int iterationsPerTask)
    {
        var tasks = new Task[taskCount];
        for (var i = 0; i < taskCount; i++)
        {
            var seed = i;
            tasks[i] = Task.Run(() => ShortAlloc(seed, iterationsPerTask));
        }

        return tasks;
    }

    public static void BurstWaitAll(Task[] tasks) => Task.WaitAll(tasks);

    private static int ShortAlloc(int seed, int iterations)
    {
        var sum = 0;
        for (var i = 0; i < iterations; i++)
        {
            var buffer = new byte[128];
            buffer[seed & 127] = (byte)i;
            sum += buffer[i & 127];
        }

        return sum;
    }

    /// <summary>One round runs every offline world-maintenance pass; the simulated world size varies per
    /// round, so each pass' traversal depth (and subtree shape) varies with it.</summary>
    private static void WorkerLoop(CancellationToken token, int id)
    {
        var scratch = new double[4096];
        var round = id * 977 + 1;
        while (!token.IsCancellationRequested)
        {
            var depth = 4 + (round % 96);
            var acc = EnsureChunks(depth, scratch, round);
            acc += PropagateLight(depth, scratch, round);
            acc += SearchPath(depth, scratch, round);
            acc += TickTileEntities(depth, scratch, round);
            acc += FlushChunkSaves(depth, scratch, round);
            acc += RandomTickBlocks(depth, scratch, round);
            acc += UpdateAiGoals(depth, scratch, round);
            acc += GrowCrops(depth, scratch, round);
            acc += ResolveFluids(depth, scratch, round);
            acc += ScheduleBlockTicks(depth, scratch, round);
            acc += UpdateTrackers(depth, scratch, round);
            acc += CompactChunkSections(depth, scratch, round);

            var churn = new int[64];
            churn[round & 63] = (int)acc;
            if ((round & 3) == 0)
            {
                Thread.Sleep(2);
            }
            else
            {
                Thread.Sleep(8);
            }

            round++;
        }
    }

    private static double EnsureChunks(int depth, double[] scratch, int seed)
    {
        var acc = seed * 0.5 + 1.0;
        var span = scratch.AsSpan(0, 256 + (seed & 255));
        for (var i = 0; i < span.Length; i++)
        {
            acc += Math.Sqrt(i + 1.000001);
            span[i] = acc;
        }

        return depth <= 0 ? acc : acc + EnsureChunks(depth - 1, scratch, seed + 1);
    }

    private static double PropagateLight(int depth, double[] scratch, int seed)
    {
        var acc = seed * 0.25 + 2.0;
        var span = scratch.AsSpan(0, 256 + ((seed >> 1) & 255));
        for (var i = 0; i < span.Length; i++)
        {
            acc += Math.Sqrt(i + 1.000013);
            span[i] = acc * 0.999;
        }

        return depth <= 0 ? acc : acc + PropagateLight(depth - 1, scratch, seed + 2);
    }

    private static double SearchPath(int depth, double[] scratch, int seed)
    {
        var acc = seed * 0.75 + 3.0;
        var span = scratch.AsSpan(0, 256 + ((seed >> 2) & 255));
        for (var i = 0; i < span.Length; i++)
        {
            acc += Math.Sqrt(i + 1.000027);
            span[i] = acc;
        }

        return depth <= 0 ? acc : acc + SearchPath(depth - 1, scratch, seed + 3);
    }

    private static double TickTileEntities(int depth, double[] scratch, int seed)
    {
        var acc = seed * 0.125 + 4.0;
        var span = scratch.AsSpan(0, 256 + ((seed >> 3) & 255));
        for (var i = 0; i < span.Length; i++)
        {
            acc += Math.Sqrt(i + 1.000041);
            span[i] = acc;
        }

        return depth <= 0 ? acc : acc + TickTileEntities(depth - 1, scratch, seed + 4);
    }

    private static double FlushChunkSaves(int depth, double[] scratch, int seed)
    {
        var acc = seed * 0.375 + 5.0;
        var span = scratch.AsSpan(0, 256 + ((seed >> 4) & 255));
        for (var i = 0; i < span.Length; i++)
        {
            acc += Math.Sqrt(i + 1.000055);
            span[i] = acc * 0.998;
        }

        return depth <= 0 ? acc : acc + FlushChunkSaves(depth - 1, scratch, seed + 5);
    }

    private static double RandomTickBlocks(int depth, double[] scratch, int seed)
    {
        var acc = seed * 0.625 + 6.0;
        var span = scratch.AsSpan(0, 256 + ((seed >> 5) & 255));
        for (var i = 0; i < span.Length; i++)
        {
            acc += Math.Sqrt(i + 1.000069);
            span[i] = acc;
        }

        return depth <= 0 ? acc : acc + RandomTickBlocks(depth - 1, scratch, seed + 6);
    }

    private static double UpdateAiGoals(int depth, double[] scratch, int seed)
    {
        var acc = seed * 0.875 + 7.0;
        var span = scratch.AsSpan(0, 256 + ((seed >> 6) & 255));
        for (var i = 0; i < span.Length; i++)
        {
            acc += Math.Sqrt(i + 1.000083);
            span[i] = acc * 1.001;
        }

        return depth <= 0 ? acc : acc + UpdateAiGoals(depth - 1, scratch, seed + 7);
    }

    private static double GrowCrops(int depth, double[] scratch, int seed)
    {
        var acc = seed * 0.0625 + 8.0;
        var span = scratch.AsSpan(0, 256 + ((seed >> 7) & 255));
        for (var i = 0; i < span.Length; i++)
        {
            acc += Math.Sqrt(i + 1.000097);
            span[i] = acc;
        }

        return depth <= 0 ? acc : acc + GrowCrops(depth - 1, scratch, seed + 8);
    }

    private static double ResolveFluids(int depth, double[] scratch, int seed)
    {
        var acc = seed * 0.3125 + 9.0;
        var span = scratch.AsSpan(0, 256 + ((seed >> 8) & 255));
        for (var i = 0; i < span.Length; i++)
        {
            acc += Math.Sqrt(i + 1.000113);
            span[i] = acc * 0.997;
        }

        return depth <= 0 ? acc : acc + ResolveFluids(depth - 1, scratch, seed + 9);
    }

    private static double ScheduleBlockTicks(int depth, double[] scratch, int seed)
    {
        var acc = seed * 0.1875 + 10.0;
        var span = scratch.AsSpan(0, 256 + ((seed >> 9) & 255));
        for (var i = 0; i < span.Length; i++)
        {
            acc += Math.Sqrt(i + 1.000129);
            span[i] = acc;
        }

        return depth <= 0 ? acc : acc + ScheduleBlockTicks(depth - 1, scratch, seed + 10);
    }

    private static double UpdateTrackers(int depth, double[] scratch, int seed)
    {
        var acc = seed * 0.4375 + 11.0;
        var span = scratch.AsSpan(0, 256 + ((seed >> 10) & 255));
        for (var i = 0; i < span.Length; i++)
        {
            acc += Math.Sqrt(i + 1.000141);
            span[i] = acc * 1.002;
        }

        return depth <= 0 ? acc : acc + UpdateTrackers(depth - 1, scratch, seed + 11);
    }

    private static double CompactChunkSections(int depth, double[] scratch, int seed)
    {
        var acc = seed * 0.5625 + 12.0;
        var span = scratch.AsSpan(0, 256 + ((seed >> 11) & 255));
        for (var i = 0; i < span.Length; i++)
        {
            acc += Math.Sqrt(i + 1.000157);
            span[i] = acc;
        }

        return depth <= 0 ? acc : acc + CompactChunkSections(depth - 1, scratch, seed + 12);
    }
}
