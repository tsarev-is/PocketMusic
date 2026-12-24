using Android.Content.PM;
using Android.Content.Res;
using Android.OS;
using Android.Window;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem;
using Microsoft.Extensions.DependencyInjection;
using Avalonia.Android;
using PocketMusic.Android.Storage;
using PocketMusic.Android.Playback;
using PocketMusic.Android.Import;
using PocketMusic.Core.Library.Import;
using Microsoft.Extensions.Logging;
using PocketMusic.Android.Shell;

namespace PocketMusic.Android;

[Activity(
    Label = "Pocket Music",
    Theme = "@style/AppTheme",
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.Orientation
        | ConfigChanges.ScreenSize
        | ConfigChanges.UiMode
        | ConfigChanges.ScreenLayout
        | ConfigChanges.SmallestScreenSize
        | ConfigChanges.FontScale
        | ConfigChanges.Density
        | ConfigChanges.KeyboardHidden)]
[IntentFilter(
    [global::Android.Content.Intent.ActionSend, global::Android.Content.Intent.ActionSendMultiple],
    Categories = [global::Android.Content.Intent.CategoryDefault],
    DataMimeTypes = ["audio/*", "application/ogg", "video/webm", "application/zip", "application/x-zip-compressed", "application/octet-stream"])]
[IntentFilter(
    [global::Android.Content.Intent.ActionView],
    Categories = [global::Android.Content.Intent.CategoryDefault],
    DataMimeTypes = ["audio/*", "application/zip"])]
[IntentFilter([global::Android.Content.Intent.ActionSend], Categories = [global::Android.Content.Intent.CategoryDefault], DataMimeType = "text/plain")]
[IntentFilter([global::Android.Content.Intent.ActionView], Categories = [global::Android.Content.Intent.CategoryDefault], DataSchemes = ["http", "https"])]
[IntentFilter([global::Android.Content.Intent.ActionView],
    Categories = [global::Android.Content.Intent.CategoryDefault, global::Android.Content.Intent.CategoryBrowsable],
    DataScheme = PocketMusic.Core.Sources.Soulseek.SoulseekLink.Scheme, DataHost = "soulseek")]
// A shared track: «Открыть в Pocket Music» of the page of the site comes here, and so does every such link once the owner of the phone lets the
// app open the links of the site (Settings → Apps → Pocket Music → Open by default).
[IntentFilter([global::Android.Content.Intent.ActionView],
    Categories = [global::Android.Content.Intent.CategoryDefault, global::Android.Content.Intent.CategoryBrowsable],
    DataScheme = "https", DataHost = PocketMusic.Core.Sharing.ShareLinks.Host, DataPathPrefix = PocketMusic.Core.Sharing.ShareLinks.PathPrefix)]
[IntentFilter(
    [global::Android.Content.Intent.ActionSend],
    Categories = [global::Android.Content.Intent.CategoryDefault],
    DataMimeTypes = ["application/json", "text/csv", "text/comma-separated-values", "audio/x-mpegurl", "application/vnd.apple.mpegurl", "audio/mpegurl"])]
public class MainActivity : AvaloniaMainActivity
{
    internal volatile bool IsResumed;

    // The shell outlives the activity, and the first start does not create it only to say that it is in front.
    private static bool s_inBackground;

    private static Action? s_nextResume;

    /// <summary>
    /// Runs an action once, when the activity is in front again after the window it has just opened.
    /// </summary>
    internal static void OnNextResume(Action action) => s_nextResume = action;

    private static void SetInBackground(bool value)
    {
        if (s_inBackground == value) return;
        s_inBackground = value;
        MainApplication.Services.GetRequiredService<PocketMusic.Shell.ShellViewModel>().IsInBackground = value;
    }

    // The volume keys belong to the computer the music is on, also while it is paused.
    private void FollowVolume()
    {
        var token = MainApplication.Services.GetRequiredService<PocketMusic.Core.Sync.RemotePlayback>().Chosen is null ? null
            : MainApplication.Services.GetRequiredService<PlaybackSessionState>().Token;
        if (token is not null || MediaController is not null)
            MediaController = token is null ? null : new global::Android.Media.Session.MediaController(this, token);
    }

