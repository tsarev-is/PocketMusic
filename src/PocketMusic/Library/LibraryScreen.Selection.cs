using PocketMusic.Resources;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.VisualTree;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Shell;

namespace PocketMusic.Library;

public sealed partial class LibraryScreen
{
    private readonly HashSet<long> picked = [];
    private bool syncingChecks;
    private Control Selectable(ListRow row, int index)
    {
        bool adding = model.Target is AddTracksRef;
        bool disabled = adding && existing.Contains(row.Id);
        var label = disabled ? string.Format(Strings.LibAlreadyMember, row.Title) : row.Title;
        var selected = disabled || (adding ? picked.Contains(row.Id) : model.Selection.Contains(model.RowId(row)));
        var isTrack = row.Kind is Section.Tracks or Section.History;
        var subtitle = isTrack ? row.Subtitle : SecondLine(row);
        var picture = new TrackRow
        {
            Model = new(row.Title, subtitle, isTrack ? row.Album : "", TimeSpan.FromMilliseconds(isTrack ? row.Duration : 0)),
            ArtworkFallback = Fallback(row),
        };
        if (row.Kind == Section.Artists) picture.ArtworkSlot.CornerRadius = new(picture.ArtworkSlot.Width / 2);
        if (row.Cover is { } cover) LoadArt(picture, cover, 160, image => picture.ArtworkSource = image);
        var check = picture.AsChoice(string.IsNullOrEmpty(subtitle) ? label : label + ", " + subtitle, selected);
        check.Tag = row;
        check.IsEnabled = !disabled;
        if (disabled) check.Opacity = Ui.MutedOpacity;
        check.MinHeight = 64;
        check.IsCheckedChanged += (_, _) =>
        {
            if (syncingChecks || disabled) return;
            if (adding)
            {
                if (check.IsChecked == true) picked.Add(row.Id); else picked.Remove(row.Id);
            }
            else model.Selection.Toggle(model.RowId(row));
            BuildBottom(model.MakeSpec(), totals);
        };
        return check;
    }

