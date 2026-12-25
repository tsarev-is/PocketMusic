using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Recommendations;
using PocketMusic.Search;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Library;

/// <summary>
/// The parts of the library pages that belong to the recommendations: the reasons and the shown rows of a generated list, the switch of
/// a playlist, and the similar artists.
/// </summary>
public sealed partial class LibraryScreen
{
    private IReadOnlyDictionary<long, Explanation> reasons = new Dictionary<long, Explanation>();
    private string reasonSurface = string.Empty;
    private readonly RowWatcher? rowWatcher;
    private long visibleEdition;

    private async Task LoadReasonsAsync(ListRow? info)
    {
        model.Generated = info is { Kind: Section.Playlists, Status: "generated" };
        if (model.Generated && actions.Recommendations is { } recommendations)
        {
            (reasonSurface, reasons) = await recommendations.Exposures.ReasonsAsync(info!.Id);
        }
    }

    private void ShowReason(TrackRow track, ListRow row)
    {
        if (model.Generated && actions.Recommendations is { } recommendations && reasons.TryGetValue(row.Id, out var reason))
        {
            // On a computer the reason stands in the menu of the row.
            if (HostFeatures.Current.IsPhone)
            {
                track.SetInlineAction(RecommendationTexts.WhyTitle, () =>
                {
                    if (actions.Sheets is { } host)
                    {
                        recommendations.Run(() => recommendations.ShowWhyAsync(host, row.Id, reason, reasonSurface, open: actions.Open));
                    }
                }, Icons.Info);
            }
            else
            {
                track.SetInlineAction(null, null);
            }

            WatchRows();
        }
        else
        {
            track.SetInlineAction(null, null);
        }
    }

    private MenuAction? WhyItem(ListRow row, Control returnTo) =>
        model.Generated && reasons.TryGetValue(row.Id, out var reason) ? actions.WhyItem(row.Id, reason, reasonSurface, returnTo) : null;

    // A row of a generated list counts as shown after a second on the screen. The timer runs only while a row is still waiting for it.
    private void WatchRows()
    {
        if (!model.Generated || owner is null || actions.Recommendations is null)
        {
            return;
        }

        if (rowWatcher is null) return;
        if (visibleEdition != owner.Timestamp)
        {
            visibleEdition = owner.Timestamp;
            rowWatcher.Reset();
        }
        else rowWatcher.Watch();
    }

    internal void ObserveRows() => rowWatcher?.Observe();

    private List<long> RowsOnScreen()
    {
        var rows = new List<long>();
        if (!model.Generated || listScroller is not { } scroll)
        {
            return rows;
        }

        foreach (var row in list.GetVisualDescendants().OfType<TrackRow>())
        {
            if (row.Tag is ListRow { Id: > 0 } track && row.IsEffectivelyVisible && row.TranslatePoint(default, scroll) is { } top &&
                top.Y + row.Bounds.Height / 2 is var middle && middle >= 0 && middle <= scroll.Viewport.Height)
            {
                rows.Add(track.Id);
            }
        }

        return rows;
    }

    private void AddExcludeSwitch(SettingsCard header, long playlist)
    {
        if (actions.Recommendations is null)
        {
            return;
        }

        SettingsRow row = null!;
        row = SettingsLayout.Toggle(RecommendationTexts.ExcludePlaylist, () => actions.Run(async () =>
        {
            row.IsOn = !row.IsOn;

            // The editor keeps its fields: the change does not need the page to be read again.
            metadataWrites++;
            try { await actions.Playlists.SetExcludedAsync(playlist, row.IsOn); }
            finally { metadataWrites--; }
        }));
        row.Name = "ExcludePlaylistSwitch";
        row.Description = RecommendationTexts.ExcludePlaylistHint;
        actions.Run(async () => row.IsOn = await actions.Playlists.IsExcludedAsync(playlist));
        header.Children.Add(row);
    }

    private async Task AddSimilarArtists(PagedItems items)
    {
        if (model.Target is not ArtistRef artist || owner is not { } info || model.Selecting || model.Searching || actions.Recommendations?.Graph is not { } graph)
        {
            return;
        }

        var similar = await graph.SimilarAsync(artist.ArtistId);
        if (similar.Count == 0)
        {
            return;
        }

        items.Add(Ui.Text(RecommendationTexts.SimilarArtists, "Title2", 2));
        foreach (var neighbour in similar)
        {
            items.Add(SimilarRow(neighbour, info.Title));
        }
    }

    private ItemRow SimilarRow(SimilarArtist artist, string self)
    {
        var why = RecommendationTexts.Similar(artist, self);
        var own = artist.ArtistId is not null;
        var art = new Artwork(48, 24) { Fallback = ArtworkPlaceholders.ForArtist(artist.Name, artist.Mbid) };
        var face = ItemRow.ArtworkAndLabels(art, artist.Name, why, own ? RecommendationTexts.InCollection : null);

        // The list already supplies its horizontal gutters.
        face.Margin = new Thickness(0, 4);
        var name = $"{artist.Name}, {why}" + (own ? ", " + RecommendationTexts.InCollection : string.Empty);
        return new ItemRow(name, () => actions.Open(artist.ArtistId is { } id ? new ArtistRef(id) : new NetworkArtistRef(string.Empty, artist.Name, Mbid: artist.Mbid)), face)
        {
            Name = "SimilarArtist",
        };
    }
}
