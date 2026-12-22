using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.SmartPlaylists;

namespace PocketMusic.Core.Library;

/// <summary>
/// An album of the shelf «Недавно добавлено».
/// </summary>
/// <param name="Id">
/// Album ID.
/// </param>
/// <param name="Title">
/// Album title.
/// </param>
/// <param name="AlbumArtist">
/// Album artist.
/// </param>
/// <param name="ArtworkId">
/// Cover, or <see langword="null"/> for the placeholder.
/// </param>
/// <param name="AddedAt">
/// When its latest track was added, Unix milliseconds.
/// </param>
public sealed record RecentAlbum(long Id, string Title, string AlbumArtist, long? ArtworkId, long AddedAt);

/// <summary>
/// What the sheet «О треке» shows about a file.
/// </summary>
/// <param name="TrackId">
/// Track ID.
/// </param>
/// <param name="Path">
/// Absolute path of the file that plays.
/// </param>
/// <param name="Size">
/// Size in bytes.
/// </param>
/// <param name="AddedAt">
/// When the track was added, Unix milliseconds.
/// </param>
/// <param name="Provenance">
/// Where the file came from (<c>local_scan</c>, <c>share</c>, <c>picker</c>...), or <see langword="null"/>.
/// </param>
/// <param name="Container">
/// Container name.
/// </param>
/// <param name="Codec">
/// Codec name.
/// </param>
/// <param name="BitrateKbps">
/// Average bitrate in kbit/s.
/// </param>
/// <param name="SampleRate">
/// Sample rate in Hz.
/// </param>
/// <param name="BitDepth">
/// Bits per sample of a lossless file.
/// </param>
/// <param name="Channels">
/// Number of channels.
/// </param>
/// <param name="TrackGainDb">
/// ReplayGain of the track.
/// </param>
/// <param name="AlbumGainDb">
/// ReplayGain of the album.
/// </param>
/// <param name="OriginId">
/// Source recording identity.
/// </param>
/// <param name="OriginUrl">
/// Address of the source recording.
/// </param>
/// <param name="FetchedAt">
/// Download time in Unix milliseconds.
/// </param>
/// <param name="Quality">
/// Display label of the selected audio stream.
/// </param>
/// <param name="Officiality">
/// Source classification of the recording.
/// </param>
public sealed record TrackFileDetails(
    long TrackId,
    string Path,
    long Size,
    long AddedAt,
    string? Provenance,
    string Container,
    string Codec,
    int? BitrateKbps,
    int? SampleRate,
    int? BitDepth,
    int? Channels,
    double? TrackGainDb,
    double? AlbumGainDb, string? OriginId = null, string? OriginUrl = null, long? FetchedAt = null, string? Quality = null, string? Officiality = null)
{
    /// <summary>
    /// The account of the source that uploaded the file (SoundCloud).
    /// </summary>
    public string? Account { get; init; }

    /// <summary>
    /// How the file came: <c>stream</c> for a stream of the source.
    /// </summary>
    public string? Delivery { get; init; }

    /// <summary>
    /// When the Telegram message of the file was sent, in Unix milliseconds.
    /// </summary>
    public long? MessageDate { get; init; }

    /// <summary>
    /// The public page of the artist or label that supplied the copy.
    /// </summary>
    public string? SourcePage { get; init; }

    /// <summary>
    /// Published file displayed in the details sheet.
    /// </summary>
    public long FileId { get; init; }
    /// <summary>
    /// Persistent local analysis outcome.
    /// </summary>
    public string? AnalysisState { get; init; }
    /// <summary>
    /// The error code of a failed analysis, for example <c>app_exited</c> when the app closed during the decode.
    /// </summary>
    public string? AnalysisError { get; init; }
    /// <summary>
    /// Measured ReplayGain for this file, in dB.
    /// </summary>
    public double? CalculatedTrackGain { get; init; }
    /// <summary>
    /// ReplayGain calculated for the complete edition, in dB.
    /// </summary>
    public double? CalculatedAlbumGain { get; init; }
    /// <summary>
    /// Observed upper frequency limit, in Hz.
    /// </summary>
    public int? BandLimitHz { get; init; }

    /// <summary>
    /// Bitrate from audio packets, when the file has been measured.
    /// </summary>
    public int? EffectiveBitrateKbps { get; init; }

    /// <summary>
    /// Whether a higher-band copy of the same version corroborates a high-confidence transcode observation.
    /// </summary>
    public bool ConfirmedTranscode { get; init; }
    /// <summary>
    /// Verification outcome for the selected file.
    /// </summary>
    public string? Verification { get; init; }
    /// <summary>
    /// Whether identification came from the calculated fingerprint.
    /// </summary>
    public bool FingerprintIdentity { get; init; }
    /// <summary>
    /// Whether the owner can explicitly request fingerprint recognition.
    /// </summary>
    public bool CanRecognize { get; init; }
}

