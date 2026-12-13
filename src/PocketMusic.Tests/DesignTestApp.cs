using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library;
using PocketMusic.Tests.Library;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem;

[assembly: AvaloniaTestApplication(typeof(PocketMusic.Tests.DesignTestApp))]

namespace PocketMusic.Tests;

public static class DesignTestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure(CreateApp).WithInterFont().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    private static App CreateApp()
    {
        // The builder is reused across headless tests, while the shell and its cached pages belong to one application.
        App.Services = new ServiceCollection()
            .AddSingleton<TimeProvider>(new FakeTimeProvider())
            .AddSingleton<IAppSettings, MemorySettings>()
            .AddSingleton<PocketMusic.Core.Settings.ISettingsStore, Settings.TestSettingsStore>()
            .AddSingleton(_ => LibraryForStartView.Value)
            .AddSingleton<ICollectionStatus, ReadyCollection>()
            .AddSingleton<IAccessibilityAnnouncer, SilentAnnouncer>()
            .AddSingleton(sp => new ScanStatusStripViewModel(sp.GetRequiredService<TempLibrary>().Progress, sp.GetRequiredService<IAccessibilityAnnouncer>()))
            .AddSingleton(sp =>
            {
                var library = sp.GetRequiredService<TempLibrary>();
                return new AccessGateViewModel(library.Storage, sp.GetRequiredService<ICollectionStatus>(), library.AppState, NullLogger<AccessGateViewModel>.Instance);
            })
            .AddSingleton(sp =>
            {
                var library = sp.GetRequiredService<TempLibrary>();
                return new LibraryOverviewViewModel(library.Queries, library.Events, library.Progress, library.Thumbnails, NullLogger<LibraryOverviewViewModel>.Instance);
            })
            .AddSingleton<PocketMusic.Shell.PageRegistry>()
            .AddSingleton<PocketMusic.Shell.ShellNavigator>()
            .AddSingleton(sp => PocketMusic.Shell.ShellRoots.Register(new PocketMusic.Shell.TabRootRegistry(), null,
                new PocketMusic.Shell.LibraryRootViewModel(sp.GetRequiredService<LibraryOverviewViewModel>(), null)))
            .AddSingleton<PocketMusic.Shell.ShellViewModel>()
            .BuildServiceProvider();
        return new App();
    }

    /// <summary>
    /// The library behind the start view, made only when a test asks for the start view.
    /// </summary>
    private static readonly Lazy<TempLibrary> LibraryForStartView = new(() =>
    {
        var library = Task.Run(() => TempLibrary.CreateAsync()).GetAwaiter().GetResult();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => library.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return library;
    });

    internal static byte[] Frame(Window window)
    {
        using var bitmap = window.CaptureRenderedFrame();
        using var png = new MemoryStream();
        bitmap!.Save(png, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        return png.ToArray();
    }

    internal static Window Show(Control control, ThemeVariant? theme = null, IFontScale? font = null, double width = 360)
    {
        var window = new Window { Width = width, Height = 800, Content = control };
        if (theme != null) window.RequestedThemeVariant = theme;
        if (font != null) Typography.Apply(window.Resources, font);
        window.Show();
        window.UpdateLayout();
        return window;
    }

    private sealed class ReadyCollection : ICollectionStatus
    {
        public CollectionStatus Status => CollectionStatus.Ready;

        public event EventHandler? StatusChanged
        {
            add
            {
            }

            remove
            {
            }
        }

        public Task RetryAsync()
        {
            return Task.CompletedTask;
        }
    }

    private sealed class SilentAnnouncer : IAccessibilityAnnouncer
    {
        public void Announce(string message)
        {
        }
    }
}
