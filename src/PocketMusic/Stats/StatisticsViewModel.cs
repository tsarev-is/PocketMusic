using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Recommendations.Recaps;
using PocketMusic.Core.Recommendations.Stats;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Stats;

/// <summary>
/// Opens the statistics page in the Home tab stack.
/// </summary>
public sealed record StatisticsRef : NavRef;

internal enum ReportState { Pending, Skeleton, Empty, EmptyPeriod, Error, Ready }

internal abstract record StatsRow;
internal sealed record SectionHeading(string Title) : StatsRow;
internal sealed record Readout(string Title, string Detail, string Speech, bool Summary = false) : StatsRow;
internal sealed record RankedItem(int Rank, string Name, string Detail, string Speech, PlaceholderArt Fallback, long? Artwork, bool Round, Action Activate) : StatsRow;

/// <summary>
/// Remembers the selected periods, reads the current report and supplies accessible rows and playback actions.
/// </summary>
public sealed class StatisticsViewModel(
    IStatistics statistics, IAppSettings settings, INavigator navigator, ShellViewModel shell,
    IPlaybackService playback, TimeProvider clock, ILogger<StatisticsViewModel> logger, RecapStore? recaps = null) : ObservableObject
{
    private const string SegmentKey = "stats.segment";
    private const string DaysKey = "stats.listening";
    private const string WeeksKey = "stats.recommendations";
    private CancellationTokenSource? _pending;
    private ListeningReport? _shownListening;

    internal bool Recommendations { get; private set; } = settings.Get(SegmentKey) == "recommendations";
    internal ListeningPeriod Days { get; private set; } = Restore(settings.Get(DaysKey), ListeningPeriod.Month);
    internal RecommendationPeriod Weeks { get; private set; } = Restore(settings.Get(WeeksKey), RecommendationPeriod.Week);
    internal ReportState State { get; private set; }
    internal IReadOnlyList<StatsRow> Rows { get; private set; } = [];
    internal TabViewModel Home { get; } = shell.Tabs.Single(tab => tab.Id == TabId.Home);
    internal RelayCommand Library { get; } = new(() => shell.SelectTab(TabId.Library));

    /// <summary>
    /// Whether the app makes recaps: then the page has the section «Итоги».
    /// </summary>
    internal bool HasRecaps { get; } = recaps is not null;

    internal void OpenRecaps() => navigator.Open(new RecapsRef());

    private static T Restore<T>(string? value, T fallback) where T : struct, Enum =>
        Enum.TryParse<T>(value, out var saved) && Enum.IsDefined(saved) ? saved : fallback;

    internal void SelectSegment(bool recommendations)
    {
        if (recommendations == Recommendations) return;
        Recommendations = recommendations;
        settings.Set(SegmentKey, recommendations ? "recommendations" : "listening");
        _ = RefreshAsync(selectionChanged: true);
    }

    internal void SelectPeriod(ListeningPeriod period)
    {
        if (Days == period) return;
        Days = period;
        settings.Set(DaysKey, period.ToString());
        _ = RefreshAsync(selectionChanged: true);
    }

    internal void SelectPeriod(RecommendationPeriod period)
    {
        if (Weeks == period) return;
        Weeks = period;
        settings.Set(WeeksKey, period.ToString());
        _ = RefreshAsync(selectionChanged: true);
    }

    internal void Cancel() => _pending?.Cancel();

    internal async Task RefreshAsync(bool selectionChanged = false)
    {
        Cancel();
        using var request = new CancellationTokenSource();
        _pending = request;
        var token = request.Token;
        // Returning to the same selection keeps the report and its scroll position during a refresh.
        var keepReport = !selectionChanged && State is ReportState.Ready or ReportState.Empty or ReportState.EmptyPeriod;
        if (!keepReport) Show(ReportState.Pending);
        try
        {
            var loading = new DelayedLoading(clock);
            void Placeholder(bool visible)
            {
                if (!keepReport && visible && !token.IsCancellationRequested) Show(ReportState.Skeleton);
            }

            if (Recommendations)
            {
                var report = await loading.RunAsync(statistics.RecommendationsAsync(Weeks, token), Placeholder, token);
                token.ThrowIfCancellationRequested();
                var rows = StatsText.Recommendations(report, clock);
                if (!Rows.SequenceEqual(rows)) Show(ReportState.Ready, rows);
            }
            else
            {
                var report = await loading.RunAsync(statistics.ListeningAsync(Days, token), Placeholder, token);
                token.ThrowIfCancellationRequested();
                if (ReferenceEquals(_shownListening, report)) return;
                _shownListening = report;
                if (report.PlayedMs > 0) Show(ReportState.Ready, ListeningRows(report));
                else Show(report.HasHistory ? ReportState.EmptyPeriod : ReportState.Empty);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (token.IsCancellationRequested) return;
            logger.LogWarning(error, "Could not read local statistics.");
            Show(ReportState.Error);
        }
        finally
        {
            if (_pending == request) _pending = null;
        }
    }

    private void Show(ReportState state, IReadOnlyList<StatsRow>? rows = null)
    {
        if (state is ReportState.Pending or ReportState.Error) _shownListening = null;
        State = state;
        Rows = rows ?? [];
        OnPropertyChanged(nameof(State));
    }

    private List<StatsRow> ListeningRows(ListeningReport report)
    {
        List<StatsRow> rows = [StatsText.Totals(report)];
        Add(Strings.Stats_Artists, Strings.Stats_Artist, report.TopArtists, entry => ArtworkPlaceholders.ForArtist(entry.Name), i =>
        {
            // An artist heard only by streams has no page in the library.
            if (report.TopArtists[i].Id > 0) navigator.Open(new ArtistRef(report.TopArtists[i].Id));
        });
        Add(Strings.Stats_Albums, Strings.Stats_Album, report.TopAlbums, entry => ArtworkPlaceholders.ForRelease(entry.Id), i => navigator.Open(new AlbumRef(report.TopAlbums[i].Id)));
        Add(Strings.Stats_Tracks, Strings.Stats_Track, report.TopTracks, entry => ArtworkPlaceholders.ForTrack(entry.Id, entry.Release), i => _ = PlayAsync(report.TopTracks, i));
        return rows;

        void Add(string heading, string kind, IReadOnlyList<TopEntry> items, Func<TopEntry, PlaceholderArt> fallback, Action<int> open)
        {
            if (items.Count == 0) return;
            rows.Add(new SectionHeading(heading));
            for (var index = 0; index < items.Count; index++)
            {
                var i = index;
                var entry = items[i];
                var count = StatsText.Plays.Count(entry.Plays);
                rows.Add(new RankedItem(i + 1, entry.Name, TextFormat.JoinParts(entry.Artist, count),
                    Loc.Format(Strings.Stats_RankedName, i + 1, kind, entry.Name, entry.Artist.Length == 0 ? count : entry.Artist + ", " + count),
                    fallback(entry), entry.Artwork, ReferenceEquals(items, report.TopArtists), () => open(i)));
            }
        }
    }

    private async Task PlayAsync(IReadOnlyList<TopEntry> items, int index)
    {
        // Tracks outside the collection play only in the radio and the mixes.
        if (items[index].Id < 0) return;
        try
        {
            await playback.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Tracks, "stats", Strings.Stats_TopTracks),
                items.Where(t => t.Id > 0).Select(t => t.Id).ToArray(), items.Take(index).Count(t => t.Id > 0)));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogWarning(error, "Could not start the top tracks.");
        }
    }
}