/// <summary>
/// A playlist of the owner that holds a track.
/// </summary>
/// <param name="Id">
/// Playlist ID.
/// </param>
/// <param name="Name">
/// Its name.
/// </param>
public sealed record TrackPlaylist(long Id, string Name);

/// <summary>
/// An artist of a track, with a page of its own.
/// </summary>
/// <param name="Id">
/// Artist ID.
/// </param>
/// <param name="Name">
/// Its name.
/// </param>
public sealed record TrackArtist(long Id, string Name);

/// <summary>
/// Reads for the app shell: the home screen and the sheet «О треке».
/// </summary>
public sealed class ShellQueries(LibraryDatabase database, TimeProvider? time = null)
{
    /// <summary>
    /// Counts the tracks the lists show.
    /// </summary>
    /// <returns>
    /// The number of visible tracks.
    /// </returns>
    public Task<long> CountVisibleTracksAsync()
    {
        return database.ReadAsync(c => c.Scalar<long>("SELECT count(*) FROM v_track_visible"));
    }

    /// <summary>
    /// Whether Home can start playback. Missing files still count in the library.
    /// </summary>
    /// <returns>
    /// Whether a visible track has a playable file.
    /// </returns>
    public Task<bool> HasPlayableAsync() => database.ReadAsync(c => c.Scalar<long>(
        "SELECT EXISTS(SELECT 1 FROM v_track_visible t JOIN v_track_playable_file p ON p.track_id = t.id)") != 0);

    /// <summary>
    /// Albums with visible tracks, latest addition first.
    /// </summary>
    /// <param name="limit">
    /// The most albums to return.
    /// </param>
    /// <returns>
    /// The albums.
    /// </returns>
    public Task<IReadOnlyList<RecentAlbum>> GetRecentlyAddedAlbumsAsync(int limit)
    {
        return database.ReadAsync<IReadOnlyList<RecentAlbum>>(c => c.Query(
            """
            SELECT r.id, r.title, a.name, r.artwork_id, max(t.added_at) AS added
            FROM release r
            JOIN artist a ON a.id = r.album_artist_id
            JOIN v_track_visible t ON t.release_id = r.id
            GROUP BY r.id
            ORDER BY added DESC, r.id DESC
            LIMIT @limit
            """,
            r => new RecentAlbum(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64OrNull(3), r.GetInt64(4)),
            ("@limit", limit)));
    }

