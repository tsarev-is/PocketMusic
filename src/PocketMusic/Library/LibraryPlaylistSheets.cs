using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Library;

internal sealed class LibraryPlaylistSheets(LibraryActions actions, SnackbarQueue messages)
{
    internal void NewPlaylist(IReadOnlyList<long>? tracks = null)
    {
        if (actions.Sheets is not { } sheets) return;
        var name = new TextBox { PlaceholderText = Strings.LibSortName };
        var hint = Ui.Text(Strings.LibNameHint, "Caption");
        var create = Ui.Button(Strings.LibCreate, () => actions.Run(async () =>
        {
            if (string.IsNullOrWhiteSpace(name.Text)) return;
            sheets.TryCloseTop();
            var id = await actions.Playlists.CreateAsync(name.Text, tracks);
            if (tracks == null) actions.Open(new PlaylistRef(id));
            else Added(id, name.Text.Trim(), new(tracks.Count, 0));
        }), "primary");
        create.IsEnabled = false;
        name.TextChanged += (_, _) =>
        {
            hint.IsVisible = string.IsNullOrWhiteSpace(name.Text);
            create.IsEnabled = !hint.IsVisible;
        };
        sheets.Show(new BottomSheet(PlayerSheets.Header(Strings.CreatePlaylist), new StackPanel { Children = { name, hint } }, create));
        name.Focus();
    }

    internal async Task ChoosePlaylistAsync(IReadOnlyList<long> tracks)
    {
        if (actions.Sheets is not { } sheets) return;
        var spec = new ListSpec(Section.Playlists, new(ListSort.Modified, true), EditablePlaylists: true);
        var source = actions.Catalogue.List(spec);
        var items = new PagedItems();
        items.Add(PlayerSheets.Row(Strings.CreatePlaylist, () =>
        {
            sheets.TryCloseTop();
            NewPlaylist(tracks);
        }));
        items.Add(source, spec, await source.CountAsync());
        var list = new ItemsControl
        {
            ItemsSource = items,
            ClipToBounds = false,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
        };
        list.ItemTemplate = new FuncDataTemplate<ListSlot>((slot, _) =>
        {
            if (slot?.Content is { } create) return create;
            var host = new Border { MinHeight = 56 };
            if (slot != null) actions.Run(async () =>
            {
                var page = await source.GetPageAsync(slot.Index / LibraryListSource.PageSize * LibraryListSource.PageSize);
                if (page.ElementAtOrDefault(slot.Index % LibraryListSource.PageSize) is not { } playlist) return;
                host.Child = PlayerSheets.Row(playlist.Title, () =>
                {
                    sheets.TryCloseTop();
                    actions.Run(async () => Added(playlist.Id, playlist.Title, await actions.Playlists.AddAsync(playlist.Id, tracks)));
                });
            });
            return host;
        });
        var sheet = new BottomSheet(PlayerSheets.Header(Strings.LibActionToPlaylist), list);
        sheets.Show(sheet);
    }

    internal void Added(long id, string name, AddResult result, bool fromPicker = false)
    {
        var text = result.Added == 0 ? string.Format(Strings.LibAlreadyIn, name) : result.Existing > 0
            ? string.Format(Strings.LibAddedWithExisting, TextFormat.Number(result.Added), name, TextFormat.Number(result.Existing))
            : fromPicker ? string.Format(Strings.LibTracksAdded, Nouns.Track.Count(result.Added), name) : string.Format(Strings.LibAddedTo, name);
        messages.Show(result.Added == 0 ? new(text) : new(text, ActionLabel: Strings.Open, Action: () => actions.Open(new PlaylistRef(id))));
    }

    private void NameSheet(string title, string initial, Func<string, Task> save)
    {
        if (actions.Sheets is not { } host) return;
        var name = new TextBox { PlaceholderText = ShellTexts.PlaylistName, Text = initial };
        AutomationProperties.SetName(name, ShellTexts.PlaylistName);
        var button = Ui.Button(ShellTexts.Save, () =>
        {
            if (string.IsNullOrWhiteSpace(name.Text)) return;
            host.TryCloseTop();
            actions.Run(() => save(name.Text.Trim()));
        }, "primary");
        button.IsEnabled = initial.Length > 0;
        name.TextChanged += (_, _) => button.IsEnabled = !string.IsNullOrWhiteSpace(name.Text);
        host.Show(new BottomSheet(PlayerSheets.Header(title), name, button));
        name.Focus();
    }

    internal void Copy(ListRow row) => NameSheet(Strings.Library_SaveAsCopy, Loc.Format(Strings.Library_CopyName, row.Title), async name =>
    {
        var id = await actions.Smart.CopyAsync(row.Id, name);
        actions.Open(new PlaylistRef(id));
    });

    internal void FolderName(PlaylistFolder? existing = null, long? move = null) =>
        NameSheet(existing == null ? Strings.Library_CreateFolder : Strings.Library_Rename, existing?.Name ?? "", async name =>
        {
            if (existing != null) await actions.Playlists.RenameFolderAsync(existing.Id, name);
            else
            {
                var id = await actions.Playlists.CreateFolderAsync(name);
                if (move is long playlist) await actions.Playlists.SetFolderAsync(playlist, id);
            }
        });

    internal async Task MoveAsync(long playlist)
    {
        var folders = await actions.Playlists.FoldersAsync();
        void Move(long? id) => actions.Run(() => actions.Playlists.SetFolderAsync(playlist, id));
        actions.Choices(Strings.Library_ToFolder, [(Strings.Library_NoFolder, () => Move(null)),
            .. folders.Select(f => (f.Name, (Action)(() => Move(f.Id)))),
            (Strings.Library_CreateFolder, () => FolderName(move: playlist))]);
    }

    internal Control FolderRow(PlaylistFolder folder)
    {
        var subtitle = Nouns.Playlist.Count(folder.Count);
        async Task Play(bool shuffle)
        {
            var ids = await actions.Playlists.FolderTracksAsync(folder.Id);
            if (ids.Count == 0) { actions.Notice(Strings.LibEmptyPlaylist); return; }
            await actions.PlayQueueAsync(new(new(PlaybackSurfaces.Folder, Title: folder.Name), ids, Shuffle: shuffle));
        }

        void Menu() => actions.Menu(folder.Name, subtitle, [
            [actions.Item(LibraryAction.Play, () => Play(false)), actions.Item(LibraryAction.Shuffle, () => Play(true))],
            [new(Strings.Library_Rename, Icons.ChevronRight, () => { FolderName(folder); return null; }),
             new(Strings.Library_DeleteFolder, Icons.Delete, () =>
             {
                 actions.Run(async () => actions.Notice(Strings.Library_FolderDeleted, await actions.Playlists.DeleteFolderAsync(folder.Id)));
                 return null;
             }, IsDestructive: true)]]);
        var face = ItemRow.ArtworkAndLabels(new PmIcon { Text = Icons.Folder, Width = 48 }, folder.Name, subtitle);
        face.Margin = new(0, 4);
        var row = new ItemRow(folder.Name + ", " + subtitle, () => actions.Open(new PlaylistFolderRef(folder.Id, folder.Name)), face,
            Ui.IconButton(Icons.MoreVert, string.Format(Strings.LibMoreFor, folder.Name), Menu));
        row.Surface.MenuRequested += Menu;
        return row;
    }
}
