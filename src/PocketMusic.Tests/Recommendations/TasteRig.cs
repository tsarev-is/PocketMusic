using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Settings;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// A library of synthetic artists, tracks and listens with the recommendation services over it.
/// </summary>
internal sealed class TasteRig : IAsyncDisposable
{
    private readonly Dictionary<string, long> _artists = new(StringComparer.Ordinal);
    private int _session;

    private TasteRig(TempLibrary library)
    {
        Library = library;
        Settings = new SettingsStore(library.Writer, library.Time, NullLogger<SettingsStore>.Instance);
        Services = new ExternalServices(new HookedSettings(), library.Writer);
        Events = new PlayEventRepository(library.Writer);
        Affinities = new AffinityStore(library.Writer, library.Time, NullLogger<AffinityStore>.Instance);
        Graph = new ArtistGraphStore(library.Writer, Services, library.Time);
        Reactions = new TasteReactions(library.Writer, library.Time);
        Session = new ExcludedSession(library.Time);
        Exposures = new ExposureLog(library.Writer, library.Time, Session);
        Recommender = new RecommendationService(library.Writer, Affinities, Graph, Settings, library.Time, NullLogger<RecommendationService>.Instance);
        Metrics = new RecommendationMetrics(library.Writer, Recommender, library.Time, NullLogger<RecommendationMetrics>.Instance);
    }

    public TempLibrary Library { get; }

    public SettingsStore Settings { get; }

    public ExternalServices Services { get; }

    public PlayEventRepository Events { get; }

    public AffinityStore Affinities { get; }

    public ArtistGraphStore Graph { get; }

    public TasteReactions Reactions { get; }

    public ExcludedSession Session { get; }

    public ExposureLog Exposures { get; }

    public RecommendationService Recommender { get; }

    public RecommendationMetrics Metrics { get; }

    public DateTimeOffset Now => Library.Time.GetUtcNow();

    public static async Task<TasteRig> CreateAsync() => new(await TempLibrary.CreateAsync());

    /// <summary>
    /// Adds an artist of the collection.
    /// </summary>
    public async Task<long> ArtistAsync(string name, string? mbid = null)
    {
        if (!_artists.TryGetValue(name, out var id))
        {
            _artists[name] = id = await Library.Writer.ExecuteAsync(c => c.Insert(
                "INSERT INTO artist (mbid, name, name_norm, sort_name) VALUES (@mbid, @name, @norm, @name)",
                ("@mbid", mbid), ("@name", name), ("@norm", TextNormalizer.Normalize(name))));
        }

        return id;
    }

    /// <summary>
    /// Adds a track with a published file.
    /// </summary>
    public async Task<long> TrackAsync(string title, string artist, string[]? styles = null, string version = "original", int? year = null, long? release = null,
        long durationMs = 200_000, long? recording = null, string? guest = null)
    {
        var artistId = await ArtistAsync(artist);
        var guestId = guest is null ? (long?)null : await ArtistAsync(guest);
        return await Library.Writer.ExecuteAsync(c =>
        {
            if (recording is null)
            {
                recording = c.Insert("INSERT INTO recording (title, duration_ms, version) VALUES (@title, @duration, @version)",
                    ("@title", title), ("@duration", durationMs), ("@version", version));
                c.Execute("INSERT INTO recording_artist (recording_id, artist_id) VALUES (@r, @a)", ("@r", recording), ("@a", artistId));
                if (guestId is { } feat)
                {
                    c.Execute("INSERT INTO recording_artist (recording_id, artist_id, role, position) VALUES (@r, @a, 'feat', 1)", ("@r", recording), ("@a", feat));
                }
            }

            var track = c.Insert("INSERT INTO track (recording_id, release_id, title_norm, added_at) VALUES (@r, @release, @norm, 1)",
                ("@r", recording), ("@release", release), ("@norm", TextNormalizer.Normalize(title)));
            var file = c.Insert(
                "INSERT INTO file (path, size, mtime, container, codec, duration_ms, tags_read_at, fact_year) VALUES (@path, 1, 1, 'mp3', 'mp3', @duration, 1, @year)",
                ("@path", "/x/" + track.ToString(CultureInfo.InvariantCulture) + ".mp3"), ("@duration", durationMs), ("@year", year));
            c.Execute("INSERT INTO track_file (track_id, file_id, is_primary) VALUES (@t, @f, 1)", ("@t", track), ("@f", file));
            foreach (var style in styles ?? [])
            {
                c.Execute("INSERT INTO track_genre (track_id, genre) VALUES (@t, @g)", ("@t", track), ("@g", style));
            }

            return track;
        });
    }

