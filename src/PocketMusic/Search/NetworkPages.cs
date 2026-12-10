using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Downloads;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.ViewModels;

namespace PocketMusic.Search;

/// <summary>
/// The page of an artist found in the network.
/// </summary>
/// <param name="BrowseId">
/// The ID of the artist.
/// </param>
/// <param name="Name">
/// The name.
/// </param>
public sealed record NetworkArtistRef(string BrowseId, string Name) : NavRef;

/// <summary>
/// The page of an album found in the network.
/// </summary>
/// <param name="BrowseId">
/// The ID of the album.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="Artist">
/// The artist.
/// </param>
public sealed record NetworkAlbumRef(string BrowseId, string Title, string? Artist) : NavRef;

/// <summary>
/// How a network page is loading.
/// </summary>
public enum NetworkLoad
{
    /// <summary>
    /// The page is being read.
    /// </summary>
    Loading,

    /// <summary>
    /// The page is read.
    /// </summary>
    Ready,

    /// <summary>
    /// The page could not be read.
    /// </summary>
    Failed,
}

/// <summary>
/// A track of a network album with its mark.
/// </summary>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="DurationMs">
/// The length, when it is known.
/// </param>
/// <param name="Owned">
/// «есть» or «нет».
/// </param>
public sealed record NetworkAlbumTrack(string Title, long? DurationMs, OwnedMark Owned);

/// <summary>
/// The entry page of an artist of the network: the discography. It is read when the page opens and when the owner repeats it.
/// </summary>
public sealed class NetworkArtistModel(NetworkArtistRef target, YouTubeArtistPage page) : ObservableObject
{
    private CancellationTokenSource? _loading;

    /// <summary>
    /// The artist.
    /// </summary>
    public NetworkArtistRef Target => target;

    /// <summary>
    /// How the page is loading.
    /// </summary>
    public NetworkLoad Load { get; private set; } = NetworkLoad.Loading;

    /// <summary>
    /// The albums, singles and EPs.
    /// </summary>
    public IReadOnlyList<ArtistRelease> Releases { get; private set; } = [];

    /// <summary>
    /// Reads the page.
    /// </summary>
    /// <returns>
    /// A task that completes when the page was read or failed.
    /// </returns>
    public async Task LoadAsync()
    {
        _loading?.Cancel();
        var cancellation = _loading = new CancellationTokenSource();
        Load = NetworkLoad.Loading;
        OnPropertyChanged(nameof(Load));
        var result = await page.OpenAsync(target.BrowseId, cancellation.Token).ConfigureAwait(true);
        if (cancellation.IsCancellationRequested)
            return;
        Load = result is null ? NetworkLoad.Failed : NetworkLoad.Ready;
        Releases = result?.Releases ?? [];
        OnPropertyChanged(nameof(Releases));
        OnPropertyChanged(nameof(Load));
    }

    /// <summary>
    /// Stops reading.
    /// </summary>
    public void Stop() => _loading?.Cancel();
}

/// <summary>
/// The page of an album of the network: the track list with what the collection has, and «Скачать альбом».
/// </summary>
public sealed class NetworkAlbumModel(NetworkAlbumRef target, YouTubeAlbums albums, CollectionMatcher matcher, AlbumTotals totals, NetworkAlbumDownloads downloads, ILogger<NetworkAlbumModel> logger)
    : ObservableObject
{
    private CancellationTokenSource? _loading;

    /// <summary>
    /// The album.
    /// </summary>
    public NetworkAlbumRef Target => target;

    /// <summary>
    /// How the page is loading.
    /// </summary>
    public NetworkLoad Load { get; private set; } = NetworkLoad.Loading;

    /// <summary>
    /// The tracks in the order of the release.
    /// </summary>
    public IReadOnlyList<NetworkAlbumTrack> Tracks { get; private set; } = [];

    /// <summary>
    /// Reads the page and marks the tracks.
    /// </summary>
    /// <returns>
    /// A task that completes when the page was read or failed.
    /// </returns>
    public async Task LoadAsync()
    {
        _loading?.Cancel();
        var cancellation = _loading = new CancellationTokenSource();
        Load = NetworkLoad.Loading;
        OnPropertyChanged(nameof(Load));
        var edition = await albums.OpenAsync(target.BrowseId, cancellation.Token).ConfigureAwait(true);
        if (cancellation.IsCancellationRequested)
            return;
        if (edition is null)
        {
            Load = NetworkLoad.Failed;
            OnPropertyChanged(nameof(Load));
            return;
        }

        var artist = edition.Artist ?? target.Artist;
        totals.Set(SourceName + ":" + target.BrowseId, [.. edition.Tracks.Select(t => new EditionTrackKey(t.Title ?? "", t.DurationMs))]);
        var rows = new List<NetworkAlbumTrack>();
        foreach (var track in edition.Tracks)
        {
            var title = track.Title ?? "";
            var mark = OwnedMark.None;
            if (title.Length > 0)
            {
                var raw = new RawResult(RawKind.Track, SourceName, track.VideoId ?? title, title, artist is null ? [] : [artist], target.Title, track.DurationMs, 1.0);
                try
                {
                    mark = await matcher.TrackAsync(ResultNormalizer.Normalize(raw), cancellation.Token).ConfigureAwait(true);
                }
                catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
                {
                    logger.LogWarning(ex, "A track of the album could not be matched.");
                }
            }

            rows.Add(new NetworkAlbumTrack(title, track.DurationMs, mark));
        }

        Tracks = rows;
        Load = NetworkLoad.Ready;
        OnPropertyChanged(nameof(Tracks));
        OnPropertyChanged(nameof(Load));
    }

    /// <summary>
    /// Enqueues the whole album, every track through the matching of a known target.
    /// </summary>
    /// <returns>
    /// A task with how it ended.
    /// </returns>
    public Task<AlbumDownloadResult> DownloadAsync() => downloads.DownloadAsync(target.BrowseId, target.Title, target.Artist);

    /// <summary>
    /// Stops reading.
    /// </summary>
    public void Stop() => _loading?.Cancel();

    private const string SourceName = "YouTubeMusic";
}

