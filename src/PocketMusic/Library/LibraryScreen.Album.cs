using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Library;

public sealed partial class LibraryScreen
{
    // What the header of an album is built of. The counts are not here: they change with every hidden or downloaded track, and the header
    // built anew would blink with its cover.
    private sealed record AlbumHeaderState(ListRow Album, SavedPlace? Saved, bool Compact, string? Color, string Sources, string? Edition, int Missing);

    private async Task AddAlbumHeader(PagedItems items, AlbumRef album, ListTotals total, ListRow info)
    {
        var facts = await actions.Catalogue.AlbumFactsAsync(album.ReleaseId);
        discs = facts.Discs;
        albumLabel = facts.Label;
        await actions.Favorites.EnsureLoadedAsync();
        IReadOnlyList<string> sources = [];
        (Core.Acquisition.Discography.DiscographyEdition Edition, int Missing, Action Download)? known = null;
        if (Ui.Service<Core.Sources.Imports.AccountTransferService>() is { } transfers)
        {
            sources = [.. await transfers.AlbumSourcesAsync(album.ReleaseId)];
            if (sources.Count > 0) known = await KnownAlbumDownload(album, info);
        }

        var saved = total.Count > 0 ? await SavedPlaceAsync(ResumeObjectType.Album, info.Id) : null;
        // With every track hidden the page keeps its header: the album is the same one.
        var state = new AlbumHeaderState(ShownPart(info) with { Status = "visible" }, saved, CompactPlayback,
            info.Cover ?? (await actions.Catalogue.CoversAsync(info.Id, info.Kind)).FirstOrDefault(), string.Join('|', sources), known?.Edition.Id, known?.Missing ?? 0);
        var header = (LibraryHeader)Keep("album", state, () => AlbumHeader(info, state, sources, known?.Download));
        items.Add(header);
        items.WhenShown(() =>
        {
            var liked = actions.Favorites.IsReleaseFavorite(info.Id);
            var heart = header.Heart!;
            var icon = (PmIcon)heart.Content!;
            if (icon.IsFilled != liked)
            {
                icon.IsFilled = liked;
                icon.Role(TextBlock.ForegroundProperty, liked ? "Accent" : "Text.Primary");
                AutomationProperties.SetName(heart, liked ? Strings.FavoriteRemoveAction : Strings.FavoriteAddAction);
            }
            header.Facts.Text = TextFormat.JoinParts(LibraryLabels.ReleaseType(info.ReleaseType), info.Date,
                total.Count == 0 && info.Status == "hidden" ? Strings.LibAllHidden : total.Format(Section.Tracks), facts.Format);
            header.Playback.IsEnabled = total.Count > 0;
        });
    }

    private LibraryHeader AlbumHeader(ListRow info, AlbumHeaderState state, IReadOnlyList<string> sources, Action? download)
    {
        var heart = Ui.IconButton(Icons.Favorite, Strings.FavoriteAddAction, () => actions.Run(() =>
            actions.ExecuteAsync(actions.Favorites.IsReleaseFavorite(info.Id) ? LibraryAction.Unlike : LibraryAction.Like, info, model)));
        var header = new LibraryHeader(this, info, Picture(info, 220, 12), "", state.Saved, heart,
            () => actions.Run(() => actions.ExecuteAsync(LibraryAction.Artist, info, model)));
        foreach (var source in sources)
            header.Children.Add(Ui.Text(AccountTransferTexts.SavedIn(source), "Subhead"));
        if (download is not null)
            header.Children.Add(Ui.Button(Loc.Format(Strings.Library_DownloadMissing, TextFormat.Number(state.Missing)), download));
        ApplyHeaderColor(header, state.Color);
        return header;
    }

    // «Скрыто: N» after the tracks of the album: closed at first, its rows are read only while it is open.
    private async Task AddHiddenTracks(PagedItems items, AlbumRef album)
    {
        var spec = LibraryScreenModel.Contents(album) with { Hidden = true };
        var source = actions.Catalogue.List(spec);
        var count = await source.CountAsync();
        if (count == 0) return;
        var open = model.HiddenOpen;
        items.Add(hiddenFold ??= new HiddenFold(ToggleHidden));
        items.WhenShown(() => hiddenFold.Show(count, open));
        if (!open) return;
        if (count > 1) items.Add(Keep("unhide all", "", () =>
        {
            var all = Ui.Button(Strings.LibUnhideAll, () => actions.Run(async () =>
            {
                await actions.UnhideAlbumAsync(album.ReleaseId);
                RefreshCatalogue();
            }));
            all.Name = "UnhideAll";
            all.Padding = new(0);
            all.HorizontalAlignment = HorizontalAlignment.Left;
            return all;
        }));
        // Read before the rows are asked for, or they would show empty places first.
        if (count <= LibraryListSource.PageSize) await source.GetPageAsync(0);
        items.Add(source, spec, count);
    }

    private HiddenFold? hiddenFold;

    private void ToggleHidden()
    {
        model.HiddenOpen = !model.HiddenOpen;
        RefreshCatalogue();
    }

    private sealed class HiddenFold : ContentControl
    {
        private readonly TextBlock label = Ui.Text("", "Headline");
        private readonly PmIcon arrow = new();
        private readonly ItemSurface surface;

        public HiddenFold(Action toggle)
        {
            arrow.Role(TextBlock.ForegroundProperty, "Text.Secondary");
            label.Role(TextBlock.ForegroundProperty, "Text.Secondary");
            surface = Ui.Row("", toggle);
            surface.Name = "HiddenTracks";
            surface.Padding = new(0);
            surface.HorizontalAlignment = HorizontalAlignment.Stretch;
            surface.HorizontalContentAlignment = HorizontalAlignment.Left;
            surface.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { label, arrow } };
            AutomationProperties.SetHeadingLevel(surface, 2);
            Content = surface;
        }

        public void Show(int count, bool open)
        {
            label.Text = string.Format(Strings.LibHiddenCount, TextFormat.Number(count));
            arrow.Text = open ? Icons.ExpandLess : Icons.ExpandMore;
            AutomationProperties.SetName(surface, label.Text);
            AutomationProperties.SetItemStatus(surface, open ? Strings.Downloads_Expanded : Strings.Downloads_Collapsed);
        }
    }
}