    /// <summary>
    /// Reads the file facts of a track's playable copy, or of its catalogue record when no copy is playable (a missing file
    /// still has its «Подробнее»).
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <returns>
    /// The facts, or <see langword="null"/> when the track has no file at all.
    /// </returns>
    public Task<TrackFileDetails?> GetTrackDetailsAsync(long trackId)
    {
        return database.ReadAsync(c => c.Query(
            """
            SELECT t.id, f.path, f.size, t.added_at,
                p.source,
                f.container, f.codec, coalesce(a.effective_bitrate_kbps,f.bitrate), f.sample_rate, f.bit_depth, f.channels, f.rg_track_gain, f.rg_album_gain, p.source_id, p.url, p.fetched_at,
                CASE WHEN json_valid(p.verification_json) THEN json_extract(p.verification_json, '$.quality') END,
                p.officiality, p.original_codec, p.original_bitrate, f.id, a.state, a.rg_track_gain_calc,
                rel.rg_album_gain_calc, a.band_limit_hz, CASE WHEN a.error_code IN ('invalid_request','application_key_unavailable') AND a.acoustid_state IN ('unrecognized','key_required') THEN a.error_code ELSE a.acoustid_state END, a.identity_by_fingerprint,
                a.local_replacement=0 AND a.lookup_requested=0 AND a.fingerprint IS NOT NULL,
                CASE WHEN json_valid(p.verification_json) THEN json_extract(p.verification_json, '$.sourcePage') END,
                CASE WHEN json_valid(p.verification_json) THEN json_extract(p.verification_json, '$.account') END,
                CASE WHEN json_valid(p.verification_json) THEN json_extract(p.verification_json, '$.delivery') END,
                a.effective_bitrate_kbps,
                coalesce(a.transcode_confidence='high' AND a.transcode_reference_cutoff_hz-a.transcode_cutoff_hz>=2000,0),
                CASE WHEN json_valid(p.verification_json) THEN json_extract(p.verification_json, '$.messageDate') END,
                a.error_code
            FROM track t
            JOIN track_file tf ON tf.track_id = t.id
            JOIN file f ON f.id = tf.file_id
            LEFT JOIN file_analysis a ON a.file_id=f.id
            LEFT JOIN release rel ON rel.id=t.release_id
            LEFT JOIN provenance p ON p.id=(SELECT pr.id FROM provenance pr WHERE pr.file_id=f.id
                ORDER BY (pr.source='download') DESC, pr.fetched_at DESC, pr.id DESC LIMIT 1)
            WHERE t.id = @t
            ORDER BY f.id IS NOT (SELECT file_id FROM v_track_playable_file WHERE track_id = t.id), tf.is_primary DESC, f.id
            LIMIT 1
            """,
            r => new TrackFileDetails(
                r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetStringOrNull(4), r.GetString(5), r.GetString(6),
                r.GetInt32OrNull(7), r.GetInt32OrNull(8), r.GetInt32OrNull(9), r.GetInt32OrNull(10), r.GetDoubleOrNull(11),
                r.GetDoubleOrNull(12), r.GetStringOrNull(13), r.GetStringOrNull(14), r.GetInt64OrNull(15),
                r.GetStringOrNull(16) ?? Acquisition.YtDlpProtocol.QualityLabel(r.GetStringOrNull(18),
                    r.GetDoubleOrNull(19) is { } bitrate ? (long)Math.Round(bitrate) : null), r.GetStringOrNull(17))
            {
                FileId = r.GetInt64(20), AnalysisState = r.GetStringOrNull(21),
                CalculatedTrackGain = r.GetDoubleOrNull(22), CalculatedAlbumGain = r.GetDoubleOrNull(23),
                BandLimitHz = r.GetInt32OrNull(24), Verification = r.GetStringOrNull(25),
                FingerprintIdentity = !r.IsDBNull(26) && r.GetBoolean(26), CanRecognize = !r.IsDBNull(27) && r.GetBoolean(27),
                SourcePage = r.GetStringOrNull(28),
                Account = r.GetStringOrNull(29), Delivery = r.GetStringOrNull(30), EffectiveBitrateKbps = r.GetInt32OrNull(31),
                ConfirmedTranscode = r.GetBoolean(32), MessageDate = r.IsDBNull(33) ? null : r.GetInt64(33),
                AnalysisError = r.GetStringOrNull(34),
            },
            ("@t", trackId)).FirstOrDefault());
    }

    /// <summary>
    /// Lists the playlists of the owner that hold a track, by name (generated playlists are not the owner's).
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <returns>
    /// The playlists; empty when the track is in none.
    /// </returns>
    public Task<IReadOnlyList<TrackPlaylist>> GetPlaylistsOfTrackAsync(long trackId)
    {
        return database.ReadAsync<IReadOnlyList<TrackPlaylist>>(c =>
        {
            var rows = c.Query("""
                SELECT p.id,p.name,p.kind FROM playlist p
                WHERE p.kind='smart' OR p.kind IN ('manual','imported') AND EXISTS (
                    SELECT 1 FROM playlist_item pi WHERE pi.playlist_id=p.id AND pi.track_id=@t)
                ORDER BY p.name COLLATE NOCASE,p.id
                """, r => (List: new TrackPlaylist(r.GetInt64(0), r.GetString(1)), Smart: r.GetString(2) == "smart"), ("@t", trackId));
            return rows.Where(row => !row.Smart ||
                    SmartRuleCompiler.Load(c, row.List.Id, time ?? TimeProvider.System, trackId) is { } smart &&
                    c.Scalar<bool>($"SELECT EXISTS(SELECT 1 FROM ({smart.Sql}) WHERE id=@t)", [.. smart.Parameters, ("@t", trackId)]))
                .Select(row => row.List).ToArray();
        });
    }

    /// <summary>
    /// Reads the artists of a track's recording in the order of its credit, for «К исполнителю».
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <returns>
    /// The artists, each once.
    /// </returns>
    public Task<IReadOnlyList<TrackArtist>> GetArtistsAsync(long trackId)
    {
        return database.ReadAsync(c => (IReadOnlyList<TrackArtist>)c.Query(
            """
            SELECT a.id, a.name FROM track t JOIN recording_artist ra ON ra.recording_id = t.recording_id JOIN artist a ON a.id = ra.artist_id
            WHERE t.id = @t GROUP BY a.id ORDER BY min(ra.position), a.id
            """,
            r => new TrackArtist(r.GetInt64(0), r.GetString(1)), ("@t", trackId)));
    }
}