    protected override void OnPause()
    {
        IsResumed = false;
        MainApplication.Services.GetRequiredService<PocketMusic.Core.Sync.RemotePlayback>().Changed -= FollowVolume;
        // A warm-up still under way is of no use to an activity that leaves the front.
        _warming?.Cancel();
        _warming = null;
        base.OnPause();
    }

    protected override void OnResume()
    {
        base.OnResume();
        IsResumed = true;
        MainApplication.Services.GetRequiredService<PocketMusic.Core.Sync.RemotePlayback>().Changed += FollowVolume;
        FollowVolume();
        MainApplication.Services.GetRequiredService<ComputerRouting>().Refresh();
        if (Interlocked.Exchange(ref s_nextResume, null) is { } returned)
            Avalonia.Threading.Dispatcher.UIThread.Post(returned);
        // First of all: the work nobody waits for ends before the first frame.
        MainApplication.Services.GetRequiredService<PocketMusic.Core.Platform.AppPresence>().IsVisible = true;
        MainApplication.Services.GetRequiredService<AudioOutputMonitor>().Refresh();
        // A permission revoked in the system settings while the app stayed in memory turns car mode off with its hint.
        MainApplication.Services.GetRequiredService<PocketMusic.Shell.CarModeController>().RefreshAccess();
        SetInBackground(false);
        MainApplication.Services.GetRequiredService<PocketMusic.Core.Sources.Soulseek.SoulseekSession>().SetForeground(true);

        // Refresh the collection grant when returning from the system picker or the background.
        MainApplication.Services.GetRequiredService<AndroidStorageAccess>().Refresh();

        // The process may live for days while music plays: the check follows the opening of the app, not the start of the process.
        _ = Task.Run(() => MainApplication.Services.GetRequiredService<PocketMusic.Core.Updates.AppUpdater>().CheckAtOpeningAsync());

        // The navigation mode or the back gesture sensitivity may have changed in the system settings.
        MainApplication.Services.GetRequiredService<AndroidSystemGestureInsets>().Refresh(this);

        // Back in front: queued downloads can be scheduled again (only a visible app may start a user-initiated job).
        _ = Task.Run(() => MainApplication.RecheckDownloadsAsync(MainApplication.Services));
        _ = Task.Run(() => Work.EditionScheduler.CatchUpAsync(ApplicationContext!, MainApplication.Services));
        _ = Task.Run(() => Work.RecapScheduler.CatchUpAsync(ApplicationContext!, MainApplication.Services));
        // A network track pressed soon does not wait for Python to import yt-dlp.
        if (MainApplication.Services.GetRequiredService<PocketMusic.Core.NetworkTracks.INetworkTrackAccess>().Refusal
            == PocketMusic.Core.NetworkTracks.NetworkTrackRefusal.None)
        {
            _warming?.Cancel();
            _warming = new CancellationTokenSource();
            var token = _warming.Token;
            _ = Task.Run(() => WarmExtractorAsync(token));
        }
    }

    private static async Task WarmExtractorAsync(CancellationToken token)
    {
        try
        {
            await MainApplication.Services.GetRequiredService<PocketMusic.Core.Extractor.ExtractorRuntime>().WarmAsync(token).ConfigureAwait(false);
        }
        catch (System.OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            MainApplication.Services.GetRequiredService<ILogger<MainActivity>>().LogInformation(
                "The resident extractor was not started ahead ({ErrorType}).", exception.GetType().Name);
        }
    }

    /// <inheritdoc />
    public override bool DispatchTouchEvent(global::Android.Views.MotionEvent? ev)
    {
        Shell.CancelledFingers.End(this, ev);
        return base.DispatchTouchEvent(ev);
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);

