using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using PocketMusic.Core.Playback.Car;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.Shell;

internal sealed class CarModeView : Grid
{
    private readonly CarModeViewModel _model;
    private readonly TextBlock _title = Ui.Text("", "Title1", 2);
    private readonly TextBlock _artist = Ui.Text("", "Title2");
    private readonly UniformGrid _tiles = new() { Name = "CarTiles", Columns = 2 };
    private readonly Artwork _cover = new(ArtworkSize.NowPlaying)
    {
        Name = "CarCover", Margin = new(16, 0), BoxShadow = default,
        Stretch = Stretch.Uniform, IsHitTestVisible = false,
        Fallback = ArtworkPlaceholders.ForAlbum(null, null),
    };
    private readonly TileCover _continueCover;
    private readonly TileCover _radioCover;
    private readonly Button _play;
    private readonly Button _exit;
    private readonly Button _heart;
    private readonly Button _previous;
    private readonly Button _next;
    private bool IsLandscape => Bounds.Width > Bounds.Height;
    private double TileHeight => IsLandscape ? 76 : 96;

    internal CarModeView(CarModeViewModel model)
    {
        _model = model;
        Name = "CarMode";
        this.Role(BackgroundProperty, "Bg.Base");
        RowDefinitions = new("Auto,*,Auto");
        var top = new Grid { Margin = new(8, 0), ColumnDefinitions = new("*,Auto") };
        _title.Name = "CarTitle";
        _artist.Name = "CarArtist";
        _artist.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        top.Place(new StackPanel { Margin = new(4), VerticalAlignment = VerticalAlignment.Center, Children = { _title, _artist } }, 0);

        _exit = Ui.Button(CarModeTexts.Exit, model.Exit, "secondary");
        _exit.Name = "CarExit";
        _exit.Height = 56;
        AutomationProperties.SetName(_exit, CarModeTexts.Exit);
        _heart = Icon("CarFavorite", Icons.Favorite, 72, model.ToggleFavorite);
        var actions = new StackPanel { Children = { _exit, _heart } };
        top.Place(actions, 1);

        _previous = Icon("CarPrevious", Icons.SkipPrevious, 96, () => model.Confirm(model.Player.Previous));
        _play = Icon("CarPlay", Icons.PlayArrow, 96, () => model.Confirm(model.Player.PlayPause));
        _next = Icon("CarNext", Icons.SkipNext, 96, () => model.Confirm(model.Player.Next));
        AutomationProperties.SetName(_previous, ShellTexts.Previous);
        AutomationProperties.SetName(_next, ShellTexts.Next);
        _play.Role(Button.BackgroundProperty, "Accent");
        _play.Role(Button.ForegroundProperty, "Accent.Label");
        ((PmIcon)_play.Content!).Bind(TextBlock.ForegroundProperty, _play.GetObservable(Button.ForegroundProperty));
        foreach (var button in new[] { _previous, _play, _next })
        {
            button.Width = double.NaN;
            button.MaxWidth = 96;
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        var transport = new UniformGrid { Columns = 3, MaxWidth = 480, Margin = new(0, 4), Children = { _previous, _play, _next } };
        this.Place(top, 0);
        _tiles.Margin = new(4);
        _tiles.VerticalAlignment = VerticalAlignment.Top;
        var tileScroller = new ScrollViewer { Content = _tiles };
        DockPanel.SetDock(tileScroller, Dock.Top);
        DockPanel.SetDock(_cover, Dock.Left);
        var middle = new DockPanel { ClipToBounds = true, Children = { tileScroller, _cover } };
        this.Place(middle, 0, 1);
        this.Place(transport, 0, 2);
        _continueCover = new TileCover(model, "CarContinueCover");
        _radioCover = new TileCover(model, "CarRadioCover");
        Tile(CarTexts.Continue, CarTexts.Continue, _model.Continue, _continueCover.Art);
        Tile(CarTexts.MyRadio, CarTexts.MyRadio, _model.Radio, _radioCover.Art);

        SizeChanged += (_, _) =>
        {
            var wide = IsLandscape;
            // In landscape the cover takes its square from the height before the scroller gets the remaining width.
            Control first = wide ? _cover : tileScroller;
            if (middle.Children[0] != first) middle.Children.Move(1, 0);
            _tiles.Columns = wide ? 3 : 2;
            foreach (var tile in _tiles.Children) tile.MinHeight = TileHeight;
            actions.Orientation = wide ? Orientation.Horizontal : Orientation.Vertical;
            _title.MaxLines = wide ? 1 : 2;
        };
        AttachedToVisualTree += (_, _) =>
        {
            model.Player.Session.PropertyChanged += PlayerChanged;
            model.Player.Favorite.PropertyChanged += PlayerChanged;
            model.PropertyChanged += ModelChanged;
            ShowPlayer();
            model.LoadPins();
            _ = model.LoadTileTracksAsync();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.Player.Session.PropertyChanged -= PlayerChanged;
            model.Player.Favorite.PropertyChanged -= PlayerChanged;
            model.PropertyChanged -= ModelChanged;
            _cover.Source = null;
            _ = _continueCover.ShowAsync(null);
            _ = _radioCover.ShowAsync(null);
        };
    }

    internal void FocusInitial() => (_play.IsEnabled ? _play : _exit).Focus();

    private static Button Icon(string name, string glyph, int size, Action click)
    {
        var button = Ui.IconButton(glyph, "", click);
        button.Name = name;
        button.Width = button.Height = size;
        button.HorizontalAlignment = HorizontalAlignment.Center;
        button.VerticalAlignment = VerticalAlignment.Center;
        ((PmIcon)button.Content!).FontSize = size / 2;
        return button;
    }

    private void PlayerChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(PlaybackSession.Progress) or nameof(PlaybackSession.PositionMs))) ShowPlayer();
    }

    private void ShowPlayer()
    {
        var player = _model.Player;
        var session = player.Session;
        _title.Text = session.HasCurrent ? session.Title : CarModeTexts.Title;
        _artist.Text = session.Artist;
        _cover.Source = session.HasCurrent ? session.Cover : null;
        _previous.IsEnabled = _play.IsEnabled = session.HasCurrent;
        _next.IsEnabled = session.HasCurrent && session.CanSkipNext;
        ((PmIcon)_play.Content!).Text = session.ShowsPause ? Icons.Pause : Icons.PlayArrow;
        AutomationProperties.SetName(_play, session.ShowsPause ? Strings.Pause : Strings.Play);
        _heart.IsEnabled = player.Favorite.HasTrack;
        ((PmIcon)_heart.Content!).IsFilled = player.Favorite.IsFavorite;
        AutomationProperties.SetName(_heart, player.Favorite.AccessibleName);
        ShowCovers();
    }

    private void ShowCovers()
    {
        _ = _continueCover.ShowAsync(_model.ContinueTrack);
        _ = _radioCover.ShowAsync(_model.RadioTrack);
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CarModeViewModel.ContinueTrack))
        {
            ShowCovers();
            return;
        }
        _tiles.Children.RemoveRange(2, _tiles.Children.Count - 2);
        foreach (var pin in _model.Pins)
            Tile(pin.Title, $"{(pin.Shuffle ? CarTexts.Shuffle : CarTexts.Play)} · {pin.Title}", () => _model.Play(pin));
    }

    private void Tile(string title, string spoken, Action action, Artwork? cover = null)
    {
        var label = Ui.Text(title, "Headline", 2);
        label.TextAlignment = TextAlignment.Center;
        Control content = label;
        if (cover is not null)
        {
            // Build the face before assigning card content. Replacing the label as content after moving it
            // into the grid detaches it from the logical tree, so the theme's text style never reaches it.
            var face = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 8 };
            face.Place(cover, 0);
            face.Place(label, 1);
            content = face;
        }
        var card = new MediaCard(spoken)
        {
            Content = content, Margin = new(4), Padding = new(6, 0), ClipToBounds = true, MinHeight = TileHeight,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        card.Click += (_, _) => _model.Confirm(action);
        _tiles.Children.Add(card);
    }

    private sealed class TileCover(CarModeViewModel model, string name)
    {
        private long? _track;
        private int _request;
        internal Artwork Art { get; } = new(64, 8) { Name = name, VerticalAlignment = VerticalAlignment.Center };

        internal async Task ShowAsync(long? track)
        {
            if (_track == track) return;
            _track = track;
            var request = ++_request;
            var previous = Art.Source as CoverImage;
            Art.Source = null;
            previous?.Dispose();
            if (track is not { } id || await model.LoadTileCoverAsync(id) is not { } bitmap) return;
            if (request == _request) Art.Source = new CoverImage(bitmap);
            else bitmap.Dispose();
        }
    }
}
