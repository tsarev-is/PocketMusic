using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Metadata.Credits;

/// <summary>
/// What the section «Кредиты» of the sheet «О треке» shows.
/// </summary>
public enum CreditsStatus
{
    /// <summary>
    /// The recording has no MBID: «Кредитов нет: трек не сопоставлен с MusicBrainz».
    /// </summary>
    NotMatched,

    /// <summary>
    /// The recording has an MBID and its credits were never loaded: «Загрузить кредиты».
    /// </summary>
    NotLoaded,

    /// <summary>
    /// The credits are on the phone (they may be empty: «Кредитов в MusicBrainz нет»).
    /// </summary>
    Loaded,

    /// <summary>
    /// MusicBrainz is switched off and there are no credits to show: «Включить».
    /// </summary>
    Disabled,

    /// <summary>
    /// MusicBrainz did not answer «Загрузить кредиты»: «Повторить».
    /// </summary>
    Unavailable,
}

/// <summary>
/// The credits of a track as the sheet reads them.
/// </summary>
/// <param name="Status">
/// What the section shows.
/// </param>
/// <param name="Credits">
/// The credits, with <see cref="CreditsStatus.Loaded"/>.
/// </param>
/// <param name="IsStale">
/// Whether the time of the credits is up; they are shown until new ones arrive.
/// </param>
public sealed record CreditsState(CreditsStatus Status, MbRecordingCredits? Credits = null, bool IsStale = false);

/// <summary>
/// What the section «Кредиты» does: reads what is on the phone, and loads on «Загрузить кредиты».
/// </summary>
public interface ITrackCredits
{
    /// <summary>
    /// Raised when the credits of some recording were stored.
    /// </summary>
    event EventHandler? Changed;

    /// <summary>
    /// Reads the credits of a track from the phone; nothing is asked from the network.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// What the section shows.
    /// </returns>
    Task<CreditsState> GetAsync(long trackId, CancellationToken cancellationToken = default);

    /// <summary>
    /// «Загрузить кредиты»: asks MusicBrainz at once, whether the track plays or not.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// What the section shows after the request.
    /// </returns>
    Task<CreditsState> LoadAsync(long trackId, CancellationToken cancellationToken = default);

    /// <summary>
    /// «Включить»: switches MusicBrainz on.
    /// </summary>
    void EnableMusicBrainz();

    /// <summary>
    /// Finds the artists of the library the credits name, so that a touch on a name opens their page.
    /// </summary>
    /// <param name="credits">
    /// The credits.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The artist IDs; a credit whose artist the library does not have is left out.
    /// </returns>
    Task<IReadOnlyDictionary<MbRecordingCredit, long>> FindArtistsAsync(IReadOnlyCollection<MbRecordingCredit> credits, CancellationToken cancellationToken = default);
}

