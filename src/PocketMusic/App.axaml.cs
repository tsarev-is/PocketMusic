using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.ViewModels;
using Avalonia.Controls;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Settings;
using PocketMusic.DesignSystem;
using PocketMusic.Player;
using PocketMusic.Views;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic;

/// <summary>
/// Initializes shared resources and creates the start view for the platform host.
/// </summary>
public partial class App : Application
{
    /// <summary>
    /// Container built by the platform host before Avalonia starts.
    /// </summary>
    public static IServiceProvider? Services { get; set; }

    /// <summary>
    /// Holds interface updates until Avalonia has claimed the UI thread.
    /// </summary>
    public static void HoldInterfaceUpdates() => UiThread.HoldUntilReady();

    /// <summary>
    /// Runs the updates that waited for the UI thread.
    /// </summary>
    public static void ReleaseInterfaceUpdates() => UiThread.MarkReady();

    /// <summary>
    /// Gets the motion preference shared by navigation and controls.
    /// </summary>
    public DesignSystem.Motion.MotionPreferences Motion { get; private set; } = null!;

    /// <summary>
    /// Gets the theme service for the running application.
    /// </summary>
    public ThemeService Theme { get; private set; } = null!;

    private static IServiceProvider HostServices => Services
        ?? throw new InvalidOperationException("App.Services must be set by the host.");

    /// <summary>
    /// Loads shared styles and restores appearance from the host's services.
    /// </summary>
    public override void Initialize()
    {
        var services = HostServices;
        AvaloniaXamlLoader.Load(this);
        ApplyScrollNames();
        UiLanguage.Changed += ApplyScrollNames;
        Motion = new(services.GetService<IMotionPreferences>());
        Theme = new ThemeService(this, services.GetRequiredService<ISettingsStore>(),
            services.GetService<HostAppearance>()?.ApplyTheme, services.GetRequiredService<TimeProvider>());
        if (services.GetService<IFontScale>() is { } font) Typography.Apply(Resources, font);
    }

    private void ApplyScrollNames()
    {
        foreach (var part in new[] { "LineUp", "PageUp", "PageDown", "LineDown", "LineLeft", "PageLeft", "PageRight", "LineRight", "Position" })
        {
            var key = "A11y.Scroll" + part;
            Resources[key] = Strings.ResourceManager.GetString(key, System.Globalization.CultureInfo.CurrentUICulture);
        }
    }

    /// <summary>
    /// Connects the Android activity to its root view factory.
    /// </summary>
    public override void OnFrameworkInitializationCompleted()
    {
        // The placeholder pictures of small slots decode in the background while the first screen is built.
        PlaceholderImages.Warm();
        if (ApplicationLifetime is IActivityApplicationLifetime activityLifetime)
        {
            var services = HostServices;
            var thumbnails = services.GetRequiredService<ThumbnailCache>();
            PlaybackArtworkAccent.Observe(services.GetRequiredService<PlaybackSession>(), Theme.Global,
                services.GetRequiredService<IArtworkPalette>(),
                artwork => File.OpenRead(thumbnails.GetPath(artwork, ThumbnailSizes.Large)),
                services.GetRequiredService<ILogger<PlaybackSession>>());

            // The view models are singletons: a recreated activity gets the same state.
            activityLifetime.MainViewFactory = () => CreateActivityView(HostServices.GetRequiredService<HostAppearance>());
        }

        base.OnFrameworkInitializationCompleted();
    }

    internal Control CreateActivityView(HostAppearance host)
    {
        var root = CreateStartView(host.Screen());
        if (root is not Shell.ShellView)
            ThemeService.FollowSystemBars(root, host.ApplyBars);
        return root;
    }

    internal Control CreateStartView(string? screen)
    {
#if DEBUG
        if (screen == "privacy-check") return new PrivacyDeviceCheckView(HostServices.GetRequiredService<ISecretStore>(),
            HostServices.GetRequiredService<IDiagnosticsExport>(), HostServices.GetRequiredService<IAppDirectories>());
        if (screen == "gallery") return new DesignSystem.Gallery.DesignSystemGalleryView();
        if (screen == "outbound-log") return new OutboundLogView { DataContext = HostServices.GetRequiredService<OutboundLogViewModel>() };
        if (screen == "external-services") return new ExternalServicesView(HostServices.GetRequiredService<ExternalServicesViewModel>());
        if (screen == "extractor") return new ExtractorSettingsView { DataContext = HostServices.GetRequiredService<ExtractorSettingsViewModel>() };
#endif
        return new Shell.ShellView { DataContext = HostServices.GetRequiredService<Shell.ShellViewModel>() };
    }
}
