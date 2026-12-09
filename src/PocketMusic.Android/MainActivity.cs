using Android.Content.PM;
using Android.Content.Res;
using Android.OS;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem;
using Microsoft.Extensions.DependencyInjection;
using Avalonia.Android;
using PocketMusic.Android.Storage;
using PocketMusic.Android.Playback;

namespace PocketMusic.Android;

[Activity(
    Label = "PocketMusic",
    Theme = "@style/AppTheme",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation
        | ConfigChanges.ScreenSize
        | ConfigChanges.UiMode
        | ConfigChanges.ScreenLayout
        | ConfigChanges.SmallestScreenSize
        | ConfigChanges.FontScale
        | ConfigChanges.Density
        | ConfigChanges.KeyboardHidden)]
public class MainActivity : AvaloniaMainActivity
{
    protected override void OnResume()
    {
        base.OnResume();

        // A return from the system "All files access" screen, or access revoked while the app was in the background.
        MainApplication.Services.GetRequiredService<AndroidStorageAccess>().Refresh();
    }

    internal static MainActivity? Current { get; private set; }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        Current = this;
        base.OnCreate(savedInstanceState);
        _ = MainApplication.Services.GetRequiredService<MediaControllerPlaybackService>().ConnectAsync();
#if DEBUG
        PlaybackDebug.Handle(Intent);
        DataSafetyDebug.Handle(Intent);
#endif
    }

#if DEBUG
    protected override void OnNewIntent(global::Android.Content.Intent? intent)
    {
        base.OnNewIntent(intent);
        PlaybackDebug.Handle(intent);
        DataSafetyDebug.Handle(intent);
        if (intent?.GetStringExtra("pm.screen") != "gallery") return;
        Intent = intent;
        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IActivityApplicationLifetime lifetime)
            Content = lifetime.MainViewFactory?.Invoke();
    }
#endif

    protected override void OnDestroy()
    {
        if (Current == this)
        {
            Current = null;
            MainApplication.Services.GetRequiredService<MediaControllerPlaybackService>().Disconnect();
        }
        base.OnDestroy();
    }

    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        if (Avalonia.Application.Current is { } app)
            Typography.Apply(app.Resources, MainApplication.Services.GetRequiredService<IFontScale>());
    }
}
