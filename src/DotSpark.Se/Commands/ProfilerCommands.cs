using DotSpark.Viewer;
using Humanizer;
using NLog;
using Torch.Commands;

namespace DotSpark.Se.Commands;

[Category("dspark profiler")]
public class ProfilerCommands : CommandModule
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    [Command("start", "start the profiler in the default operation mode")]
    public void Start()
    {
        var profiler = Plugin.Instance.Profiler;
        if (profiler is null)
            return;
        if (profiler.HasForeground)
        {
            Info();
            return;
        }

        var args = new CommandArgs(Context.Args);
        var timeout = args.Int("timeout");
        switch (timeout)
        {
            case <= 10:
                Context.Respond("timeout too short for useful results, use a value over 10 seconds");
                return;
            case < 30:
                Context.Respond("results improve a lot with longer runs, consider over 30 seconds");
                break;
        }

        if (args.Has("alloc"))
            Context.Respond("allocation mode is not supported, running the execution profiler");

        try
        {
            profiler.StartForeground(
                options =>
                {
                    if (args.Double("interval") is { } interval and > 0)
                        options.IntervalMicros = (int)(interval * 1000);
                    var threads = args.Values("thread");
                    if (threads.Count != 0)
                    {
                        options.Selection = threads.Contains("*") ? ThreadSelection.All : ThreadSelection.Specific;
                        options.Threads = [.. threads.Where(t => t != "*")];
                        if (args.Has("regex"))
                            options.Selection = ThreadSelection.Regex;
                    }
                    if (args.Has("combine-all"))
                        options.Grouping = ThreadGrouping.ByName;
                    else if (args.Has("not-combined"))
                        options.Grouping = ThreadGrouping.ByPool;
                    if (args.Int("only-ticks-over") is { } ticksOver and >= 0)
                        options.OnlyTicksOverMs = ticksOver;
                    if (args.Value("comment") is { } comment)
                        options.Comment = comment;
                },
                timeout is null ? null : TimeSpan.FromSeconds(timeout.Value));
        }
        catch (Exception e)
        {
            Context.Respond($"profiler failed to start: {e.Message}");
            return;
        }

        Context.Respond("profiler is now running!");
        if (timeout is null)
        {
            Context.Respond("it will run until stopped by an admin");
            Context.Respond("run 'dspark profiler stop' to stop it and upload the results");
            Context.Respond("run 'dspark profiler open' to view it while running");
        }
        else
        {
            Context.Respond($"results will be returned automatically after {TimeSpan.FromSeconds(timeout.Value).Humanize(2)}");
        }
    }

    [Command("stop", "stop the profiler and view the results")]
    public void Stop()
    {
        var profiler = Plugin.Instance.Profiler;
        
        switch (profiler)
        {
            case { HasForeground: false, HasBackground: false }:
            {
                Context.Respond("no profiler is running");
                break;
            }
            case { HasForeground: true }:
            {
                var (sampler, _) = profiler.StopForeground();
                if (sampler is null)
                {
                    Context.Respond("foreground profile produced no output");
                    return;
                }

                var args = new CommandArgs(Context.Args);
                if (args.Has("save-to-file"))
                {
                    Context.Respond($"profile saved to: {sampler}");
                    return;
                }

                UploadSampler(sampler);
                break;
            }
            case { HasBackground: true }:
            {
                profiler.StopBackground();
                Context.Respond("stopped background profiler");
                break;
            }
        }
    }

    [Command("cancel", "cancel the profiler without uploading the results")]
    public void Cancel()
    {
        var profiler = Plugin.Instance.Profiler;
        switch (profiler)
        {
            case { HasForeground: true }:
            {
                profiler.CancelForeground();
                Context.Respond("profiler has been cancelled");
                break;
            }
            case { HasBackground: true }:
            {
                profiler.StopBackground();
                Context.Respond("background profiler has been cancelled");
                break;
            }
            default:
            {
                Context.Respond("no profiler is running");
                break;
            }
        }
    }

    [Command("info", "check the current status of the profiler")]
    public void Info()
    {
        var profiler = Plugin.Instance.Profiler;
        if (profiler is null)
            return;
        var session = profiler.Active;
        if (session is null)
        {
            Context.Respond("the profiler isn't running!");
            Context.Respond("run 'dspark profiler start' to start one");
            return;
        }

        Context.Respond("profiler is already running!");
        var elapsed = DateTimeOffset.UtcNow - session.StartTime;
        Context.Respond(profiler.HasForeground
            ? $"so far it has profiled for {elapsed.Humanize(2)}"
            : $"started automatically with the plugin, running in the background for {elapsed.Humanize(2)}");

        Context.Respond("run 'dspark profiler open' to view it while running");
        if (profiler.ForegroundDeadline is { } deadline)
        {
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
                Context.Respond($"it will complete automatically and upload results in {remaining.Humanize(2)}");
        }
        else
        {
            Context.Respond("run 'dspark profiler stop' to stop it and upload the results");
        }
        Context.Respond("run 'dspark profiler cancel' to cancel it without uploading");
    }

    [Command("open", "open the profiler viewer page without stopping the profiler")]
    public async void Open()
    {
        try
        {
            if (Plugin.Instance.Live is null) return;

            var session = await Plugin.Instance.Live.StartAsync();

            Context.Respond($"live viewer channel: {session.ViewerUrl}");
            Context.Respond("this link expires after a short time; run 'dspark profiler stop' for a permanent one");
        }
        catch (Exception e)
        {
            Log.Error(e);
            Context.Respond($"live viewer failed: {e.Message}");
        }
    }

    [Command("trust-viewer", "trust a pending live viewer client")]
    public void TrustViewer()
    {
        var ids = new CommandArgs(Context.Args).Values("id");
        if (ids.Count == 0)
        {
            Context.Respond("provide a client id with '--id <client id>'");
            return;
        }

        var live = Plugin.Instance.Profiler?.Active?.Live;
        if (live is null)
        {
            Context.Respond("the live viewer isn't running");
            return;
        }

        foreach (var id in ids)
        {
            if (live.TrustClient(id))
                Context.Respond($"client '{id}' is now trusted");
            else
                Context.Respond($"no pending client with id '{id}'");
        }
    }

    private void UploadSampler(string samplerPath)
    {
        Context.Respond("stopping the profiler and uploading results, please wait...");
        Task.Run(async () =>
        {
            try
            {
                using var bytebin = new BytebinClient(new DotSparkOptions().BytebinUrl);
                var data = DotSpark.Spark.Proto.SamplerData.Parser.ParseFrom(await File.ReadAllBytesAsync(samplerPath));
                var key = await bytebin.PostAsync(data, "application/x-spark-sampler", null);
                Context.Respond("profiler stopped and upload complete!");
                Context.Respond(new DotSparkOptions().ViewerUrl + key);
            }
            catch (Exception e)
            {
                Log.Warn(e, "profiler upload failed");
                Context.Respond($"upload failed, profile saved to: {samplerPath}");
            }
        });
    }
}
