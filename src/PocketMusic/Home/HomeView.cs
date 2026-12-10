using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Home;

/// <summary>
/// The root of «Главная»: a header that leaves on scrolling down and returns on scrolling up, then «Продолжить»,
/// «Недавно добавлено» and «Любимое» in a fixed order, or the empty state.
/// </summary>
public sealed class HomeView : Grid
{
    private readonly HomeViewModel _model;
    private readonly ScrollViewer _scroll = new() { Name = "HomeScroll" };
    private readonly StackPanel _sections = new() { Name = "HomeSections", Spacing = 24 };
    private readonly RootHeader _header;
    private readonly TranslateTransform _headerShift = new();
    private readonly StackPanel _continue = new() { Name = "ContinueSection", Spacing = 12, Margin = new Thickness(16, 0) };
    private readonly UniformGrid _continueTiles = new() { Name = "ContinueTiles", Columns = 2 };
    private readonly Shelf _recent = new(ShellTexts.RecentlyAdded, []) { Name = "RecentShelf" };
    private readonly Button _favorites = new() { Name = "FavoritesCard" };
    private readonly Control _empty;
    private readonly Button _settings;
    private double _lastOffset;
    private bool _refreshWhenVisible;

    /// <summary>
    /// Creates the view.
    /// </summary>
    /// <param name="model">
    /// The root of «Главная».
    /// </param>
    public HomeView(HomeViewModel model)
    {
        _model = model;
        Name = "Home";
        DataContext = model;

        _settings = Ui.IconButton(Icons.Settings, ShellTexts.Settings, model.OpenSettings);
        _settings.Name = "SettingsButton";
        _header = new RootHeader(ShellTexts.Home, "RootHeader", _settings) { Name = "HomeHeader" };
        _header.RenderTransform = _headerShift;
        _header.VerticalAlignment = VerticalAlignment.Top;
        _header.ZIndex = 1;
        _header.Role(Panel.BackgroundProperty, "Bg.Base");

        var continueTitle = Ui.Text(ShellTexts.Continue, "Title2");
        AutomationProperties.SetHeadingLevel(continueTitle, 2);
        _continue.Children.Add(continueTitle);
        _continue.Children.Add(_continueTiles);
        _continueTiles.Margin = new Thickness(0, 0, -8, 0);
        this.GetResourceObservable("Font.Scale").Subscribe(new ScaleObserver(this));

        _favorites.Classes.AddRange(["flat", "text"]);
        _favorites.HorizontalAlignment = HorizontalAlignment.Stretch;
        _favorites.HorizontalContentAlignment = HorizontalAlignment.Left;
        _favorites.Margin = new Thickness(16, 0);
        _favorites.MinHeight = 64;
        _favorites.Role(Button.BackgroundProperty, "Surface1");
        _favorites.Click += (_, _) => model.OpenFavorites();

        var emptyState = new EmptyState(Icons.LibraryMusic, ShellTexts.HomeEmptyTitle, ShellTexts.HomeEmptyText,
            ImportTexts.FindMusic, model.ImportEntry?.FindMusicCommand);
        emptyState.Name = "HomeEmpty";
        if (model.ImportEntry is { } entry)
        {
            var addFiles = new Button { Name = "HomeAddFiles", Content = ImportTexts.AddFiles, Command = entry.AddFilesCommand };
            addFiles.Classes.Add("secondary");
            AutomationProperties.SetName(addFiles, ImportTexts.AddFiles);
            emptyState.Children.Add(addFiles);
        }

        if (model.CanOpenHistoryImport)
        {
            var history = new Button { Name = "HomeImportHistory", Content = Texts.HistoryImportTexts.HomeButton };
            history.Classes.Add("secondary");
            AutomationProperties.SetName(history, Texts.HistoryImportTexts.HomeButton);
            history.Click += (_, _) => model.OpenHistoryImport();
            emptyState.Children.Add(history);
        }

        foreach (var button in emptyState.Children.OfType<Button>())
        {
            button.HorizontalAlignment = HorizontalAlignment.Center;
            if (button.Content is string label)
            {
                AutomationProperties.SetName(button, label);
            }
        }

        emptyState.Margin = new Thickness(24, 48);
        _empty = emptyState;
        var interrupted = new Button
        {
            Name = "HomeImportInterrupted",
            Content = Texts.HistoryImportTexts.Interrupted,
            IsVisible = false,
        };
        interrupted.Click += (_, _) => model.OpenHistoryImport();

        _sections.Children.AddRange([interrupted, _continue, _recent, _favorites, _empty]);
        _scroll.Content = _sections;
        _scroll.ScrollChanged += (_, _) => OnScrolled();
        Children.Add(_scroll);
        Children.Add(_header);
        _header.SizeChanged += (_, _) => _sections.Margin = new Thickness(0, _header.Bounds.Height + 16, 0, 24);

        ViewLifetime.Observe(this, model, OnModelChanged);
        ViewLifetime.While(this, () => model.ScrollToTopRequested += ScrollToTop, () => model.ScrollToTopRequested -= ScrollToTop);
        AttachedToVisualTree += (_, _) => _ = model.RefreshAsync();
    }

