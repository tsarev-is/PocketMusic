#if DEBUG
using System.Diagnostics;
using System.Globalization;
using Android.Content;
using Android.Util;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Android.Extractor;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Upgrades;

namespace PocketMusic.Android.Work;

/// <summary>
/// Debug only: the device part of the traffic check of the upgrades (<c>--es pm.upgrade-traffic http://host:port/track.webm</c>, the bytes left
/// of the day in <c>--el pm.upgrade-left</c>, 15 MB without it). It downloads the address with the arguments of an upgrade through the
/// yt-dlp of the phone, counts with <c>TrafficStats</c> into a budget of its own database, stops at the limit, continues on a new day, and
/// writes what was counted to the system log (tag <c>PM_UPG</c>). The address is a server of the tester: the outbound boundary, the
/// library and the budget of the owner are not touched. Release builds have no such hook.
/// </summary>
internal static class UpgradeTrafficDebug
{
    private const string Tag = "PM_UPG";
    private static readonly SemaphoreSlim Running = new(1, 1);

    /// <summary>
    /// Runs the check when the intent carries its address.
    /// </summary>
    /// <param name="intent">
    /// The intent that started or came to the activity.
    /// </param>
    public static void Handle(Intent? intent)
    {
        if (intent?.GetStringExtra("pm.upgrade-traffic") is not { Length: > 0 } address)
            return;
        var left = intent.GetLongExtra("pm.upgrade-left", 15_000_000);
        _ = Task.Run(async () =>
        {
            if (!await Running.WaitAsync(0).ConfigureAwait(false))
                return;
            try
            {
                await RunAsync(address, left).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Log.Error(Tag, "failed: " + exception);
            }
            finally
            {
                Running.Release();
            }
        });
    }

    private static async Task RunAsync(string address, long left)
    {
        var context = global::Android.App.Application.Context;
        var services = MainApplication.Services;
        var logs = services.GetRequiredService<ILoggerFactory>();
        var folder = Path.Combine(context.CacheDir!.AbsolutePath, "upgrade-traffic");
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(folder);

        var runtime = services.GetRequiredService<ExtractorRuntime>();
        await runtime.EnsureReadyAsync().ConfigureAwait(false);
        var host = services.GetRequiredService<AndroidExtractorHost>();
        var version = Path.Combine(host.Versions, runtime.ActiveVersion.Id);

        await using var writer = new LibraryDbWriter(new LibraryDatabase(Path.Combine(folder, "budget.db")), logs.CreateLogger<LibraryDbWriter>());
        await writer.MigrateAsync(new MigrationRunner()).ConfigureAwait(false);
        var store = new DownloadJobStore(writer, TimeProvider.System, logs.CreateLogger<DownloadJobStore>());
        var (id, _) = await store.EnqueueAsync(new DownloadRequest(DownloadKind.Track,
            new DownloadItem("YouTubeMusic", "upgradetest", address, "Traffic check", "Pocket Music"))).ConfigureAwait(false);
        var job = (await store.GetAsync(id).ConfigureAwait(false))! with { FormatId = "251" };
        var meter = new AndroidTrafficMeter();
        var network = services.GetRequiredService<BackgroundNetwork>();
        var staging = Path.Combine(folder, "staging");

        // The first day ends at the limit; the second one is wide enough for the rest of the file.
        foreach (var (day, limit) in new[] { (0, left), (1, 1_000_000_000L) })
        {
            var budget = new UpgradeBudget(writer, new ShiftedTime(TimeSpan.FromDays(day)));
            var steps = new UpgradeSteps(budget, meter, new AlwaysReady(), network, TimeProvider.System, logs.CreateLogger<UpgradeSteps>());
            var before = meter.TotalBytes ?? 0;
            var partial = SizeOf(staging);
            long first = -1, last = 0;
            var exit = 0;
            var stopped = Stopwatch.StartNew();
            await using (var step = await steps.StartAsync(new UpgradeLimits(5, limit), null, CancellationToken.None).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The step did not start."))
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(step.Token);
                var unit = new DownloadUnit(job, [job])
                {
                    Upgrade = new UpgradeTransfer(new OutboundIntent(OutboundOperation.QualityUpgrade), step) { LargestFile = partial + step.Remaining },
                };
                try
                {
                    exit = await host.RunAsync(version, true, YtDlpProtocol.Arguments(unit, staging), staging, line =>
                    {
                        if (line.Stream != ExtractorStream.Stdout || YtDlpProtocol.Parse(line.Text, stderr: false, job) is not ItemProgress progress)
                            return;
                        first = first < 0 ? progress.BytesDone : first;
                        last = progress.BytesDone;
                        if (!stop.IsCancellationRequested && !step.ObserveAsync().GetAwaiter().GetResult())
                        {
                            stopped.Restart();
                            stop.Cancel();
                        }
                    }, stop.Token).ConfigureAwait(false);
                }
                catch (System.OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    exit = -1;
                }

                stopped.Stop();
            }

            var counted = (await budget.TodayAsync().ConfigureAwait(false)).Bytes;
            var spent = (meter.TotalBytes ?? 0) - before;
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            var late = (meter.TotalBytes ?? 0) - before - spent;
            Log.Info(Tag, string.Create(CultureInfo.InvariantCulture,
                $"day={day} limit={limit} trafficStats={spent} counted={counted} late={late} partialBefore={partial} partialAfter={SizeOf(staging)} firstReport={first} lastReport={last} exit={exit} stopMs={(exit == -1 ? stopped.ElapsedMilliseconds : 0)}"));
        }

        Log.Info(Tag, "done");
    }

    private static long SizeOf(string folder) =>
        Directory.Exists(folder) ? new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length) : 0;

    private sealed class AlwaysReady : IUpgradeConditions
    {
        public bool Metered => false;

        public UpgradeBlocker Blocker => UpgradeBlocker.None;
    }

    private sealed class ShiftedTime(TimeSpan shift) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + shift;
    }
}
#endif
