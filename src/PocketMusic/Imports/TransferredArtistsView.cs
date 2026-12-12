using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Discography;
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
    private readonly SnackbarQueue _messages;

    public TransferredArtistsView(TransferredArtistsViewModel model, INavigator navigator, SnackbarQueue messages)
    {
        _model = model;
        _navigator = navigator;
        _messages = messages;
        DataContext = model;
        var message = SettingsLayout.Text("");
        var rows = new RowListBox
        {
            Name = "TransferredArtistRows",
            ItemsSource = model.Rows,
            ItemTemplate = new FuncDataTemplate<TransferredArtist>((row, _) => row is null ? null : MakeRow(row)),
        };
        var empty = new EmptyState(Icons.Person, "Пока пусто", "Перенесите библиотеку из Spotify или YouTube Music",
            AccountTransferTexts.Transfer, new RelayCommand(() => navigator.Open(new AccountTransferRef())));
        var progress = new ProgressBar { IsIndeterminate = true };
        DockPanel.SetDock(message, Dock.Top);
        DockPanel.SetDock(progress, Dock.Top);
        var panel = new DockPanel
        {
            Children = { message, progress, new Panel { Children = { rows, empty } } },
        };
        Content = SettingsLayout.PageWithContent(AccountTransferTexts.ImportedArtists, panel);
        model.PropertyChanged += (_, _) => Update();
        AttachedToVisualTree += (_, _) => _ = model.LoadAsync();
        Update();

        void Update()
        {
            message.Text = model.Message;
            message.IsVisible = model.Message.Length > 0;
            progress.IsVisible = model.Loading;
            rows.IsVisible = model.Rows.Count > 0;
            empty.IsVisible = !model.Loading && model.Rows.Count == 0 && model.Message.Length == 0;
        }
    }

    private Control MakeRow(TransferredArtist artist)
    {
        var subtitle = artist.LocalId is not null ? "в коллекции · " + RuPlural.Track.Count(artist.Tracks)
            : artist.Source == "youtube_music" ? "канал YouTube" : "нет в коллекции";
        var description = AccountTransferService.SourceName(artist.Source) + " · " + subtitle;
        var labels = new StackPanel
        {
            Margin = new Thickness(16, 8, 8, 4), Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
            Children = { Ui.Paragraph(artist.Name, "Headline"), Ui.Paragraph(description, "Subhead") },
        };
        void Menu()
        {
            if (this.FindAncestorOfType<SheetHost>() is not { } host)
                return;
            var remove = new SettingsRow("Убрать из списка", Strings.SettingsOpen, () =>
            {
                host.TryCloseTop();
                _ = RemoveAsync(artist);
            });
            host.Show(new BottomSheet(PlayerSheets.Header(artist.Name), remove));
        }

        var more = Ui.IconButton(Icons.MoreVert, "Действия · " + artist.Name, Menu);
        var follow = ArtistFollowUi.Button(() => artist.Target, button => _ = AskFollowAsync(artist, button));
        if (follow is not null)
        {
            follow.HorizontalAlignment = HorizontalAlignment.Left;
            follow.Margin = new Thickness(16, 0, 16, 8);
            ViewLifetime.Observe(follow, _model, _ => follow.IsEnabled = !_model.PendingFollows.Contains(artist.Identity));
        }
        var row = new ItemRow(artist.Name + " · " + description,
            artist.LocalId is long id ? () => _navigator.Open(new ArtistRef(id)) : Menu, labels, more, follow);
        more.PropertyChanged += PressChanged;
        if (follow is not null)
            follow.PropertyChanged += PressChanged;
        return row;

        void PressChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property == Button.IsPressedProperty)
                row.Surface.SetActionPressed(more.IsPressed || follow?.IsPressed == true);
        }
    }

    private async Task RemoveAsync(TransferredArtist artist)
    {
        try
        {
            var undo = await _model.RemoveAsync(artist);
            _messages.Show(new SnackbarMessage("Убрано", new ArtistUndo(undo), FollowTexts.Undo));
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            _model.Message = "Не удалось убрать исполнителя";
        }
    }

    private Task AskFollowAsync(TransferredArtist artist, Button button, bool confirmed = false) =>
        _model.RunFollowAsync(artist, async () =>
        {
            if (this.FindAncestorOfType<SheetHost>() is not { } host)
                return;
            var canFollow = confirmed || await _model.HasDisclosureAsync();
            if (!button.IsAttachedToVisualTree())
                return;
            if (canFollow)
            {
                await ArtistFollowUi.FollowAsync(this, artist.Target, null, null,
                    followed => _model.RecordFollowAsync(artist, followed));
                return;
            }

            var detail = SettingsLayout.Text(AccountTransferTexts.FollowDisclosure);
            var confirm = SettingsLayout.Button(FollowTexts.RadarOnly, () =>
            {
                host.TryCloseTop();
                _ = AskFollowAsync(artist, button, confirmed: true);
            }, "primary");
            host.Show(new BottomSheet(PlayerSheets.Header("Что приложение отправит"), detail, confirm), button);
        });

    private sealed class ArtistUndo(LibraryUndo undo) : IUndoableOperation, IDisposable
    {
        public void Undo() => _ = undo.UndoAsync();
        public void Dispose() => undo.Dispose();
    }
}