    /// <summary>
    /// Adds a release of an artist.
    /// </summary>
    public async Task<long> ReleaseAsync(string title, string artist, string? label = null, bool compilation = false)
    {
        var id = await ArtistAsync(artist);
        return await Library.Writer.ExecuteAsync(c =>
        {
            if (compilation)
            {
                id = c.Scalar<long?>("SELECT id FROM artist WHERE kind = 'various'")
                    ?? c.Insert("INSERT INTO artist (name, name_norm, sort_name, kind) VALUES ('Разные исполнители', 'разные исполнители', 'Разные исполнители', 'various')");
            }

            return c.Insert("INSERT INTO release (title, title_norm, album_artist_id, created_at, label) VALUES (@title, @norm, @artist, 1, @label)",
                ("@title", title), ("@norm", TextNormalizer.Normalize(title)), ("@artist", id), ("@label", label));
        });
    }

    /// <summary>
    /// Records a listen the way the journal does: opened at its start, closed at its end.
    /// </summary>
    public async Task<long> ListenAsync(long track, double share = 1, PlayEndReason reason = PlayEndReason.Completed, TimeSpan? ago = null, bool automatic = false,
        string surface = "tracks", string? surfaceId = null, string? session = null, SignalIgnoreReason? ignore = null, long? exposure = null, bool excluded = false,
        EventRoute route = EventRoute.Speaker)
    {
        var ended = (Now - (ago ?? TimeSpan.Zero)).ToUnixTimeMilliseconds();
        var recording = Recording(track);
        var duration = Library.Read(c => c.Scalar<long>("SELECT duration_ms FROM recording WHERE id = @id", ("@id", recording)));
        var played = (long)(duration * share);
        var started = ended - played;
        var id = await Events.InsertOpenAsync(new NewPlayEvent(track, recording, session ?? "s" + ++_session, started, 0, duration, 0, surface, surfaceId,
            automatic ? "auto" : "user", route, null, null, exposure, excluded));
        await Events.CloseAsync(id, ended, played, played, reason, ignore, excluded: excluded);
        return id;
    }

    /// <summary>
    /// An early skip at a second of the track.
    /// </summary>
    public Task<long> SkipAsync(long track, double second = 12, TimeSpan? ago = null, bool automatic = true, string surface = RecommendationSurfaces.MyRadio,
        string? session = null, long? exposure = null) =>
        ListenAsync(track, second / 200, PlayEndReason.SkipNext, ago, automatic, surface, session: session, exposure: exposure);

    /// <summary>
    /// Puts a ♥ on a track.
    /// </summary>
    public async Task LikeAsync(long track, TimeSpan? ago = null) =>
        await new FeedbackRepository(Library.Writer).InsertAsync(FeedbackTargetType.Recording, Recording(track), FeedbackKind.Like,
            (Now - (ago ?? TimeSpan.Zero)).ToUnixTimeMilliseconds(), "test", track);

    /// <summary>
    /// Adds a list of the owner, or one the app made.
    /// </summary>
    public Task<long> PlaylistAsync(string name, long[] tracks, string kind = "manual", string? source = null) => Library.Writer.ExecuteAsync(c =>
    {
        var now = Now.ToUnixTimeMilliseconds();
        var id = c.Insert("INSERT INTO playlist (name, name_norm, kind, created_at, modified_at, source) VALUES (@name, @name, @kind, @now, @now, @source)",
            ("@name", name), ("@kind", kind), ("@now", now), ("@source", source));
        for (var i = 0; i < tracks.Length; i++)
        {
            c.Execute("INSERT INTO playlist_item (playlist_id, pos, track_id, added_at) VALUES (@id, @pos, @track, @now)",
                ("@id", id), ("@pos", i), ("@track", tracks[i]), ("@now", now));
        }

        return id;
    });

    public long Recording(long track) => Library.Read(c => c.Scalar<long>("SELECT recording_id FROM track WHERE id = @id", ("@id", track)));

    public string? Outcome(long listen) => Library.Read(c => c.Scalar<string>("SELECT outcome FROM play_event WHERE id = @id", ("@id", listen)));

    public double Factor(long listen) => Library.Read(c => c.Scalar<double>("SELECT signal_factor FROM play_event WHERE id = @id", ("@id", listen)));

    /// <summary>
    /// The affinity of a track now.
    /// </summary>
    public async Task<double> OfAsync(long track)
    {
        var profile = await Affinities.LoadAsync();
        var recording = Recording(track);
        return profile.Track(recording, Library.Read(c => AffinityStore.MainArtists(AffinityStore.ReadLinks(c), recording))).Value;
    }

    public async Task<double> OfArtistAsync(string artist) => (await Affinities.LoadAsync()).Artist(_artists[artist]).Value;

    public async Task<double> OfStyleAsync(string style) => (await Affinities.LoadAsync()).Style(TextNormalizer.Normalize(style)).Value;

    /// <summary>
    /// Asks for a radio and returns its tracks.
    /// </summary>
    public async Task<long[]> RadioAsync(int count = 50) => (await AskAsync(count)).Tracks.Select(t => t.Track.TrackId).ToArray();

    public Task<RecommendationResult> AskAsync(int count = 50, string surface = RecommendationSurfaces.MyRadio) =>
        Recommender.RecommendAsync(new RecommendationRequest(surface, count));

    public async ValueTask DisposeAsync()
    {
        Session.Dispose();
        await Library.DisposeAsync();
    }
}
