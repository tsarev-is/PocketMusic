using Android.Content;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Android.Logging;
using PocketMusic.ViewModels;
using PocketMusic.Android.DesignSystem;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem;
using Android.Views;
using AndroidX.Core.View;

namespace PocketMusic.Android;

[Application]
public class MainApplication : AvaloniaAndroidApplication<App>
{
    public MainApplication(nint javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    /// <summary>
    /// The container shared by every Android component of the app: they all run in this process.
    /// </summary>
    public static IServiceProvider Services => App.Services
        ?? throw new InvalidOperationException("MainApplication has not been created yet.");

    public override void OnCreate()
    {
        App.Services ??= BuildServices(this);
        base.OnCreate();
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        return base.CustomizeAppBuilder(builder)
            .WithInterFont();
    }

    private static ServiceProvider BuildServices(Context context)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging
            .AddProvider(new LogcatLoggerProvider())
            .SetMinimumLevel(LogLevel.Debug));

        services.AddSingleton(context);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IAppSettings, AndroidSettings>();
        services.AddSingleton<IFontScale, AndroidFontScale>();
        services.AddSingleton<IHaptics, AndroidFeedback>();
        services.AddSingleton<IArtworkPalette, AndroidArtworkPalette>();
        services.AddSingleton<IAccessibilityTimeouts, AndroidTimeouts>();
        services.AddSingleton<IMotionPreferences, AndroidMotionPreferences>();
        services.AddSingleton<SnackbarQueue>();
        services.AddSingleton(new HostAppearance(
            choice => ((UiModeManager?)context.GetSystemService(Context.UiModeService))?.SetApplicationNightMode(
                (int)(choice switch { Appearance.Dark => UiNightMode.Yes, Appearance.Light => UiNightMode.No, _ => UiNightMode.Auto })),
            dark =>
            {
                if (MainActivity.Current?.Window is not { } window) return;
                var controller = WindowCompat.GetInsetsController(window, window.DecorView);
                if (controller == null) return;
                controller.AppearanceLightStatusBars = !dark;
                controller.AppearanceLightNavigationBars = !dark;
            },
            () => MainActivity.Current?.Intent?.GetStringExtra("pm.screen"),
            () => TimeSpan.FromMilliseconds(ViewConfiguration.LongPressTimeout)));
        services.AddSingleton<MainViewModel>();

        return services.BuildServiceProvider();
    }
}
