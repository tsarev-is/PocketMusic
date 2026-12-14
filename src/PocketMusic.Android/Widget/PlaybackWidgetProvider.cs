using Android.App;
using Android.Appwidget;
using Android.Content;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Android.Playback;
using PocketMusic.Core.Playback;

namespace PocketMusic.Android.Widget;

[BroadcastReceiver(Name = JavaName, Exported = true)]
public sealed class PlaybackWidgetProvider : AppWidgetProvider
{
    internal const string JavaName = "com.pocketmusic.widget.PlaybackWidgetProvider";

    public override void OnUpdate(Context? context, AppWidgetManager? appWidgetManager, int[]? appWidgetIds)
        => _ = RefreshAsync(GoAsync());

    internal static async Task RefreshAsync(PendingResult? pending,
        Func<IServiceProvider, CancellationToken, Task>? action = null)
    {
        var services = MainApplication.Services;
        try
        {
            (services.GetRequiredService<Context>() as MainApplication)?.RequestLibraryStart();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            if (action is not null)
                await action(services, timeout.Token).ConfigureAwait(false);
            await services.GetRequiredService<WidgetRenderer>().Updates.RefreshAsync().WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            services.GetRequiredService<ILogger<PlaybackWidgetProvider>>().LogWarning(exception, "Could not update the playback widget.");
        }
        finally
        {
            pending?.Finish();
        }
    }

#if DEBUG
    internal static void RequestPin(Context context)
    {
        using var provider = new ComponentName(context.PackageName!, JavaName);
        if (AppWidgetManager.GetInstance(context) is { IsRequestPinAppWidgetSupported: true } manager)
            manager.RequestPinAppWidget(provider, null, null);
    }
#endif
}

// A boot, an update of the app and, from Android 15, the end of the stopped state after a force stop start the process only through this
// receiver: the widget is drawn again with live PendingIntents. Without a widget nothing starts.
[BroadcastReceiver(Name = "com.pocketmusic.widget.WidgetRestartReceiver", Exported = false)]
[IntentFilter([Intent.ActionBootCompleted, Intent.ActionMyPackageReplaced])]
public sealed class WidgetRestartReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent?.Action is not (Intent.ActionBootCompleted or Intent.ActionMyPackageReplaced))
            return;
        using var provider = new ComponentName(context.PackageName!, PlaybackWidgetProvider.JavaName);
        if (AppWidgetManager.GetInstance(context)?.GetAppWidgetIds(provider) is { Length: > 0 })
            _ = PlaybackWidgetProvider.RefreshAsync(GoAsync());
    }
}

// The public widget provider only handles launcher updates. Button actions are private to the app.
[BroadcastReceiver(Name = "com.pocketmusic.widget.WidgetActionReceiver", Exported = false)]
public sealed class WidgetActionReceiver : BroadcastReceiver
{
    internal const string Previous = "com.pocketmusic.widget.PREVIOUS";
    internal const string Next = "com.pocketmusic.widget.NEXT";
    internal const string Like = "com.pocketmusic.widget.LIKE";

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent?.Action is Previous or Next)
        {
            var next = intent.Action == Next;
            _ = PlaybackWidgetProvider.RefreshAsync(GoAsync(), (services, token) =>
                services.GetRequiredService<MediaControllerPlaybackService>().SkipFromWidgetAsync(next, token));
        }
        else if (intent?.Action == Like && intent.HasExtra("liked"))
        {
            var id = intent.GetLongExtra("track", 0);
            var liked = intent.GetBooleanExtra("liked", false);
            _ = PlaybackWidgetProvider.RefreshAsync(GoAsync(), (services, token) =>
                services.GetRequiredService<WidgetContent>().SetFavoriteAsync(id, liked, token));
        }
    }
}