/// <summary>
/// Registers the pages of network artists and albums.
/// </summary>
public static class NetworkPages
{
    /// <summary>
    /// Adds the routes.
    /// </summary>
    /// <param name="pages">
    /// The registry of the shell.
    /// </param>
    /// <param name="services">
    /// The services.
    /// </param>
    public static void Register(PageRegistry pages, IServiceProvider services)
    {
        pages.Register<NetworkArtistRef>(
            target => new NetworkArtistModel(target, services.GetRequiredService<YouTubeArtistPage>()),
            model => new NetworkArtistView((NetworkArtistModel)model, services.GetService<ShellViewModel>(), services.GetService<INavigator>()));
        pages.Register<NetworkAlbumRef>(
            target => new NetworkAlbumModel(target, services.GetRequiredService<YouTubeAlbums>(), services.GetRequiredService<CollectionMatcher>(),
                services.GetRequiredService<AlbumTotals>(), services.GetRequiredService<NetworkAlbumDownloads>(), services.GetRequiredService<ILogger<NetworkAlbumModel>>()),
            model => new NetworkAlbumView((NetworkAlbumModel)model, services.GetService<ShellViewModel>()));
    }
}

internal static class NetworkPageParts
{
    internal static Control Header(string title, ShellViewModel? shell)
    {
        var header = new Grid { ColumnDefinitions = new("Auto,*"), MinHeight = 48, Margin = new Thickness(4, 0, 16, 0) };
        header.Place(Ui.IconButton(Icons.ArrowBack, Strings.LibBack, () => shell?.HandleBack()), 0);
        var text = Ui.Text(title, "Title2", 1);
        text.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetHeadingLevel(text, 1);
        header.Place(text, 1);
        return header;
    }

    internal static Control Notice(string name, string glyph, string title, string text, string? action = null, Action? click = null)
    {
        var state = action is null || click is null
            ? new EmptyState(glyph, title, text) { Name = name, Margin = new Thickness(24, 40) }
            : new EmptyState(glyph, title, text, action, new CommunityToolkit.Mvvm.Input.RelayCommand(click)) { Name = name, Margin = new Thickness(24, 40) };
        foreach (var button in state.Children.OfType<Button>())
        {
            button.HorizontalAlignment = HorizontalAlignment.Center;
            if (button.Content is string label)
                AutomationProperties.SetName(button, label);
        }

        return state;
    }
}

/// <summary>
/// The view of <see cref="NetworkArtistModel"/>.
/// </summary>
public sealed class NetworkArtistView : Grid
{
    private readonly NetworkArtistModel _model;
    private readonly INavigator? _navigator;
    private readonly StackPanel _content = new() { Name = "NetworkArtistContent", Spacing = 4, Margin = new Thickness(0, 8, 0, 24) };

    /// <summary>
    /// Creates the view.
    /// </summary>
    /// <param name="model">
    /// The page.
    /// </param>
    /// <param name="shell">
    /// The shell: the back button.
    /// </param>
    /// <param name="navigator">
    /// Opens the page of an album.
    /// </param>
    public NetworkArtistView(NetworkArtistModel model, ShellViewModel? shell, INavigator? navigator)
    {
        _model = model;
        _navigator = navigator;
        Name = "NetworkArtist";
        RowDefinitions = new RowDefinitions("Auto,*");
        this.Place(NetworkPageParts.Header(model.Target.Name, shell), 0);
        this.Place(new ScrollViewer { Content = _content }, 0, 1);
        ViewLifetime.Observe(this, model, _ => Rebuild());
        AttachedToVisualTree += (_, _) => _ = model.LoadAsync();
        DetachedFromVisualTree += (_, _) => model.Stop();
    }