    private void AttachRangeSelection()
    {
        IPointer? pointer = null;
        Point origin = default;
        int last = -1;
        CheckBox? first = null;
        bool dragged = false;
        list.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!model.Selecting || model.Target is AddTracksRef || e.Source is not Visual v) return;
            var check = v as CheckBox ?? v.FindAncestorOfType<CheckBox>();
            if (check == null || e.GetPosition(check).X > 48 || check.Tag is not ListRow) return;
            if (check.FindAncestorOfType<RowPlace>()?.DataContext is not ListSlot slot) return;
            pointer = e.Pointer;
            first = check;
            origin = e.GetPosition(list);
            last = slot.Index;
            dragged = false;
            pointer.Capture(list);
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        list.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (pointer != e.Pointer) return;
            var point = e.GetPosition(list);
            if (!dragged && Math.Abs(point.Y - origin.Y) < 8) return;
            dragged = true;
            var container = list.GetRealizedContainers().FirstOrDefault(c =>
                c.TranslatePoint(default, list) is { } p && point.Y >= p.Y && point.Y < p.Y + c.Bounds.Height);
            if (container?.DataContext is ListSlot slot && slot.Source == main)
            {
                var from = last;
                last = slot.Index;
                actions.Run(() => IncludeRange(from, slot.Index));
            }
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        list.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (pointer != e.Pointer) return;
            if (!dragged && first != null) first.IsChecked = first.IsChecked != true;
            pointer = null;
            first = null;
            e.Pointer.Capture(null);
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        list.PointerCaptureLost += (_, e) => { if (e.Source == list) { pointer = null; first = null; } };
    }

    private async Task IncludeRange(int from, int to)
    {
        var source = main;
        if (source == null) return;
        for (var i = Math.Min(from, to); i <= Math.Max(from, to); i++)
        {
            var page = await source.GetPageAsync(i / 200 * 200);
            if (source != main || !model.Selecting) return;
            if (i % 200 < page.Count) model.Selection.Include(model.RowId(page[i % 200]));
        }
        syncingChecks = true;
        try
        {
            foreach (var check in list.GetVisualDescendants().OfType<CheckBox>())
                if (check.Tag is ListRow row) check.IsChecked = model.Selection.Contains(model.RowId(row));
        }
        finally { syncingChecks = false; }
        BuildBottom(model.MakeSpec(), totals);
    }

    private void BuildBottom(ListSpec spec, ListTotals total)
    {
        if (model.Target is AddTracksRef add)
        {
            if (picked.Count == 0)
            {
                bottom.Content = null;
                return;
            }

            var label = string.Format(Strings.LibAddCount, TextFormat.Number(picked.Count));
            if (bottom.Content is Button current)
            {
                current.Content = label;
                return;
            }

            var button = Ui.Button(label, () => actions.Run(async () =>
            {
                var stack = navigation;
                var page = stack?.Top;
                var ids = (await actions.Catalogue.List(model.MakeSpec() with { Query = "" }).IdsAsync()).Where(picked.Contains).ToList();
                var result = await actions.Playlists.AddAsync(add.PlaylistId, ids);
                if (stack is { CanPop: true } && stack.Top == page && stack.Top.ViewModel == model)
                {
                    if (result.Added > 0 && stack.Pages[^2].ViewModel is LibraryScreenModel previous &&
                        previous.Target == new PlaylistRef(add.PlaylistId))
                        previous.RevealAddedTracks = true;
                    stack.Pop();
                }
                actions.PlaylistSheets.Added(add.PlaylistId, add.Name, result, true);
            }), "primary");
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.Margin = new Thickness(16, 8);
            bottom.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            bottom.Content = button;
        }
        else if (model.Selecting)
        {
            var count = model.Selection.Count(total.Count);
            // The labels of the buttons start on the line of the count.
            var buttons = new WrapPanel { IsEnabled = count > 0, Margin = new(-12, 0) };
            foreach (var action in new[] { LibraryAction.Play, LibraryAction.Append, LibraryAction.ToPlaylist })
                buttons.Children.Add(Ui.Button(LibraryLabels.Action(action), () => actions.Run(() => ApplySelection(action))));
            buttons.Children.Add(Ui.Button(Strings.LibMore, () =>
            {
                List<LibraryAction> more = HostFeatures.Current.IsPhone ? [LibraryAction.Next, LibraryAction.Like] : [LibraryAction.Like];
                if (model.EditablePlaylist) more.Add(LibraryAction.Remove);
                more.AddRange([LibraryAction.Hide, LibraryAction.Trash]);
                actions.Menu(Strings.LibMore, "", [more.Select(action => actions.Item(action, () => ApplySelection(action)))]);
            }));
            bottom.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            bottom.Content = Ui.SelectionBar(Ui.Text(string.Format(Strings.LibSelectedCount, TextFormat.Number(count)), "Headline"), buttons);
        }
        else if (discography is { Selecting: true } && discographyPages is not null)
            bottom.Content = discographyPages.SelectionBar(this, discography);
        else bottom.Content = null;
    }

    private async Task ApplySelection(LibraryAction action)
    {
        if (main == null) return;
        var spec = model.MakeSpec();
        var playable = action is LibraryAction.Play or LibraryAction.Append or LibraryAction.Next;
        if (model.EditablePlaylist && spec.Playlist is long playlist)
        {
            var selected = (await main.EntriesAsync(playable)).Where(item => model.Selection.Contains(item.Entry));
            if (action == LibraryAction.Remove)
                await actions.RemoveEntriesAsync(playlist, selected.Select(item => item.Entry).ToList());
            else
            {
                var tracks = selected.Select(item => item.Track).Where(id => id > 0);
                await actions.BatchAsync(action, (playable ? tracks : tracks.Distinct()).ToList(), model);
            }
        }
        else
        {
            var ids = (await main.IdsAsync(playable)).Where(model.Selection.Contains).ToList();
            if (spec.Section == Section.Albums)
                ids = await actions.Catalogue.TrackIdsForAlbumsAsync(ids, playable);
            await actions.BatchAsync(action, ids, model);
        }
        model.Selection.Clear(); model.Selecting = false; BuildTop(); Reload();
    }
}