        // Coming back from the background, the bars lose the icons' colour of the page on top (Now Playing is always dark).
        if (hasFocus && Window is { } window)
        {
            SystemBars.Apply(window);
        }
    }

    private const string ReceivedExtra = "pm.import.received";

    internal static MainActivity? Current { get; private set; }

    private SplashScreenView? _startupSplash;
    private bool _framePresented;

    // The start of the resident extractor ahead, ended when the activity leaves the front.
    private CancellationTokenSource? _warming;

    private sealed class StartupSplash(MainActivity activity) : Java.Lang.Object, ISplashScreenOnExitAnimationListener
    {
        public void OnSplashScreenExit(SplashScreenView view)
        {
            if (activity._framePresented)
                view.Remove();
            else
                activity._startupSplash = view;
        }
    }

    private void ObserveFirstFrame(Visual visual)
    {
        if (TopLevel.GetTopLevel(visual) is { } top)
        {
            // The first callback runs before rendering. Keep the system splash over the Android surface
            // until the next render tick, so its uninitialised buffer is never exposed.
            top.RequestAnimationFrame(_ => top.RequestAnimationFrame(_ => FinishStartupFrame()));
            return;
        }

        visual.AttachedToVisualTree += OnAttached;
        void OnAttached(object? sender, VisualTreeAttachmentEventArgs args)
        {
            visual.AttachedToVisualTree -= OnAttached;
            ObserveFirstFrame(visual);
        }
    }

    private void FinishStartupFrame()
    {
        if (_framePresented) return;
        _framePresented = true;
        _startupSplash?.Remove();
        _startupSplash = null;

        // A slow first start can set the bars before the window is ready, which then keeps the icons of the other theme.
        if (Window is { } window)
        {
            SystemBars.Apply(window);
        }

        (Application as MainApplication)?.RequestLibraryStart();
    }

    // The interface language the pages of the shell were built in. The system makes the activity anew after a change of the app
    // language; the view models (tab, its stack, «Сейчас играет») are singletons and stay, the pages are built again in the new language.
    private static string? s_viewLanguage;

    protected override void AttachBaseContext(global::Android.Content.Context? @base) => base.AttachBaseContext(Shell.AndroidLanguage.Wrap(@base));

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        Shell.AndroidLanguage.Apply(this);
        if (s_viewLanguage is not null && s_viewLanguage != Shell.AndroidLanguage.Applied)
            MainApplication.Services.GetRequiredService<PocketMusic.Shell.ShellViewModel>().DropPageViews();
        s_viewLanguage = Shell.AndroidLanguage.Applied;
        Current = this;
        SplashScreen?.SetOnExitAnimationListener(new StartupSplash(this));
        base.OnCreate(savedInstanceState);
        if (Content is Visual visual)
            ObserveFirstFrame(visual);
        Window?.DecorView?.PostDelayed(FinishStartupFrame, 3000);
        _ = MainApplication.Services.GetRequiredService<MediaControllerPlaybackService>().ConnectAsync();
        MainApplication.Services.GetRequiredService<AndroidSystemGestureInsets>().Attach(this);
        HeadingAccessibility.Attach(this);
        SystemBars.KeepAfterSurface(this);
        MainApplication.Services.GetRequiredService<AndroidCarAccess>().Follow(this);

        // The mark that an intent was handled lives with the process. When the system has ended it and the app is opened again from
        // «Недавние», the first intent comes once more: the shared link or the tap on a notification is an old one then. Shared files are
        // taken again when they were not received before the process ended.
        var listed = s_sharedFiles.Value.Open(savedInstanceState?.GetString(PendingListState));
        if (savedInstanceState is null && Intent?.Flags.HasFlag(global::Android.Content.ActivityFlags.LaunchedFromHistory) != true)
        {
            ReceiveFiles(Intent);
            OpenDownloads(Intent);
            OpenWidget(Intent);
        }
        else
        {
            var left = s_sharedFiles.Value.Again(savedInstanceState?.GetStringArrayList(PendingFilesState)?.ToList() ?? listed, SharedFiles(Intent).Select(uri => uri.ToString()!));
            TakeFiles(left.Select(address => global::Android.Net.Uri.Parse(address)!).ToList());
        }

        CleanSharedImages(recreated: savedInstanceState is not null);
        NetworkStartDebug.Handle(Intent);
