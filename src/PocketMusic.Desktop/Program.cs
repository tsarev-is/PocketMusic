using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Composition;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Desktop.Extractor;
using PocketMusic.Desktop.Platform;
using PocketMusic.Desktop.Playback;
using PocketMusic.Desktop.Shell;

namespace PocketMusic.Desktop;

/// <summary>
/// The desktop client.
/// </summary>
internal static class Program
{
    /// <summary>
    /// Starts the app.
    /// </summary>
    /// <param name="args">
    /// The arguments.
    /// </param>
    /// <returns>
    /// The exit code.
    /// </returns>
    [STAThread]
    public static int Main(string[] args)
    {
        var options = DesktopOptions.Read(args);
        if (options.Help || options.Unknown is not null)
        {
            if (options.Unknown is not null)
                Console.Error.WriteLine($"Unknown argument: {options.Unknown}");
            Console.WriteLine(DesktopOptions.Usage);
            return options.Unknown is null ? 0 : 2;
        }

        if (!MpvCore.IsInstalled(out var problem))
        {
            Console.Error.WriteLine("Pocket Music plays music with libmpv, which could not be loaded. Linux: install the package mpv or libmpv2; "
                + $"Windows: put libmpv-2.dll beside the program.\n{problem}");
            return 3;
        }

        if (options.Version)
        {
            Console.WriteLine(DesktopServices.Version);
            return 0;
        }

        if (options.After is { } before)
            WaitFor(before);
        var folders = DesktopFolders.Find();
        folders.Create();
        var place = Path.Combine(folders.App.NoBackup, "instance.lock");
        using var single = SingleInstance.TryTake(place);
        if (single is null)
        {
            // It may be in the tray: the second start is a wish to see it. One of the system wants nothing.
            if (options.Hidden || SingleInstance.Raise(place))
                return 0;
            Console.Error.WriteLine("Pocket Music is already running.");
            return 4;
        }

        var settings = new FileSettings(Path.Combine(folders.Config, "settings.json"));
        if (options.MusicFolder is { } folder)
        {
            if (!Directory.Exists(folder))
            {
                Console.Error.WriteLine($"There is no folder {folder}");
                return 2;
            }

            DesktopStorage.Remember(settings, folder);
        }

        // The language first: every text read from here on is in it.
        var language = new DesktopLanguage(settings, DesktopLanguage.ReadSystem());
        language.Apply();
        var extractor = YtDlpProgram.Find();
        HostFeatures.Current = new(IsPhone: false, PlaysNetworkTracks: extractor is not null, HasExtractor: extractor is not null, AnalyzesMusic: false);

        // Library reads start before Avalonia has claimed the UI thread: their updates wait until it has.
        App.HoldInterfaceUpdates();
        var services = DesktopServices.Build(folders, settings, language, options, extractor);
        App.Services = services;
        services.GetRequiredService<CrashReporter>().Install();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("PocketMusic.Desktop");
        logger.LogInformation($"Pocket Music {DesktopServices.Version} for the desktop, yt-dlp {extractor?.Version ?? "not found"}.");
        using var lifetime = new CancellationTokenSource();
        var steps = new StartSteps(logger, lifetime.Token);
        try
        {
            return AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont()
                .With(new X11PlatformOptions { WmClass = "pocket-music" })
                .With(new FontManagerOptions { FontFallbacks = SpareFonts.Missing() })
                .AfterSetup(builder =>
                {
                    DesktopStart.Prepare(services, logger);
                    App.ReleaseInterfaceUpdates();
                    _ = single.ListenAsync(() => Dispatcher.UIThread.Post(() => services.GetRequiredService<MainWindow>().Raise()));
                    steps.Beside("the start", () => Task.Run(() => DesktopStart.RunAsync(services, () => language.Current, steps)));
                })
                .StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
        }
        finally
        {
            lifetime.Cancel();
            Close(services, steps);
        }
    }

    // The version that has started this one is still saving the queue.
    private static void WaitFor(int process)
    {
        try
        {
            using var other = Process.GetProcessById(process);
            other.WaitForExit(TimeSpan.FromSeconds(20));
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It is gone already.
        }
    }

    private static async Task CloseAsync(ServiceProvider services, StartSteps steps)
    {
        // While the database still takes what they write. A pass over the files that nothing can stop is not worth the longer wait.
        var downloads = services.GetRequiredService<Core.Platform.IBackgroundWork>() is DesktopDownloads running ? running.StopAsync() : Task.CompletedTask;
        await Task.WhenAll(Task.WhenAny(downloads, Task.Delay(TimeSpan.FromSeconds(2))), Task.WhenAny(steps.WhenOverAsync(), Task.Delay(TimeSpan.FromSeconds(0.5))))
            .ConfigureAwait(false);
        await services.DisposeAsync().ConfigureAwait(false);
    }

    // The window has saved the queue by now. What the background still does must not keep the process: the data are safe at any moment.
    private static void Close(ServiceProvider services, StartSteps steps)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            if (!Task.Run(() => CloseAsync(services, steps)).Wait(TimeSpan.FromSeconds(5)))
                Console.Error.WriteLine("Pocket Music did not close everything in time.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The log is closed by now.
            Console.Error.WriteLine($"Pocket Music closed with an error after {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms: {exception.GetBaseException()}");
        }
    }
}