/// <summary>
/// The credits of recordings: kept on the phone in the cache of metadata answers, loaded through the one queue of MusicBrainz. The
/// portions of the enrichment refresh them for the tracks imported after this version; «Загрузить кредиты» loads them for any track.
/// </summary>
public sealed class TrackCredits : ITrackCredits
{
    private readonly LibraryDbWriter _writer;
    private readonly MusicBrainzClient _client;
    private readonly ExternalServices _services;
    private readonly ILogger<TrackCredits> _logger;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="writer">
    /// The writer of the library database.
    /// </param>
    /// <param name="client">
    /// The client of MusicBrainz.
    /// </param>
    /// <param name="services">
    /// The switches of the external services.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public TrackCredits(LibraryDbWriter writer, MusicBrainzClient client, ExternalServices services, ILogger<TrackCredits> logger)
    {
        _writer = writer;
        _client = client;
        _services = services;
        _logger = logger;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public async Task<CreditsState> GetAsync(long trackId, CancellationToken cancellationToken = default)
    {
        if (await MbidOfTrackAsync(trackId, cancellationToken).ConfigureAwait(false) is not { } mbid)
        {
            return new CreditsState(CreditsStatus.NotMatched);
        }

        if (await _client.GetStoredCreditsAsync(mbid, cancellationToken).ConfigureAwait(false) is { } stored)
        {
            return new CreditsState(CreditsStatus.Loaded, stored.Credits, stored.IsExpired);
        }

        return new CreditsState(_services.IsEnabled(OutboundProvider.MusicBrainz) ? CreditsStatus.NotLoaded : CreditsStatus.Disabled);
    }

    /// <inheritdoc />
    public async Task<CreditsState> LoadAsync(long trackId, CancellationToken cancellationToken = default)
    {
        if (await MbidOfTrackAsync(trackId, cancellationToken).ConfigureAwait(false) is not { } mbid)
        {
            return new CreditsState(CreditsStatus.NotMatched);
        }

        try
        {
            var credits = await RefreshAsync(mbid, OutboundIntent.TrackDetails, cancellationToken).ConfigureAwait(false);
            return new CreditsState(CreditsStatus.Loaded, credits);
        }
        catch (OutboundServiceDisabledException)
        {
            return new CreditsState(CreditsStatus.Disabled);
        }
        catch (MetadataUnavailableException exception)
        {
            _logger.LogInformation("The credits of a recording could not be loaded ({Reason}).", exception.Message);
            return new CreditsState(CreditsStatus.Unavailable);
        }
    }

    /// <inheritdoc />
    public void EnableMusicBrainz() => _services.SetEnabled(OutboundProvider.MusicBrainz, true);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<MbRecordingCredit, long>> FindArtistsAsync(IReadOnlyCollection<MbRecordingCredit> credits, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);

        // One visit to the database for the whole sheet; a person with several roles is looked up once.
        return await _writer.Database.ReadAsync(c =>
        {
            var found = new Dictionary<MbRecordingCredit, long>();
            foreach (var person in credits.GroupBy(credit => (credit.ArtistMbid, Name: NameNormalizer.Normalize(credit.Name))))
            {
                var artist = c.Scalar<long?>(
                    """
                    SELECT a.id FROM artist a
                    WHERE a.kind = 'normal' AND ((@mbid IS NOT NULL AND a.mbid = @mbid) OR a.id IN (SELECT artist_id FROM artist_spelling WHERE name_norm=@name))
                        AND EXISTS (SELECT 1 FROM recording_artist ra JOIN v_track_visible v ON v.recording_id = ra.recording_id WHERE ra.artist_id = a.id)
                    ORDER BY (a.mbid IS NOT NULL AND a.mbid = @mbid) DESC, a.id LIMIT 1
                    """,
                    ("@mbid", person.Key.ArtistMbid), ("@name", person.Key.Name));
                if (artist is { } id)
                {
                    foreach (var credit in person)
                    {
                        found[credit] = id;
                    }
                }
            }

            return found;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the MBID of the recording of a file.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The MBID, or <see langword="null"/> when the recording is not matched with MusicBrainz.
    /// </returns>
    public async Task<string?> MbidOfFileAsync(long fileId, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Scalar<string?>(
            """
            SELECT r.mbid FROM track_file tf JOIN track t ON t.id = tf.track_id JOIN recording r ON r.id = t.recording_id
            WHERE tf.file_id = @f AND r.mbid IS NOT NULL AND r.mbid <> '' ORDER BY tf.is_primary DESC, t.id LIMIT 1
            """,
            ("@f", fileId)), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Tells whether the credits of a recording are on the phone and still current.
    /// </summary>
    /// <param name="mbid">
    /// The MBID of the recording.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when nothing has to be asked.
    /// </returns>
    public async Task<bool> IsCurrentAsync(string mbid, CancellationToken cancellationToken = default)
    {
        return await _client.GetStoredCreditsAsync(mbid, cancellationToken).ConfigureAwait(false) is { IsExpired: false };
    }

    /// <summary>
    /// Asks MusicBrainz for the credits of a recording and stores them.
    /// </summary>
    /// <param name="mbid">
    /// The MBID of the recording.
    /// </param>
    /// <param name="intent">
    /// The purpose of the request.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <param name="automatic">
    /// The guard of an automatic request, asked again right before each send; such a request is not repeated after a 503 inside
    /// the queue, it gives the turn to the next one and waits for a later portion. <see langword="null"/> for the owner's request.
    /// </param>
    /// <returns>
    /// The credits.
    /// </returns>
    public async Task<MbRecordingCredits> RefreshAsync(string mbid, OutboundIntent intent, CancellationToken cancellationToken, Func<bool>? automatic = null)
    {
        var credits = await _client.LoadCreditsAsync(mbid, intent, cancellationToken, automatic).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
        return credits;
    }

    private async Task<string?> MbidOfTrackAsync(long trackId, CancellationToken cancellationToken)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Scalar<string?>(
            "SELECT r.mbid FROM track t JOIN recording r ON r.id = t.recording_id WHERE t.id = @t AND r.mbid IS NOT NULL AND r.mbid <> ''",
            ("@t", trackId)), cancellationToken).ConfigureAwait(false);
    }
}