#if DEBUG
        PlaybackDebug.Handle(Intent);
        DataSafetyDebug.Handle(Intent);
        InsetsDebug.Handle(this, Intent);
        PocketMusic.Android.Work.ThermalDebug.Handle(Intent);
        PocketMusic.Android.Work.UpgradeTrafficDebug.Handle(Intent);
        PocketMusic.Android.Work.RecapDebug.Handle(Intent);
#endif
#if DEBUG || SOUND_MEASURE
        PocketMusic.Android.Work.SoundDebug.Handle(Intent);
#endif
    }

    private const string PendingFilesState = "pm.import.pending";
    private const string PendingListState = "pm.import.pending.list";

    private static readonly Lazy<PocketMusic.Core.Sources.Imports.SharedFileLedger> s_sharedFiles = new(() => new(System.IO.Path.Combine(
        MainApplication.Services.GetRequiredService<PocketMusic.Core.Platform.IAppDirectories>().NoBackupDirectory, "shared-files")));

    protected override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        var saved = s_sharedFiles.Value.Save();
        if (saved.Addresses is { } pending)
            outState.PutStringArrayList(PendingFilesState, [.. pending]);
        else if (saved.FileName is { } name)
            outState.PutString(PendingListState, name);
    }

    private static bool s_opened;

    // The pictures of the recaps live until the app is opened again, also when the process has gone on playing since. An activity the system
    // only makes anew, after a change of the language for one, is the same opening: the chosen app may still be reading.
    private static void CleanSharedImages(bool recreated)
    {
        if (recreated && s_opened)
            return;

        s_opened = true;
        var services = MainApplication.Services;
        var files = services.GetRequiredService<PocketMusic.Core.Platform.SharedImageFiles>();
        files.StartLaunch();
        _ = Task.Run(() =>
        {
            try
            {
                if (files.Clean() is > 0 and var left)
                    services.GetRequiredService<ILogger<MainActivity>>().LogWarning("The shared pictures of {Count} openings could not be deleted.", left);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                services.GetRequiredService<ILogger<MainActivity>>().LogWarning(exception, "The shared pictures could not be deleted.");
            }
        });
    }

    /// <summary>
    /// A file sent by «Поделиться» or «Открыть с помощью»: it is copied into staging at once, while the sender's access to it lives.
    /// </summary>
    /// <param name="intent">
    /// The intent that started or came to the activity.
    /// </param>
    private void ReceiveFiles(global::Android.Content.Intent? intent)
    {
        // An http(s) view is a link. Its data address must not be collected as a file.
        if (PocketMusic.Core.Sources.Imports.ShareIntake.IsHttpView(intent?.Action, intent?.Data?.Scheme))
        {
            if (intent!.GetBooleanExtra(ReceivedExtra, false))
            {
                return;
            }

            intent.PutExtra(ReceivedExtra, true);
            // A link of the site of the app is a track someone sent: its card opens, and nothing plays or downloads without a press. A link
            // of the site that cannot be read is no download either: the search says there is no link in it.
            if (PocketMusic.Core.Sharing.ShareLinks.IsSiteLink(intent.DataString))
            {
                _ = PocketMusic.Core.Sharing.ShareLinks.Read(intent.DataString) is { } carried ? OpenSharedTrackAsync(carried) : ReceiveTextAsync(null, offer: true);
                return;
            }

            _ = ReceiveTextAsync(intent.DataString);
            return;
        }

        if (PocketMusic.Core.Sources.Imports.ShareIntake.IsAppLinkView(intent?.Action, intent?.Data?.Scheme))
        {
            if (!intent!.GetBooleanExtra(ReceivedExtra, false))
            {
                intent.PutExtra(ReceivedExtra, true);
                _ = ReceiveTextAsync(intent.DataString, offer: true);
            }

            return;
        }

        // Only the addresses are taken here, on the main thread; asking a provider for a name can be slow.
        // A text/plain share that also carries a stream is a file (a list, a CSV), not a link.
        var uris = ImportIntentReader.Read(intent);
        if (intent is { } shared && PocketMusic.Core.Sources.Imports.ShareIntake.IsPlainTextLink(shared.Action, shared.Type, uris.Count > 0))
        {
            if (!shared.GetBooleanExtra(ReceivedExtra, false))
            {
                shared.PutExtra(ReceivedExtra, true);
                _ = ReceiveTextAsync(shared.Action == global::Android.Content.Intent.ActionView ? shared.DataString : shared.GetStringExtra(global::Android.Content.Intent.ExtraText));
            }
            return;
        }

        if (uris.Count == 0)
        {
            return;
        }

        // A recreated activity (rotation) gets the same intent again: a file is taken once.
        if (intent?.GetBooleanExtra(ReceivedExtra, false) == true)
        {
            return;
        }

        intent?.PutExtra(ReceivedExtra, true);
        TakeFiles(uris);
    }

    // The files of a share; none for a link, which is not a file.
    private static IReadOnlyList<global::Android.Net.Uri> SharedFiles(global::Android.Content.Intent? intent)
    {
        if (PocketMusic.Core.Sources.Imports.ShareIntake.IsHttpView(intent?.Action, intent?.Data?.Scheme) ||
            PocketMusic.Core.Sources.Imports.ShareIntake.IsAppLinkView(intent?.Action, intent?.Data?.Scheme))
            return [];
        var uris = ImportIntentReader.Read(intent);
        return PocketMusic.Core.Sources.Imports.ShareIntake.IsPlainTextLink(intent?.Action, intent?.Type, uris.Count > 0) ? [] : uris;
    }

    private void TakeFiles(IReadOnlyList<global::Android.Net.Uri> uris)
    {
        if (uris.Count == 0)
        {
            return;
        }

        var addresses = uris.Select(uri => uri.ToString()!).ToList();
        s_sharedFiles.Value.Take(addresses);
        var import = MainApplication.Services.GetRequiredService<ImportService>();
        var logger = MainApplication.Services.GetRequiredService<ILogger<MainActivity>>();
        var context = ApplicationContext ?? this;
        _ = Task.Run(async () =>
        {
            try
            {
                if (uris.Count == 1)
                {
                    try
                    {
                        if (await TryHistoryImportAsync(context, uris[0]).ConfigureAwait(false))
                        {
                            s_sharedFiles.Value.Receive(addresses);
                            return;
                        }
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        logger.LogWarning(exception, "Could not inspect a shared document for history import.");
                    }
                }

                var sources = uris.Select(uri => ImportIntentReader.Describe(context, uri)).ToList();
                await import.ReceiveAsync(ImportOrigin.Share, sources, settled: address => s_sharedFiles.Value.Receive([address])).ConfigureAwait(false);
                s_sharedFiles.Value.Receive(addresses);
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Receiving the shared files failed.");
            }
        });
    }

    /// <summary>
    /// Copies one shared file into the cache and, when it is an export, opens the history import. An audio file is left for the audio import.
    /// </summary>
    /// <param name="context">
    /// The context that can read the address.
    /// </param>
    /// <param name="uri">
    /// The shared file.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the history screen took the file.
    /// </returns>
    private static async Task<bool> TryHistoryImportAsync(global::Android.Content.Context context, global::Android.Net.Uri uri)
    {
        if (uri.Scheme != "content")
            return false;

        var described = ImportIntentReader.Describe(context, uri);
        var services = MainApplication.Services;
        var streams = services.GetRequiredService<PocketMusic.Core.Platform.IImportStreams>();
        var cache = services.GetRequiredService<PocketMusic.Core.Sources.Imports.HistoryExportCache>();
        using var input = streams.OpenRead(described.Reference);
        if (await cache.CopyAsync(input, described.DisplayName, shared: true).ConfigureAwait(false) is not { } path)
            return false;

        var archive = PocketMusic.Core.Sources.Imports.ExportArchive.Recognize(path);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var target = PocketMusic.Imports.AccountTransferPages.SharedExport(archive,
                new(described.DisplayName, path, DeleteAfterRead: true));
            var opened = services.GetRequiredService<PocketMusic.Shell.INavigator>().Open(target);
            if (!opened)
                services.GetRequiredService<PocketMusic.Core.Platform.IPublishFileSystem>().Delete(path);
        });
        return true;
    }

    private static IEnumerable<string> WebAddresses(string text)
    {
        using var matcher = global::Android.Util.Patterns.WebUrl!.Matcher(text);
        while (matcher.Find())
        {
            if (matcher.Start() > 0 && text[matcher.Start() - 1] is '@' or '/') continue;
            if (matcher.Group() is not { Length: > 0 } address) continue;
            yield return address.Contains("://", StringComparison.Ordinal) ? address : "https://" + address;
        }
    }

    private static async Task OpenSharedTrackAsync(PocketMusic.Core.Sharing.SharedTrack track)
    {
        try
        {
            await MainApplication.Services.GetRequiredService<PocketMusic.Downloads.ILinkIntake>().OpenSharedTrackAsync(track);
        }
        catch (Exception exception)
        {
            MainApplication.Services.GetRequiredService<ILogger<MainActivity>>().LogError(exception, "Opening the shared track failed.");
        }
    }

    private static async Task ReceiveTextAsync(string? text, bool offer = false)
    {
        try
        {
            var intake = MainApplication.Services.GetRequiredService<PocketMusic.Downloads.ILinkIntake>();
            await (offer ? intake.OfferAsync(text ?? "") : intake.ReceiveAsync(PocketMusic.Core.Sources.Imports.ShareIntake.LinkText(text ?? "", WebAddresses)));
        }
        catch (Exception exception)
        {
            MainApplication.Services.GetRequiredService<ILogger<MainActivity>>().LogError(exception, "Receiving the shared text failed.");
        }
    }

    /// <summary>
    /// «Открыть» of the download notification: «Загрузки» opens in «Библиотека».
    /// </summary>
    /// <param name="intent">
    /// The intent that started or came to the activity.
    /// </param>
    private static void OpenDownloads(global::Android.Content.Intent? intent)
    {
        if (intent?.GetStringExtra(PocketMusic.Android.Downloads.DownloadNotifications.OpenExtra) == PocketMusic.Android.Work.FollowNotifications.OpenSubscriptions)
        {
            // The notification of new releases opens «Подписки» in «Библиотека».
            intent.RemoveExtra(PocketMusic.Android.Downloads.DownloadNotifications.OpenExtra);
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                MainApplication.Services.GetRequiredService<PocketMusic.Shell.ShellViewModel>().SelectTab(PocketMusic.Shell.TabId.Library);
                MainApplication.Services.GetRequiredService<PocketMusic.Shell.INavigator>().Open(new PocketMusic.Discography.FollowedArtistsRef());
            });
            return;
        }

        if (intent?.GetStringExtra(PocketMusic.Android.Downloads.DownloadNotifications.OpenExtra) == PocketMusic.Android.Updates.AppUpdateNotifications.OpenUpdate)
        {
            // The notification of a new version goes straight to the system dialog of the installation.
            intent.RemoveExtra(PocketMusic.Android.Downloads.DownloadNotifications.OpenExtra);
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                _ = MainApplication.Services.GetRequiredService<PocketMusic.Settings.AppUpdateViewModel>().InstallAsync());
            return;
        }

        if (intent?.GetStringExtra(PocketMusic.Android.Downloads.DownloadNotifications.OpenExtra) != PocketMusic.Android.Downloads.DownloadNotifications.OpenDownloads)
        {
            return;
        }

        intent.RemoveExtra(PocketMusic.Android.Downloads.DownloadNotifications.OpenExtra);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            MainApplication.Services.GetRequiredService<PocketMusic.Shell.ShellViewModel>().OpenDownloadsFromOutside());
    }

    private static void OpenWidget(global::Android.Content.Intent? intent)
    {
        if (intent?.GetStringExtra(Widget.WidgetRenderer.OpenExtra) != Widget.WidgetRenderer.OpenPlayer)
            return;

        intent.RemoveExtra(Widget.WidgetRenderer.OpenExtra);
        _ = OpenAfterRestoreAsync();
    }

    private static async Task OpenAfterRestoreAsync()
    {
        var services = MainApplication.Services;
        await services.GetRequiredService<MediaControllerPlaybackService>().ConnectAsync().ConfigureAwait(false);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            services.GetRequiredService<PocketMusic.Shell.ShellViewModel>().OpenFromWidget());
    }

    protected override void OnNewIntent(global::Android.Content.Intent? intent)
    {
        base.OnNewIntent(intent);
        ReceiveFiles(intent);
        OpenDownloads(intent);
        OpenWidget(intent);
        NetworkStartDebug.Handle(intent);
#if DEBUG || SOUND_MEASURE
        PocketMusic.Android.Work.SoundDebug.Handle(intent);
#endif
#if DEBUG
        PlaybackDebug.Handle(intent);
        DataSafetyDebug.Handle(intent);
        InsetsDebug.Handle(this, intent);
        PocketMusic.Android.Work.ThermalDebug.Handle(intent);
        PocketMusic.Android.Work.UpgradeTrafficDebug.Handle(intent);
        PocketMusic.Android.Work.RecapDebug.Handle(intent);
        if (intent?.GetStringExtra("pm.screen") is not ("gallery" or "extractor" or "outbound-log" or "external-services" or "privacy-check")) return;
        Intent = intent;
        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IActivityApplicationLifetime lifetime)
            Content = lifetime.MainViewFactory?.Invoke();
