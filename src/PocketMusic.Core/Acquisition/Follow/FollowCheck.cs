using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Background;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Acquisition.Follow;

/// <summary>
/// How a run of the check ended.
/// </summary>
public enum FollowCheckOutcome
{
    /// <summary>
    /// Every artist due was checked (some may have failed).
    /// </summary>
    Done,

    /// <summary>
    /// «Похожесть и новые релизы» or MusicBrainz is switched off in «Внешние сервисы»: nothing was asked.
    /// </summary>
    Disabled,

    /// <summary>
    /// No Wi-Fi, music started playing, or MusicBrainz did not answer: the artists not checked yet wait for the next run, which comes
    /// soon.
    /// </summary>
    Deferred,
}

/// <summary>
/// The result of a run of the check.
/// </summary>
/// <param name="Outcome">
/// How the run ended.
/// </param>
/// <param name="Found">
/// The new releases the notification has not told yet (this run found them, or a run cut short before it could tell them).
/// </param>
public sealed record FollowCheckResult(FollowCheckOutcome Outcome, IReadOnlyList<FollowedRelease> Found);

/// <summary>
/// The daily check of new releases of the followed artists (operation «Похожесть и новые релизы»): asks MusicBrainz for the release
/// groups of each artist by its MBID, Wi-Fi only, one artist after another by ID; an artist checked in the last 20 hours is skipped, so
/// a run cut short goes on where it stopped. An artist without an MBID is not searched by its name: it waits until the owner chooses its
/// artist of MusicBrainz. A release group the snapshot of the artist did not have, with a first release date of at most 14 days ago, is
/// new; an older one only joins the discography; one of the future, or one whose year or month cannot tell yet, is not recorded until it
/// can.
/// </summary>
/// <param name="follows">
/// The subscriptions.
/// </param>
/// <param name="writer">
/// The writer of the library.
/// </param>
/// <param name="musicBrainz">
/// The client of MusicBrainz.
/// </param>
/// <param name="services">
/// The switches of «Внешние сервисы».
/// </param>
/// <param name="time">
/// The clock.
/// </param>
/// <param name="playing">
/// Defers the check while music plays.
/// </param>
/// <param name="network">
/// Defers the check without Wi-Fi.
/// </param>
/// <param name="downloads">
/// The automatic downloads of the new releases.
/// </param>
/// <param name="logger">
/// Log.
/// </param>
public sealed class FollowCheck(ArtistFollows follows, LibraryDbWriter writer, MusicBrainzClient musicBrainz, ExternalServices services,
    TimeProvider time, IPlayingTracks? playing = null, INetworkStatus? network = null, ISubscriptionDownloads? downloads = null,
    ILogger<FollowCheck>? logger = null)
{
    /// <summary>
    /// An artist checked this recently is not asked about again.
    /// </summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(20);

    private readonly ILogger _logger = logger ?? NullLogger<FollowCheck>.Instance;
    private readonly SemaphoreSlim _running = new(1, 1);

    /// <summary>
    /// Whether the check may ask MusicBrainz at all.
    /// </summary>
    public bool Enabled => services.IsOperationEnabled(OutboundOperation.NewReleases) && services.IsEnabled(OutboundProvider.MusicBrainz);

    /// <summary>
    /// Checks the artists due, then, when every one of them was checked, lets the automatic downloads queue the new releases.
    /// </summary>
    /// <param name="token">
    /// Stops the run (the system stopped the job); the artists not checked wait for the next run.
    /// </param>
    /// <returns>
    /// What the run found.
    /// </returns>
    public async Task<FollowCheckResult> RunAsync(CancellationToken token)
    {
        if (!Enabled)
            return new(FollowCheckOutcome.Disabled, []);
        await _running.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var outcome = await CheckDueAsync(token).ConfigureAwait(false);
            await follows.LoadAsync().ConfigureAwait(false);
            // The downloads go only after a whole check: a run cut short by Wi-Fi or music does not download on its way out. The
            // releases wait in the library, so the next run queues what this one did not.
            if (outcome == FollowCheckOutcome.Done && downloads is not null)
                await downloads.QueueAsync(token).ConfigureAwait(false);
            return new(outcome, outcome == FollowCheckOutcome.Disabled ? [] : await follows.UnnotifiedAsync().ConfigureAwait(false));
        }
        finally
        {
            _running.Release();
        }
    }

    private async Task<FollowCheckOutcome> CheckDueAsync(CancellationToken token)
    {
        await writer.Ready.ConfigureAwait(false);
        var due = time.GetUtcNow().Subtract(OwnerRun.IsAsked ? TimeSpan.Zero : Interval).ToUnixTimeMilliseconds();
        var artists = await writer.Database.ReadAsync(c => c.Query("""
            SELECT id, mbid, followed_at FROM artist
            WHERE followed=1 AND (follow_last_check_at IS NULL OR follow_last_check_at<=@due)
            ORDER BY id
            """, r => (Id: r.GetInt64(0), Mbid: r.GetStringOrNull(1), FollowedAt: r.GetInt64OrNull(2)), ("@due", due))).ConfigureAwait(false);
        foreach (var artist in artists)
        {
            token.ThrowIfCancellationRequested();
            if (playing?.IsPlaying == true || network is { IsUnmetered: false })
                return FollowCheckOutcome.Deferred;
            if (artist.Mbid is not { } mbid)
            {
                // Nothing is asked by the name: the owner chooses the artist of MusicBrainz on its page or in its discography.
                await RecordAsync(artist.Id, ok: 2).ConfigureAwait(false);
                continue;
            }

            try
            {
                var groups = await musicBrainz.BrowseReleaseGroupsAgainAsync(mbid, Intent(), token).ConfigureAwait(false);
                await ApplyAsync(artist.Id, artist.FollowedAt, groups).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is PlaybackDeferredException or OutboundWifiRequiredException)
            {
                return FollowCheckOutcome.Deferred;
            }
            catch (OutboundServiceDisabledException)
            {
                return FollowCheckOutcome.Disabled;
            }
            catch (MetadataUnavailableException ex)
            {
                // MusicBrainz did not answer this artist after its repeats: the others are not asked now and stay due, so the next run,
                // which comes soon, asks them and this one again.
                _logger.LogInformation("The new releases of an artist could not be checked ({Error}).", ex.Message);
                await RecordAsync(artist.Id, ok: 0).ConfigureAwait(false);
                return FollowCheckOutcome.Deferred;
            }
        }

        return FollowCheckOutcome.Done;
    }

    private OutboundIntent Intent() => OutboundIntent.NewReleases(() => playing is not { IsPlaying: true });

    private Task RecordAsync(long artistId, int ok) => writer.ExecuteAsync(c => c.Execute("""
        UPDATE artist SET follow_last_check_at=@now, follow_last_check_ok=@ok WHERE id=@id
        """, ("@id", artistId), ("@ok", ok), ("@now", time.GetUtcNow().ToUnixTimeMilliseconds())));

    private Task ApplyAsync(long artistId, long? followedAt, IReadOnlyList<MbReleaseGroup> groups)
    {
        var now = time.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        // The day of the subscription: the first check of an artist followed without its cached discography finds as new only what came
        // out since then.
        var followed = DateOnly.FromDateTime((followedAt is { } at ? DateTimeOffset.FromUnixTimeMilliseconds(at) : now).UtcDateTime);
        return writer.ExecuteAsync(c =>
        {
            var known = c.Query("SELECT release_key FROM follow_release WHERE artist_id=@id", r => r.GetString(0), ("@id", artistId))
                .ToHashSet(StringComparer.Ordinal);
            // The first check of an artist (nothing known, never checked) learns its releases: only one out since the subscription is new.
            var first = known.Count == 0 && c.Scalar<long?>("SELECT follow_last_ok_at FROM artist WHERE id=@id", ("@id", artistId)) is null;
            foreach (var group in groups)
            {
                var types = DiscographyMatching.TypeOf(group);
                if (known.Contains(group.Id))
                {
                    c.Execute("""
                        UPDATE follow_release SET title=@title, types=@types, first_release_date=@date WHERE artist_id=@id AND release_key=@key
                        """, ("@id", artistId), ("@key", group.Id), ("@title", group.Title), ("@types", (int)types), ("@date", group.FirstReleaseDate));
                    continue;
                }

                // A release of the future is recorded when it is out; one of a year or a month that is partly within the 14 days when it
                // is clear whether it is new.
                if (FollowDates.Earliest(group.FirstReleaseDate) is { } start && start > today || FollowDates.IsUncertain(group.FirstReleaseDate, today))
                    continue;
                var isNew = FollowDates.IsFresh(group.FirstReleaseDate, today) && (!first || FollowDates.Earliest(group.FirstReleaseDate) >= followed);
                c.Execute("""
                    INSERT INTO follow_release(artist_id,release_key,title,types,first_release_date,found_at,is_new)
                    VALUES(@id,@key,@title,@types,@date,@now,@new)
                    """, ("@id", artistId), ("@key", group.Id), ("@title", group.Title), ("@types", (int)types),
                    ("@date", group.FirstReleaseDate), ("@now", now.ToUnixTimeMilliseconds()), ("@new", isNew ? 1 : 0));
            }

            c.Execute("""
                UPDATE artist SET follow_last_check_at=@now, follow_last_check_ok=1, follow_last_ok_at=@now WHERE id=@id
                """, ("@id", artistId), ("@now", now.ToUnixTimeMilliseconds()));
        });
    }
}
