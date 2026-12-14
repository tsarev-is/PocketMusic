using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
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
    private static readonly TimeSpan RowInterval = TimeSpan.FromMilliseconds(250);

    private IReadOnlyDictionary<long, Explanation> reasons = new Dictionary<long, Explanation>();
    private string reasonSurface = string.Empty;
    private DispatcherTimer? rowTimer;
    private VisibleRows? visibleRows;
    private long visibleEdition;
    private SheetHost? coveringSheets;
    private TabStack? rowStack;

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
            track.SetInlineAction(RecommendationTexts.WhyTitle, () =>
            {
                if (actions.Sheets is { } host)
                {
                    recommendations.Run(() => recommendations.ShowWhyAsync(host, row.Id, reason, reasonSurface, open: actions.Open));
                }
            }, Icons.Info);
            WatchRows();
        }
        else
        {
            track.SetInlineAction(null, null);
        }
    }

    // A row of a generated list counts as shown after a second on the screen. The timer runs only while a row is still waiting for it.
    private void WatchRows()
    {
        if (!model.Generated || owner is null || actions.Recommendations is null)
        {
            return;
        }

        if (visibleRows is null || visibleEdition != owner.Timestamp)
        {
            visibleRows = new VisibleRows(actions.Time);
            visibleEdition = owner.Timestamp;
        }

        if (rowTimer is null)
        {
            rowTimer = new DispatcherTimer { Interval = RowInterval };
            rowTimer.Tick += (_, _) => ObserveRows();
        }

        if (OnScreen)
        {
            rowTimer.Start();
        }
        else
        {
            StopWatchingRows();
        }
    }

    /// <summary>
    /// Looks which rows stand on the screen now: one tick of the timer.
    /// </summary>
    internal void ObserveRows()
    {
        if (visibleRows is null || owner is null || actions.Recommendations is not { } recommendations)
        {
            rowTimer?.Stop();
            return;
        }

        var shown = visibleRows.Observe(RowsOnScreen());
        if (shown.Count > 0)
        {
            var list = owner.Id;
            recommendations.Run(() => recommendations.Exposures.ShownAsync(list, shown));
        }

        // The shell and the sheets tell when the page returns.
        if (!visibleRows.IsWaiting || !OnScreen)
        {
            rowTimer?.Stop();
        }
    }

    // Behind the player, a sheet or another tab, and while another app is in front, nothing is on the screen.
    private bool OnScreen => attached && IsEffectivelyVisible && (actions.Shell is not { } shell ||
        !shell.IsInBackground && !shell.IsContentCovered && !shell.IsNowPlayingOpen && !shell.IsCarModeOpen &&
        shell.Surface?.HasSheet != true && shell.SelectedTab.Stack.Top.ViewModel == model);

    private void StopWatchingRows()
    {
        rowTimer?.Stop();
        visibleRows?.Interrupt();
    }

    // A quick return can reuse the page before its outgoing transition detaches it.
    private void OnRowStackChanged(StackChange change)
    {
        if (change.From.ViewModel == model) StopWatchingRows();
        else if (change.To.ViewModel == model) WatchRows();
    }

    // Nothing tells that a sheet opens, and a short one may come and go between two looks of the timer.
    private void OnSheetClosed(BottomSheet sheet)
    {
        visibleRows?.Interrupt();
        WatchRows();
    }

    private List<long> RowsOnScreen()
    {
        var rows = new List<long>();
        if (!OnScreen || listScroller is not { } scroll)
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