#endif
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, global::Android.Content.Intent? data)
    {
        if (requestCode == Import.AndroidPhoneMusic.DeleteRequest)
            MainApplication.Services.GetRequiredService<Import.AndroidPhoneMusic>().Complete(this, requestCode, resultCode == Result.Ok);
        if (requestCode == AndroidStorageAccess.TreeRequest)
            MainApplication.Services.GetRequiredService<AndroidStorageAccess>().Complete(resultCode == Result.Ok ? data : null);
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == AndroidCoverPicker.Request)
            ((AndroidCoverPicker)MainApplication.Services.GetRequiredService<PocketMusic.Library.IImagePicker>())
                .Complete(resultCode == Result.Ok ? data?.Data : null);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, [global::Android.Runtime.GeneratedEnum] Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == AndroidCarAccess.PermissionRequest)
            MainApplication.Services.GetRequiredService<AndroidCarAccess>().Complete(grantResults.FirstOrDefault(Permission.Denied) == Permission.Granted);
        if (requestCode == Import.AndroidPhoneMusic.ReadRequest)
            MainApplication.Services.GetRequiredService<Import.AndroidPhoneMusic>().Complete(this, requestCode, grantResults.FirstOrDefault(Permission.Denied) == Permission.Granted);
        if (requestCode == PocketMusic.Android.Search.AndroidSpeechInput.PermissionRequest)
            MainApplication.Services.GetRequiredService<PocketMusic.Android.Search.AndroidSpeechInput>()
                .CompletePermission(grantResults.Length > 0 && grantResults[0] == Permission.Granted);
    }

    protected override void OnStop()
    {
        // The system may open a new activity before it ends this one: the app stays in front then.
        if (Current is not null && Current != this)
        {
            base.OnStop();
            return;
        }

        MainApplication.Services.GetRequiredService<PocketMusic.Core.Sources.Soulseek.SoulseekSession>().SetForeground(false);
        // Listening does not go on in the background.
        MainApplication.Services.GetService<PocketMusic.Android.Search.AndroidSpeechInput>()?.CancelAttempt();
        SetInBackground(true);
        MainApplication.Services.GetRequiredService<PocketMusic.Core.Platform.AppPresence>().IsVisible = false;
        _ = Task.Run(() => Work.DeviceLinkJobs.Schedule(ApplicationContext!, MainApplication.Services, once: true));
        base.OnStop();
    }

    protected override void OnDestroy()
    {
        MainApplication.Services.GetRequiredService<Import.AndroidPhoneMusic>().Destroy(this);
        ((AndroidCoverPicker)MainApplication.Services.GetRequiredService<PocketMusic.Library.IImagePicker>()).Destroy(this);
        MainApplication.Services.GetRequiredService<AndroidCarAccess>().Destroy(this);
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
        MainApplication.Services.GetRequiredService<AndroidSystemGestureInsets>().Refresh(this);
    }
}
