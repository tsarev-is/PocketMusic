using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using PocketMusic.Core.Playback.Car;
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
    private readonly Button _play;
    private readonly Button _exit;
    private readonly Button _heart;
    private readonly Button _previous;
    private readonly Button _next;

    internal CarModeView(CarModeViewModel model)
    {
        _model = model;
        Name = "CarMode";
        this.Role(BackgroundProperty, "Bg.Base");
        RowDefinitions = new("Auto,*");
        var top = new Grid { Margin = new(8, 0), ColumnDefinitions = new("*,Auto"), RowDefinitions = new("Auto,Auto") };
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
        var transport = new UniformGrid { Columns = 3, MinWidth = 288, Children = { _previous, _play, _next } };
        top.Place(transport, 0, 1);
        SetColumnSpan(transport, 2);
        this.Place(top, 0);
        _tiles.Margin = new(4);
        this.Place(_tiles, 0, 1);

        SizeChanged += (_, _) =>
        {
            var wide = Bounds.Width > Bounds.Height;
            _tiles.Columns = wide ? 3 : 2;
            // Put transport beside the metadata in landscape so all six tiles still fit without scrolling.
            var beside = wide && Bounds.Width >= 560;
            top.ColumnDefinitions = new(beside ? "*,288,Auto" : "*,Auto");
            SetColumn(actions, beside ? 2 : 1);
            SetRow(transport, beside ? 0 : 1);
            SetColumn(transport, beside ? 1 : 0);
            SetColumnSpan(transport, beside ? 1 : 2);
            _title.MaxLines = wide ? 1 : 2;
        };
        AttachedToVisualTree += (_, _) =>
        {
            model.Player.Session.PropertyChanged += PlayerChanged;
            model.Player.Favorite.PropertyChanged += PlayerChanged;
            model.PropertyChanged += PinsChanged;
            ShowPlayer();
            model.LoadPins();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.Player.Session.PropertyChanged -= PlayerChanged;
            model.Player.Favorite.PropertyChanged -= PlayerChanged;
            model.PropertyChanged -= PinsChanged;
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
        _previous.IsEnabled = _next.IsEnabled = _play.IsEnabled = session.HasCurrent;
        ((PmIcon)_play.Content!).Text = session.ShowsPause ? Icons.Pause : Icons.PlayArrow;
        AutomationProperties.SetName(_play, session.ShowsPause ? Strings.Pause : Strings.Play);
        _heart.IsEnabled = player.Favorite.HasTrack;
        ((PmIcon)_heart.Content!).IsFilled = player.Favorite.IsFavorite;
        AutomationProperties.SetName(_heart, player.Favorite.AccessibleName);
    }

    private void PinsChanged(object? sender, PropertyChangedEventArgs e) => ShowTiles();

    private void ShowTiles()
    {
        _tiles.Children.Clear();
        Tile(CarTexts.Continue, CarTexts.Continue, _model.Continue);
        Tile(CarTexts.MyRadio, CarTexts.MyRadio, _model.Radio);
        foreach (var pin in _model.Pins)
            Tile(pin.Title, $"{(pin.Shuffle ? CarTexts.Shuffle : CarTexts.Play)} · {pin.Title}", () => _model.Play(pin));
    }

    private void Tile(string title, string spoken, Action action)
    {
        var label = Ui.Text(title, "Headline", 2);
        label.TextAlignment = TextAlignment.Center;
        var card = new MediaCard(spoken) { Content = label, Margin = new(4), Padding = new(6, 0), ClipToBounds = true };
        card.Click += (_, _) => _model.Confirm(action);
        _tiles.Children.Add(card);
    }
}
