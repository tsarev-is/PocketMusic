using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Imports;

public sealed class TransferredArtistsView : UserControl
{
    private readonly TransferredArtistsViewModel _model;
    private readonly INavigator _navigator;
    private readonly SnackbarQueue? _messages;
    private readonly TextBlock _message;
    private readonly RowListBox _rows;
    private readonly EmptyState _empty;
    private readonly Button _spotify;
    private readonly Button _takeout;
    private bool _following;

    public TransferredArtistsView(TransferredArtistsViewModel model, TransferredArtistsRef target, INavigator navigator, SnackbarQueue? messages = null)
    {
        _model = model;
        _navigator = navigator;
        _messages = messages;
        DataContext = model;
        _spotify = SourceTab("Spotify", () => _ = model.LoadAsync("spotify"));
        _takeout = SourceTab("YouTube Music", () => _ = model.LoadAsync("youtube_music"));
        _message = SettingsLayout.Text("");
        _rows = new RowListBox
        {
            Name = "TransferredArtistRows",
            ItemTemplate = new FuncDataTemplate<TransferredArtist>((row, _) => row is null ? null : MakeRow(row)),
        };
        _empty = new EmptyState(Icons.Person, "Пока пусто", "Перенесите библиотеку из Spotify или YouTube Music",
            AccountTransferTexts.Transfer, new RelayCommand(() => navigator.Open(new AccountTransferRef())));
        var progress = new ProgressBar { IsIndeterminate = true };
        var tabs = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 4 };
        tabs.Place(_spotify, 0);
        tabs.Place(_takeout, 1);
        var panel = new DockPanel { Margin = new Thickness(16, 8, 16, 24) };
        foreach (var header in new Control[] { tabs, _message, progress })
        {
            DockPanel.SetDock(header, Dock.Top);
            panel.Children.Add(header);
        }
        panel.Children.Add(new Panel { Children = { _rows, _empty } });
        Content = SettingsLayout.PageWithContent(AccountTransferTexts.ImportedArtists, panel);
        model.PropertyChanged += (_, _) => Update();
        var opened = false;
        AttachedToVisualTree += (_, _) =>
        {
            _ = model.LoadAsync(opened ? model.Source : target.Source);
            opened = true;
        };
        Update();

        void Update()
        {
            _spotify.Classes.Set("primary", model.Source == "spotify");
            _takeout.Classes.Set("primary", model.Source == "youtube_music");
            _message.Text = model.Message;
            _message.IsVisible = model.Message.Length > 0;
            progress.IsVisible = model.Loading;
            _rows.ItemsSource = model.Rows;
            _rows.IsVisible = !model.Loading && model.Rows.Count > 0;
            _empty.IsVisible = !model.Loading && model.Rows.Count == 0 && model.Message.Length == 0;
        }
    }

    private static Button SourceTab(string label, Action choose)
    {
        var tab = Ui.Button(label, choose, "chip");
        tab.HorizontalAlignment = HorizontalAlignment.Stretch;
        tab.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var text = new TextBlock { Text = label, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
        text.Bind(TextBlock.ForegroundProperty, tab.GetObservable(Button.ForegroundProperty));
        tab.Content = text;
        AutomationProperties.SetName(tab, label);
        return tab;
    }

    private Control MakeRow(TransferredArtist artist)
    {
        var source = _model.Source;
        var subtitle = artist.LocalId is not null ? "в коллекции · " + RuPlural.Track.Count(artist.Tracks)
            : source == "youtube_music" ? "канал YouTube" : "нет в коллекции";
        var row = new SettingsRow(artist.Name, artist.LocalId is not null ? Strings.SettingsOpen : null,
            artist.LocalId is long id ? () => _navigator.Open(new ArtistRef(id)) : null)
        { Description = AccountTransferService.SourceName(source) + " · " + subtitle };
        var more = Ui.IconButton(Icons.MoreVert, "Действия · " + artist.Name, () =>
        {
            if (this.FindAncestorOfType<SheetHost>() is not { } host)
                return;
            var remove = new SettingsRow("Убрать из списка", Strings.SettingsOpen, () =>
            {
                host.TryCloseTop();
                _ = RemoveAsync(source, artist);
            });
            host.Show(new BottomSheet(PlayerSheets.Header(artist.Name), remove));
        });
        var actions = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal };
        if (artist.Followed || _model.CanFollow)
        {
            var follow = SettingsLayout.Button(artist.Followed ? "Вы подписаны" : "Подписаться",
                () => _ = AskFollowAsync(source, artist), "text");
            follow.IsEnabled = !artist.Followed;
            actions.Children.Add(follow);
        }
        actions.Children.Add(more);
        row.SetAction(actions);
        return row;
    }

    private async Task RemoveAsync(string source, TransferredArtist artist)
    {
        try
        {
            var undo = await _model.RemoveAsync(source, artist);
            if (_messages is not null)
                _messages.Show(new SnackbarMessage("Убрано", new ArtistUndo(undo)));
            else
                undo.Dispose();
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            _model.Message = "Не удалось убрать исполнителя";
        }
    }

    private async Task AskFollowAsync(string source, TransferredArtist artist)
    {
        if (!_model.CanFollow || _following || this.FindAncestorOfType<SheetHost>() is not { } host)
            return;
        try
        {
            if (await _model.HasConsentAsync())
            {
                await FollowAsync(host, source, artist);
                return;
            }
            var detail = SettingsLayout.Text("Имя исполнителя отправляется в MusicBrainz для выбора. Затем раз в сутки радар может отправлять его MBID. Если исполнителя нет в MusicBrainz, радар использует ID канала источника.");
            var confirm = SettingsLayout.Button("Только в радаре", () =>
            {
                host.TryCloseTop();
                _ = FollowAsync(host, source, artist);
            }, "primary");
            host.Show(new BottomSheet(PlayerSheets.Header("Что приложение отправит"), detail, confirm));
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            _model.Message = "Не удалось открыть подписку";
        }
    }

    private async Task FollowAsync(SheetHost host, string source, TransferredArtist artist)
    {
        if (_following)
            return;
        _following = true;
        try
        {
            var choices = await _model.FindAsync(artist);
            if (choices is null)
                return;
            if (choices.Count == 0 || choices.Count == 1 && TransferredArtistFollow.IsExact(artist, choices[0]))
            {
                await _model.FollowAsync(source, artist, choices.FirstOrDefault());
                return;
            }
            var panel = new StackPanel();
            foreach (var choice in choices)
                panel.Children.Add(new SettingsRow(choice.Name, Strings.SettingsOpen, () =>
                {
                    host.TryCloseTop();
                    _ = _model.FollowAsync(source, artist, choice);
                }) { Description = string.Join(" · ", new[] { choice.Type, choice.Country, choice.Disambiguation }.Where(value => value is not null)) });
            host.Show(new BottomSheet(PlayerSheets.Header("Выберите исполнителя"), panel));
        }
        finally
        {
            _following = false;
        }
    }

    private sealed class ArtistUndo(LibraryUndo undo) : IUndoableOperation
    {
        public void Undo() => _ = undo.UndoAsync();
    }
}
