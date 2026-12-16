using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Search.Matching;

namespace PocketMusic.Core.Upgrades;

/// <summary>
/// A route of the upgrades: the source and the kind of the improvement. The pilot measures each one alone.
/// </summary>
public enum UpgradeRoute
{
    /// <summary>
    /// YouTube Music, the album track instead of the sound of a video clip.
    /// </summary>
    Album,

    /// <summary>
    /// YouTube Music, a better stream of the same recording: Opus instead of the spare AAC 128.
    /// </summary>
    Format,
}

/// <summary>
/// A track on a route.
/// </summary>
internal readonly record struct UpgradeItemKey(long TrackId, UpgradeRoute Route);

/// <summary>
/// The names of the routes in the database.
/// </summary>
internal static class UpgradeRoutes
{
    internal static string Name(UpgradeRoute route) => route == UpgradeRoute.Album ? "album" : "format";

    internal static UpgradeRoute Parse(string name) => name == "album" ? UpgradeRoute.Album : UpgradeRoute.Format;
}

/// <summary>
/// The state of a track for the upgrades.
/// </summary>
public enum UpgradeTrackState
{
    /// <summary>
    /// «Достигает цели».
    /// </summary>
    Reached,

    /// <summary>
    /// «Не определено»: the file is not analysed, or its format has no target.
    /// </summary>
    Undetermined,

    /// <summary>
    /// «Ниже цели».
    /// </summary>
    Below,
}

/// <summary>
/// What the upgrades know of a track before any request.
/// </summary>
/// <param name="Facts">
/// The facts «Найти копию лучше» works with.
/// </param>
/// <param name="State">
/// Its state against the quality target.
/// </param>
/// <param name="VideoId">
/// The YouTube Music element its file was downloaded from, if any.
/// </param>
/// <param name="Downloaded">
/// Whether the app downloaded the file; a file the owner brought is never upgraded without a press.
/// </param>
/// <param name="Held">
/// Whether the owner pinned the track, or a replacement of it waits or runs.
/// </param>
public sealed record UpgradeTrack(TrackCopyFacts Facts, UpgradeTrackState State, string? VideoId, bool Downloaded, bool Held)
{
    /// <summary>
    /// The routes that suit the track, the fix of the source first; empty for a track that must get no requests.
    /// </summary>
    public IReadOnlyList<UpgradeRoute> Routes
    {
        get
        {
            if (State != UpgradeTrackState.Below || !Downloaded || Held)
                return [];
            var routes = new List<UpgradeRoute>(2);
            if (Facts.ClipVideo || Facts.Quality.FromClip)
                routes.Add(UpgradeRoute.Album);
            // The clip at a good bitrate needs the album track, not another stream of the clip.
            if (VideoId is not null && QualityTarget.Of(Facts.Quality) == TargetState.Below)
                routes.Add(UpgradeRoute.Format);
            return routes;
        }
    }

    /// <summary>
    /// The traffic a full download of a better copy takes, for the preview: Opus 160 for the length of the track and the look-ups.
    /// </summary>
    public long EstimatedBytes => (Facts.DurationMs ?? 240_000) * 160 / 8 + Acquisition.DownloadCoordinator.ResolveOverhead * 2;

    /// <summary>
    /// Reads a track.
    /// </summary>
    /// <param name="c">
    /// The connection.
    /// </param>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="goal">
    /// «Достаточное качество» of the owner; the pilot keeps the target it was calibrated with.
    /// </param>
    /// <returns>
    /// The track, or <see langword="null"/> when it is gone.
    /// </returns>
    internal static UpgradeTrack? Read(SqliteConnection c, long trackId, QualityGoal goal = QualityGoal.Standard)
    {
        if (BetterCopySearch.ReadTrack(c, trackId) is not { } facts)
            return null;

        var state = StateOf(facts.Quality, goal);
        var origin = c.Query(
            "SELECT source_id FROM provenance WHERE file_id = @f AND source = 'download' ORDER BY fetched_at DESC, id DESC LIMIT 1",
            r => (Found: true, Id: r.GetStringOrNull(0)), ("@f", facts.FileId)).SingleOrDefault();
        var video = origin.Id?.Split(':', 2) is ["YouTubeMusic" or "YouTube", { Length: 11 } id] ? id : null;
        var held = c.Scalar<long>(
            """
            SELECT EXISTS (SELECT 1 FROM upgrade_state WHERE track_id = @t AND pinned = 1)
                OR EXISTS (SELECT 1 FROM file_swap WHERE track_id = @t AND state IN ('review', 'pending'))
                OR EXISTS (SELECT 1 FROM download_job WHERE target_track_id = @t AND target_kind = 'replacement' AND superseded = 0
                    AND swap_kind <> 'upgrade' AND state NOT IN ('imported', 'failed', 'cancelled'))
                OR EXISTS (SELECT 1 FROM track t LEFT JOIN release r ON r.id = t.release_id
                    WHERE t.id = @t AND (t.hidden_at IS NOT NULL OR r.hidden_at IS NOT NULL))
            """, ("@t", trackId)) != 0;
        return new UpgradeTrack(facts, state, video, origin.Found, held);
    }

    internal static UpgradeTrackState StateOf(QualityFacts quality, QualityGoal goal = QualityGoal.Standard) =>
        // Only a measured file is weighed: the bitrate a container declares is not evidence.
        (quality.Evidence == QualityEvidence.Measured ? QualityTarget.Of(quality, goal) : TargetState.Undetermined) switch
        {
            TargetState.Undetermined => UpgradeTrackState.Undetermined,
            _ when quality.FromClip => UpgradeTrackState.Below,
            TargetState.Below => UpgradeTrackState.Below,
            TargetState.Reached => UpgradeTrackState.Reached,
            _ => UpgradeTrackState.Undetermined,
        };
}