    private void Rebuild()
    {
        _content.Children.Clear();
        switch (_model.Load)
        {
            case NetworkLoad.Loading:
                _content.Children.Add(Ui.Text(OnlineSearchTexts.Searching, "Subhead"));
                break;
            case NetworkLoad.Failed:
                _content.Children.Add(NetworkPageParts.Notice("NetworkArtistFailed", Icons.CloudOff, OnlineSearchTexts.Unreachable, "",
                    OnlineSearchTexts.Retry, () => _ = _model.LoadAsync()));
                break;
            default:
                var heading = Ui.Text(OnlineSearchTexts.Discography, "Title2");
                heading.Margin = new Thickness(16, 0);
                AutomationProperties.SetHeadingLevel(heading, 2);
                _content.Children.Add(heading);
                if (_model.Releases.Count == 0)
                    _content.Children.Add(NetworkPageParts.Notice("NetworkArtistEmpty", Icons.Album, OnlineSearchTexts.NothingFoundTitle, ""));
                foreach (var release in _model.Releases)
                {
                    var item = release;
                    var line = item.Year is { } year ? $"{item.Type} · {year}" : item.Type;
                    var row = new Button { Name = "Release." + item.BrowseId, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, MinHeight = 56 };
                    row.Classes.AddRange(["text", "flat"]);
                    row.Content = new StackPanel { Children = { Ui.Text(item.Title, "Headline", 2), Ui.Text(line, "Subhead") } };
                    AutomationProperties.SetName(row, item.Title + ", " + line);
                    row.Click += (_, _) => _navigator?.Open(new NetworkAlbumRef(item.BrowseId, item.Title, _model.Target.Name));
                    _content.Children.Add(row);
                }

                break;
        }
    }
}

/// <summary>
/// The view of <see cref="NetworkAlbumModel"/>.
/// </summary>
public sealed class NetworkAlbumView : Grid
{
    private readonly NetworkAlbumModel _model;
    private readonly StackPanel _content = new() { Name = "NetworkAlbumContent", Spacing = 4, Margin = new Thickness(0, 8, 0, 24) };

    /// <summary>
    /// Creates the view.
    /// </summary>
    /// <param name="model">
    /// The page.
    /// </param>
    /// <param name="shell">
    /// The shell: the back button.
    /// </param>
    public NetworkAlbumView(NetworkAlbumModel model, ShellViewModel? shell)
    {
        _model = model;
        Name = "NetworkAlbum";
        RowDefinitions = new RowDefinitions("Auto,*");
        this.Place(NetworkPageParts.Header(model.Target.Title, shell), 0);
        this.Place(new ScrollViewer { Content = _content }, 0, 1);
        ViewLifetime.Observe(this, model, _ => Rebuild());
        AttachedToVisualTree += (_, _) => _ = model.LoadAsync();
        DetachedFromVisualTree += (_, _) => model.Stop();
    }

    private async Task DownloadAsync()
    {
        var result = await _model.DownloadAsync().ConfigureAwait(true);
        var text = result switch
        {
            { Unavailable: true } => OnlineSearchTexts.Unreachable,
            { Queued: 0 } => OnlineSearchTexts.AlbumNothingFits,
            { Skipped: > 0 } => OnlineSearchTexts.AlbumStartedWithSkipped(result.Skipped),
            _ => OnlineSearchTexts.DownloadStarted,
        };
        Ui.Service<SnackbarQueue>()?.Show(new SnackbarMessage(text));
    }

    private void Rebuild()
    {
        _content.Children.Clear();
        switch (_model.Load)
        {
            case NetworkLoad.Loading:
                _content.Children.Add(Ui.Text(OnlineSearchTexts.Searching, "Subhead"));
                break;
            case NetworkLoad.Failed:
                _content.Children.Add(NetworkPageParts.Notice("NetworkAlbumFailed", Icons.CloudOff, OnlineSearchTexts.Unreachable, "",
                    OnlineSearchTexts.Retry, () => _ = _model.LoadAsync()));
                break;
            default:
                var download = Ui.Button(OnlineSearchTexts.DownloadAlbum, () => _ = DownloadAsync(), "primary");
                download.Name = "DownloadAlbum";
                download.HorizontalAlignment = HorizontalAlignment.Center;
                _content.Children.Add(download);
                foreach (var track in _model.Tracks)
                {
                    var mark = track.Owned.State == OwnedState.Yes ? OnlineSearchTexts.Owned : OnlineSearchTexts.Missing;
                    var line = new Grid { ColumnDefinitions = new("*,Auto"), MinHeight = 48, Margin = new Thickness(16, 0) };
                    line.Place(Ui.Text(track.Title, "Body", 2), 0);
                    var label = Ui.Text(mark, "Subhead");
                    label.VerticalAlignment = VerticalAlignment.Center;
                    line.Place(label, 1);
                    AutomationProperties.SetName(line, track.Title + ", " + mark);
                    _content.Children.Add(line);
                }

                break;
        }
    }
}
