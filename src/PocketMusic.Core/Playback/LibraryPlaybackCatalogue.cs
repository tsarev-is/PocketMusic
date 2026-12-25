using Microsoft.Data.Sqlite;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.DataSafety.Migrations;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Playback;

/// <summary>
/// Reads playable library files, metadata and visibility from the library database.
/// </summary>
public sealed class LibraryPlaybackCatalogue(LibraryDatabase database, IStorageAccess access, ILibraryScanner scanner, IPublishFileSystem files)
    : IPlaybackCatalogue
{
    private T Read<T>(Func<Microsoft.Data.Sqlite.SqliteConnection, T> read) =>
        access.AwaitingUpgradeGrant ? UpgradeDatabasePreview.Read(database, read) : database.Read(read);

    public bool CanReadFiles => access.HasCollectionAccess && access.IsMounted;

    public IReadOnlySet<long> ExcludedTracks() => Read(connection => connection.Query("""
        SELECT t.id FROM track t
        LEFT JOIN release r ON r.id = t.release_id
        WHERE t.state <> 'active' OR t.hidden_at IS NOT NULL OR r.hidden_at IS NOT NULL
        """, reader => reader.GetInt64(0)).ToHashSet());

    public IReadOnlySet<long> DislikedTracks() => Read(connection => MigrationRunner.GetVersion(connection) < Recommendations.Control.Dislikes.Version
        ? [] : Recommendations.Control.Dislikes.Tracks(connection).Keys.Concat(OfExcludedArtists(connection)).ToHashSet());

    public IReadOnlySet<long> TracksOfExcludedArtists() => Read(connection => OfExcludedArtists(connection).ToHashSet());

    private static IEnumerable<long> OfExcludedArtists(Microsoft.Data.Sqlite.SqliteConnection connection) =>
        MigrationRunner.GetVersion(connection) < Recommendations.Control.ExcludedArtists.Version ? [] : Recommendations.Control.ExcludedArtists.Tracks(connection).Keys;

    public IReadOnlyDictionary<long, PlaybackTrack> GetTracks(IReadOnlyList<long> trackIds)
    {
        if (trackIds.Count == 0)
            return new Dictionary<long, PlaybackTrack>();

        if (trackIds.Any(NetworkTrackIds.IsNetwork))
            return WithNetworkTracks(trackIds);

        return FromFiles(trackIds, "SELECT p.file_id FROM v_track_playable_file p WHERE p.track_id = t.id");
    }

    // file: the query that chooses the file of the track t.
    private Dictionary<long, PlaybackTrack> FromFiles(IReadOnlyList<long> trackIds, string file)
    {
        var (list, parameters) = Sql.InList(trackIds);
        return Read(connection =>
        {
            // Playback can read a release 0.3.0 catalogue before or just after the folder grant, while migration is pending.
            var version = MigrationRunner.GetVersion(connection);
            var hasAnalysis = version >= 21;
            var gain = version >= 29
                ? """
                  CASE WHEN a.local_replacement=1 THEN a.rg_track_gain_calc ELSE coalesce(f.rg_track_gain,a.rg_track_gain_calc) END,
                  CASE WHEN a.local_replacement=1 THEN a.true_peak ELSE coalesce(f.rg_track_peak,a.true_peak) END,
                  CASE WHEN a.local_replacement=1 THEN r.rg_album_gain_calc ELSE coalesce(f.rg_album_gain,r.rg_album_gain_calc) END,
                  CASE WHEN a.local_replacement=1 THEN r.rg_album_peak_calc ELSE coalesce(f.rg_album_peak,r.rg_album_peak_calc) END
                  """
                : hasAnalysis
                    ? """
                      coalesce(f.rg_track_gain,a.rg_track_gain_calc), coalesce(f.rg_track_peak,a.true_peak),
                      coalesce(f.rg_album_gain,r.rg_album_gain_calc), coalesce(f.rg_album_peak,r.rg_album_peak_calc)
                      """
                    : "f.rg_track_gain, f.rg_track_peak, f.rg_album_gain, f.rg_album_peak";
            var analysisJoin = hasAnalysis ? "LEFT JOIN file_analysis a ON a.file_id=f.id AND a.state='done'" : "";
            var transition = version >= 48
                ? "x.key,x.mode,x.key_confidence,x.audible_start_ms,x.audible_end_ms,x.outro_start_ms,v.bpm"
                : "NULL,NULL,NULL,NULL,NULL,NULL,NULL";
            var transitionJoin = version >= 48 ? $"""
                LEFT JOIN track_transition x ON x.file_id=f.id
                LEFT JOIN track_vec v ON v.recording_id=t.recording_id AND v.state='done' AND v.model={Analysis.Sound.SoundStore.ActiveModel}
                """ : "";
            var lyricsOffset = version >= 29 ? "coalesce((SELECT lo.offset_ms FROM lyrics_offset lo WHERE lo.file_id=f.id),0)" : "0";
            return connection.Query($"""
            SELECT t.id, coalesce(t.title_override, rec.title), f.path, r.id,
                (SELECT group_concat(name, ', ') FROM (
                    SELECT a.name FROM {Library.Indexing.JointCredits.WrittenCredits(connection)} ra JOIN artist a ON a.id = ra.artist_id
                    WHERE ra.recording_id = t.recording_id ORDER BY ra.position)),
                r.title, art.sha256, coalesce(f.duration_ms, rec.duration_ms),
                {gain}, t.recording_id,
                f.container IS 'webm' AND EXISTS (
                    SELECT 1 FROM provenance p WHERE p.file_id = f.id AND p.source = 'download'),
                {lyricsOffset}, t.disc_no, t.track_no, {transition}
            FROM track t
            JOIN recording rec ON rec.id = t.recording_id
            LEFT JOIN release r ON r.id = t.release_id
            LEFT JOIN file f ON f.id = ({file})
            {analysisJoin}
            {transitionJoin}
            LEFT JOIN artwork art ON art.id = coalesce(r.artwork_id, f.folder_artwork_id, f.artwork_id)
            WHERE t.id IN
            """ + list, reader => new PlaybackTrack(reader.GetInt64(0), reader.GetString(1),
                reader.GetStringOrNull(2), reader.GetInt64OrNull(3), reader.GetStringOrNull(4),
                reader.GetStringOrNull(5), reader.GetStringOrNull(6), reader.GetInt64OrNull(7),
                new(reader.GetDoubleOrNull(8), reader.GetDoubleOrNull(9),
                    reader.GetDoubleOrNull(10), reader.GetDoubleOrNull(11)),
                reader.GetInt64(12)) {
                    IsDownloadedWebm = reader.GetBoolean(13), LyricsOffsetMs = reader.GetInt64(14),
                    DiscNumber = (int?)reader.GetInt64OrNull(15), TrackNumber = (int?)reader.GetInt64OrNull(16),
                    Transition = Analysis.TransitionAnalysis.Read(reader, 17),
                    Bpm = reader.GetDoubleOrNull(23),
                }, parameters)
                .ToDictionary(track => track.TrackId);
        });
    }

    // A network track that was downloaded meanwhile plays from its file, also under the number an old edit of the queue still holds.
    private Dictionary<long, PlaybackTrack> WithNetworkTracks(IReadOnlyList<long> trackIds)
    {
        var loudness = new Dictionary<long, (double Lufs, double? Peak)>();
        var network = Read<IReadOnlyList<NetworkTrack>>(connection =>
        {
            var version = MigrationRunner.GetVersion(connection);
            if (version < 53) return [];
            if (version >= NetworkTrackTable.LoudnessVersion) loudness = NetworkTrackTable.ReadLoudness(connection, trackIds);
            return NetworkTrackTable.Read(connection, trackIds);
        });
        var result = new Dictionary<long, PlaybackTrack>(GetTracks([.. trackIds.Where(id => !NetworkTrackIds.IsNetwork(id))
            .Concat(network.Select(track => track.OwnedTrackId).OfType<long>()).Distinct()]));
        foreach (var track in network)
        {
            if (track.OwnedTrackId is { } owned && result.TryGetValue(owned, out var own))
                result[track.TrackId] = own with { TrackId = track.TrackId };
            else if (track.OwnedTrackId is null)
                result[track.TrackId] = new PlaybackTrack(track.TrackId, track.Title, NetworkTrackIds.UriOf(track.Id), null, track.Artist, track.Album, NetworkCovers.KeyOf(track),
                    DurationMs: track.DurationMs > 0 ? track.DurationMs : null, RecordingId: track.TrackId,
                    // The measured stream is leveled as a file: its gain is relative to the reference of ReplayGain, as the analysis gives it.
                    Gain: loudness.TryGetValue(track.TrackId, out var measured) ? new(AnalysisTuning.TargetLufs - measured.Lufs, measured.Peak, null, null) : null)
                    { NetworkId = track.Id, IsRefused = track.Refused };
        }

        return result;
    }

    public bool FileExists(string path) => files.FileExists(path);

    public ILookup<long, string> CopiesOf(IReadOnlyList<long> trackIds) => Read(connection => trackIds.Where(id => !NetworkTrackIds.IsNetwork(id)).Chunk(500)
        .SelectMany(chunk => Copies(connection, chunk)).ToLookup(copy => copy.TrackId, copy => copy.Path));

    private static List<(long TrackId, long Id, string Path)> Copies(SqliteConnection connection, IReadOnlyList<long> trackIds)
    {
        var (list, parameters) = Sql.InList(trackIds);
        return connection.Query(
            $"""
            SELECT tf.track_id, f.id, f.path FROM track_file tf JOIN file f ON f.id = tf.file_id
            WHERE tf.track_id IN {list} AND f.publish_state = 'published' ORDER BY tf.is_primary DESC, f.id
            """, reader => (reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2)), parameters);
    }

    public PlaybackTrack? FindOtherCopy(long trackId)
    {
        if (NetworkTrackIds.IsNetwork(trackId))
            return null;

        var copies = Read(connection => Copies(connection, [trackId]));
        foreach (var copy in copies)
        {
            if (files.FileExists(copy.Path))
                return FromFiles([trackId], copy.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)).GetValueOrDefault(trackId);
        }

        return null;
    }

    public async Task RescanAsync() => await scanner.RequestScanAsync(ScanScope.Full).ConfigureAwait(false);
}
