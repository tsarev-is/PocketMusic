using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Background;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Fragments;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Core.Settings;
using PocketMusic.Core.Worker;

namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// Makes the editions that are due: at night for the morning, and after a night without the charger at the first start of the app. Works on
/// saved data only, on a thread of the lowest priority, so that neither the sound nor the scrolling waits for it.
/// </summary>
/// <param name="writer">
/// The writer of the library.
/// </param>
/// <param name="store">
/// The editions.
/// </param>
/// <param name="affinities">
/// The taste.
/// </param>
/// <param name="graph">
/// The graph of artists.
/// </param>
/// <param name="settings">
/// The settings «Рекомендации».
/// </param>
/// <param name="clock">
/// The clock with the time zone of the phone.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
/// <param name="services">
/// The switches of «Внешние сервисы»: whether the feed of new releases is waited for, and whether music outside the collection is looked for at all.
/// </param>
/// <param name="sound">
/// Tells whether a sound model is on the phone; without it «Открытия недели», «Настроение недели», «Сейчас подходит» and the order of the tracks do not follow the sound.
/// </param>
/// <param name="facets">
/// The facets of the taste, found again before the mixes are made of them.
/// </param>
/// <param name="streams">
/// Whether «Новое из сети» lets the mixes take tracks from outside the collection; the network itself matters only when they play.
/// </param>
/// <param name="switches">
/// Whether the owner wants the mixes to be made.
/// </param>
/// <param name="partner">
/// The owner's other device, when it makes the same lists.
/// </param>
/// <param name="heavy">
/// Chooses the tracks, or <see langword="null"/> to do it here.
/// </param>
public sealed class EditionService(LibraryDbWriter writer, EditionStore store, AffinityStore affinities, ArtistGraphStore graph, ISettingsStore settings, TimeProvider clock,
    ILogger<EditionService> logger, ExternalServices? services = null, ICandidateSound? sound = null, Facets.FacetStore? facets = null,
    NetworkTracks.INetworkTrackAccess? streams = null, BackgroundSwitches? switches = null, IEditionPartner? partner = null, IHeavyQueries? heavy = null)
{
    private readonly IHeavyQueries _heavy = heavy ?? new LocalHeavyQueries(writer.Database, logger);
    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <summary>
    /// Makes every edition that is missing by the schedule. Runs one after another: whoever comes second finds nothing to do.
    /// </summary>
    /// <param name="ahead">
    /// Whether to make the editions of the coming morning too: the work of the night jobs. Without it only those whose hour has passed are made.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the work; the editions written so far stay, the one in progress leaves nothing.
    /// </param>
    /// <returns>
    /// How many lists got an edition.
    /// </returns>
    public Task<int> RunDueAsync(bool ahead, CancellationToken cancellationToken = default) => RunDueAsync(ahead, null, cancellationToken);

    /// <summary>
    /// Makes every edition that is missing by the schedule and tells which ones this run has written.
    /// </summary>
    /// <param name="ahead">
    /// Whether to make the editions of the coming morning too.
    /// </param>
    /// <param name="published">
    /// Gets the numbers of the editions this run has written, or <see langword="null"/>.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the work; the editions written so far stay, the one in progress leaves nothing.
    /// </param>
    /// <returns>
    /// How many lists got an edition.
    /// </returns>
    public Task<int> RunDueAsync(bool ahead, ICollection<long>? published, CancellationToken cancellationToken = default) =>
        RunAsync(() => store.MissingAsync(ahead, cancellationToken), cancellationToken, published: published);

    /// <summary>
    /// Whether an edition whose hour has passed is missing.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// Whether <see cref="RunDueAsync(bool, CancellationToken)"/> has something to do without the coming morning.
    /// </returns>
    public async Task<bool> IsDueAsync(CancellationToken cancellationToken = default) =>
        !IsOff && (await store.MissingAsync(ahead: false, cancellationToken).ConfigureAwait(false)).Count > 0 && await HasTracksAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Makes every edition of now again from what is known at this moment: the owner does not want to wait for the night. A mix comes out with other
    /// tracks than the one it replaces, as far as its taste has them.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the work; an edition that is not made again stays.
    /// </param>
    /// <returns>
    /// How many lists got an edition.
    /// </returns>
    public Task<int> RemakeAsync(CancellationToken cancellationToken = default) => RunAsync(() => Task.FromResult(store.Due()), cancellationToken, remake: true);

    /// <summary>
    /// Makes «Сейчас подходит» for the coming hours. The lists of the night are left to the charger and the rest of the phone.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// Whether an edition was made.
    /// </returns>
    public async Task<bool> RunSlotAsync(CancellationToken cancellationToken = default) => await RunAsync(async () =>
        [.. (await store.MissingAsync(ahead: true, cancellationToken).ConfigureAwait(false)).Where(missing => missing.List.Every is not null)], cancellationToken).ConfigureAwait(false) > 0;

    /// <summary>
    /// Makes «Радар релизов» again when the feed of its day has come after it was made and before it is out.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// Whether the edition was replaced.
    /// </returns>
    public async Task<bool> RefreshProvisionalAsync(CancellationToken cancellationToken = default) => await RunAsync(async () =>
        await store.ProvisionalAsync(EditionCatalog.ReleaseRadar, cancellationToken).ConfigureAwait(false) is { } at &&
            await writer.Database.ReadAsync(c => HasFeed(c, DateOnly.FromDateTime(at)), cancellationToken).ConfigureAwait(false) ? [(EditionCatalog.ReleaseRadar, at)] : [], cancellationToken).ConfigureAwait(false) > 0;

    private bool IsOff => switches is { Editions: false };

    private async Task<int> RunAsync(Func<Task<IReadOnlyList<(EditionList List, DateTime At)>>> choose, CancellationToken cancellationToken, bool remake = false,
        ICollection<long>? published = null)
    {
        if (IsOff)
        {
            return 0;
        }

        // The owner's other device may have made them already. What it has made comes with the answer, and nothing is missing any more.
        var asks = partner is not null && !remake;
        if (asks && (await choose().ConfigureAwait(false)).Count > 0)
            await partner!.AskAsync(cancellationToken).ConfigureAwait(false);
        var made = await MakeAsync(choose, remake, published, cancellationToken).ConfigureAwait(false);
        if (partner is not null && made > 0)
            await partner.TellAsync(cancellationToken).ConfigureAwait(false);
        return made;
    }

    private async Task<int> MakeAsync(Func<Task<IReadOnlyList<(EditionList List, DateTime At)>>> choose, bool remake, ICollection<long>? published, CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var making = partner?.Making();
        try
        {
            var missing = await choose().ConfigureAwait(false);
            if (missing.Count == 0 || !await HasTracksAsync(cancellationToken).ConfigureAwait(false))
            {
                return 0;
            }

            var started = clock.GetTimestamp();
            var taste = await affinities.RefreshAsync(cancellationToken).ConfigureAwait(false);
            await graph.EnsureFreshAsync(cancellationToken).ConfigureAwait(false);
            if (facets is not null && missing.Any(m => m.List == EditionCatalog.Mix))
            {
                try
                {
                    await facets.EnsureFreshAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
                {
                    // The lists come out on the facets of yesterday, or without any by the rules of v1.
                    logger.LogError(exception, "The facets of the taste could not be found.");
                }
            }

            var now = clock.GetUtcNow();

            // Asked before the releases are read: a feed that comes in between makes the radar again.
            var radar = missing.Where(m => m.List == EditionCatalog.ReleaseRadar).Select(m => (DateOnly?)DateOnly.FromDateTime(m.At)).FirstOrDefault();
            var waitsForFeed = radar is { } friday && !await writer.Database.ReadAsync(c => HasFeed(c, friday), cancellationToken).ConfigureAwait(false);
            var request = new EditionRequest(now.ToUnixTimeMilliseconds(), taste, clock.LocalTimeZone.GetUtcOffset(now), RecommendationSettings.Read(settings), graph.NetworkAllowed,
                sound is { IsReady: true },
                services?.IsOperationEnabled(OutboundOperation.DiscoveryCandidates) != false && streams is not null && streams.Refusal != NetworkTracks.NetworkTrackRefusal.Off,
                remake, [.. missing.Select(m => new AskedEdition(m.List.Generator, m.At))]);
            using var choosing = _heavy.MakeEditions(request, cancellationToken).GetEnumerator();
            var made = 0;
            foreach (var (list, _) in missing)
            {
                ScheduledRun.Check(cancellationToken);
                if (IsOff)
                {
                    break;
                }

                if (await QuietlyAsync(() => choosing.MoveNext() ? choosing.Current : null).ConfigureAwait(false) is not { } drafts)
                {
                    continue;
                }

                try
                {
                    if (list == EditionCatalog.ReleaseRadar && waitsForFeed && !remake)
                    {
                        drafts = [.. drafts.Select(draft => draft with { Provisional = true })];
                    }

                    made += await store.PublishAsync(drafts, cancellationToken, remake, published).ConfigureAwait(false) ? 1 : 0;
                }
                catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
                {
                    // One list that cannot be made does not hold back the others; it is tried again at the next occasion.
                    logger.LogError(exception, $"The edition of {list.Generator} could not be written.");
                }
            }

            logger.LogInformation("Editions: {Made} of {Missing} lists in {Milliseconds:F0} ms.", made, missing.Count, clock.GetElapsedTime(started).TotalMilliseconds);
            return made;
        }
        finally
        {
            _turn.Release();
        }
    }

    // An empty library has no editions: the first ones are made when there is something to choose from, not a day later.
    private Task<bool> HasTracksAsync(CancellationToken cancellationToken) =>
        writer.Database.ReadAsync(c => c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM v_track_visible t JOIN v_track_playable_file f ON f.track_id = t.id)") != 0, cancellationToken);

    // Whether the common feed of the day is here, or the owner does not let the app ask for it.
    private bool HasFeed(SqliteConnection connection, DateOnly day) =>
        services?.IsOperationEnabled(OutboundOperation.NewReleases) != true || FreshReleases.ArrivedSince(connection, EditionSchedule.ToUtc(day.ToDateTime(TimeOnly.MinValue), clock.LocalTimeZone));

    internal static Task<T> QuietlyAsync<T>(Func<T> work)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            QuietThreads.LowerCurrent();
            try
            {
                result.SetResult(work());
            }
            catch (OperationCanceledException exception)
            {
                result.SetCanceled(exception.CancellationToken);
            }
            catch (Exception exception)
            {
                result.SetException(exception);
            }
        })
        {
            IsBackground = true,
            Name = "Editions",
        };
        thread.Start();
        return result.Task;
    }
}
