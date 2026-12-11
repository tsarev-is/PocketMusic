using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Shell;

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
        var spec = new ListSpec(Section.Playlists, new(ListSort.Modified, true));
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
            ? string.Format(Strings.LibAddedWithExisting, RuNumber.Format(result.Added), name, RuNumber.Format(result.Existing))
            : fromPicker ? string.Format(Strings.LibTracksAdded, RuPlural.Track.Count(result.Added), name) : string.Format(Strings.LibAddedTo, name);
        messages.Show(result.Added == 0 ? new(text) : new(text, ActionLabel: Strings.Open, Action: () => actions.Open(new PlaylistRef(id))));
    }
}