    /// <summary>
    /// Gets the scroller of the root.
    /// </summary>
    public ScrollViewer Scroller => _scroll;

    /// <summary>
    /// Scrolls to the start and brings the header back.
    /// </summary>
    public void ScrollToTop()
    {
        _scroll.Offset = default;
        _headerShift.Y = 0;
    }

    private void OnScrolled()
    {
        var offset = _scroll.Offset.Y;
        var delta = offset - _lastOffset;
        _lastOffset = offset;
        var height = _header.Bounds.Height;
        _headerShift.Y = Math.Clamp(_headerShift.Y - delta, -height, 0);
        if (offset <= 0)
        {
            _headerShift.Y = 0;
        }

        // A header that has left must not be reachable by TalkBack or touch.
        _header.IsHitTestVisible = _headerShift.Y > -height;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_refreshWhenVisible && IsEffectivelyVisible) OnModelChanged(null);
        return base.MeasureOverride(availableSize);
    }

    private void OnModelChanged(string? property)
    {
        // Tabs stay attached. Coalesce playback history updates while another tab is showing.
        if (!IsEffectivelyVisible)
        {
            _refreshWhenVisible = true;
            InvalidateMeasure();
            return;
        }
        _refreshWhenVisible = false;
        _settings.IsVisible = _model.CanOpenSettings;
        if (_sections.Children[0] is Button homeInterrupted)
        {
            homeInterrupted.IsVisible = _model.ImportInterrupted;
        }
        var snapshot = _model.Snapshot;
        _empty.IsVisible = _model.IsEmpty;
        _continue.IsVisible = _model.HasContinue;
        _recent.IsVisible = _model.HasRecent;
        _favorites.IsVisible = _model.HasFavorites;
        if (property is null or nameof(HomeViewModel.Snapshot))
        {
            _continueTiles.Children.Clear();
            foreach (var item in snapshot.Continue)
            {
                _continueTiles.Children.Add(Tile(item));
            }

            var clock = Ui.Service<TimeProvider>() ?? TimeProvider.System;
            _recent.SetItems(snapshot.Recent.Select(album =>
            {
                var card = new AlbumCard(album.Title, album.AlbumArtist, DateTimeOffset.FromUnixTimeMilliseconds(album.AddedAt), clock);
                card.Click += (_, _) => _model.OpenAlbum(album);
                if (album.ArtworkId is { } artwork)
                {
                    _ = LoadAsync(card.Cover, artwork);
                }

                return (Control)card;
            }).ToList());
            _recent.IsVisible = _model.HasRecent;
            var text = _model.FavoritesText;
            _favorites.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 12,
                Margin = new Thickness(12, 0),
                Children = { new PmIcon { Text = Icons.Favorite, IsFilled = true }, Ui.Text(text, "Headline") },
            };
            AutomationProperties.SetName(_favorites, text);
        }
    }

    private ContinueTile Tile(ContinueItem item)
    {
        var tile = new ContinueTile(item.Title) { Name = "ContinueTile" + item.ObjectId };
        tile.Margin = new Thickness(0, 0, 8, 8);

        // Every tile fills its cell: the two of a row are equally wide.
        tile.HorizontalAlignment = HorizontalAlignment.Stretch;
        tile.Click += (_, _) => _ = _model.ResumeAsync(item);
        if (item.ArtworkId is { } artwork)
        {
            _ = LoadAsync(tile.Cover, artwork);
        }

        return tile;
    }

    private async Task LoadAsync(Artwork target, long artworkId)
    {
        try
        {
            var bitmap = await Task.Run(async () =>
            {
                var path = await _model.Source.GetThumbnailAsync(artworkId).ConfigureAwait(false);
                return path == null ? null : new Bitmap(path);
            });
            if (bitmap != null) target.Source = bitmap;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A missing thumbnail keeps the placeholder.
        }
    }

    private sealed class ScaleObserver(HomeView view) : IObserver<object?>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(object? value)
        {
            var scale = value is double d ? d : 1;
            view._continueTiles.Columns = scale >= 1.5 ? 1 : 2;
        }
    }
}
