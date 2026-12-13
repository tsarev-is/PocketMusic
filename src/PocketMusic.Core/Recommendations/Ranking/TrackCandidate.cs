using PocketMusic.Core.Recommendations.Control;

namespace PocketMusic.Core.Recommendations.Ranking;

/// <summary>
/// A track that may be recommended, with everything the filters and the ranking need. Its popularity is deliberately not part of it.
/// </summary>
/// <param name="TrackId">
/// <c>track.id</c>.
/// </param>
/// <param name="RecordingId">
/// <c>recording.id</c>.
/// </param>
/// <param name="ArtistIds">
/// The main artists, first the one the track stands under.
/// </param>
public sealed record TrackCandidate(long TrackId, long RecordingId, IReadOnlyList<long> ArtistIds)
{
    /// <summary>
    /// The normalised title.
    /// </summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>
    /// The title as the library shows it.
    /// </summary>
    public string DisplayTitle { get; init; } = string.Empty;

    /// <summary>
    /// Guests and remixers.
    /// </summary>
    public IReadOnlyList<long> GuestIds { get; init; } = [];

    /// <summary>
    /// The album.
    /// </summary>
    public long? ReleaseId { get; init; }

    /// <summary>
    /// The album is a compilation of different artists.
    /// </summary>
    public bool OnCompilation { get; init; }

    /// <summary>
    /// The normalised styles.
    /// </summary>
    public IReadOnlyList<string> Styles { get; init; } = [];

    /// <summary>
    /// <c>recording.version</c>.
    /// </summary>
    public string Version { get; init; } = "unknown";

    /// <summary>
    /// The length, 0 when unknown.
    /// </summary>
    public long DurationMs { get; init; }

    /// <summary>
    /// The year of the release, if known.
    /// </summary>
    public int? Year { get; init; }

    /// <summary>
    /// The language its names tell.
    /// </summary>
    public TrackLanguage Language { get; init; }

    /// <summary>
    /// The owner heard more than half of it, or four minutes.
    /// </summary>
    public bool Heard { get; init; }

    /// <summary>
    /// When it last started, Unix milliseconds.
    /// </summary>
    public long? LastStartedUtc { get; init; }

    /// <summary>
    /// Until when it is not offered («Не сейчас», an early skip of a loved track), Unix milliseconds.
    /// </summary>
    public long? HeldUntilUtc { get; init; }

    /// <summary>
    /// How tired of it the owner is: the sum of exp(-Δt/2 days) over the listens.
    /// </summary>
    public double Fatigue { get; init; }

    /// <summary>
    /// Where the candidate came from (<c>exposure.candidate_source</c>).
    /// </summary>
    public string Source { get; init; } = "library";

    /// <summary>
    /// The track is outside the collection and plays by a stream (<see cref="NetworkTracks.NetworkTrackIds"/>).
    /// </summary>
    public bool Network { get; init; }

    /// <summary>
    /// The stable ID of a track outside the collection.
    /// </summary>
    internal string? NetworkId { get; init; }

    /// <summary>
    /// The owner has hardly listened to its main artists (<see cref="Taste.TasteTuning.KnownArtistPlays"/>).
    /// </summary>
    public bool LittleKnown { get; init; }

    /// <summary>
    /// The track belongs to the share of the new: the owner has not heard it or hardly knows its artist, or it is outside the collection.
    /// </summary>
    internal bool IsNew => Network || !Heard || LittleKnown;

    /// <summary>
    /// How it sounds, or <see langword="null"/> when it was not analysed.
    /// </summary>
    internal Facets.SoundTraits? Sound { get; init; }
}

/// <summary>
/// What the owner never wants to be offered.
/// </summary>
/// <param name="Recordings">
/// The recordings.
/// </param>
/// <param name="Artists">
/// The artists.
/// </param>
/// <param name="Styles">
/// The normalised styles.
/// </param>
public sealed record NeverList(IReadOnlySet<long> Recordings, IReadOnlySet<long> Artists, IReadOnlySet<string> Styles)
{
    /// <summary>
    /// Nothing is excluded.
    /// </summary>
    public static NeverList Empty { get; } = new(new HashSet<long>(), new HashSet<long>(), new HashSet<string>());
}

/// <summary>
/// The hard filters before the ranking. Hidden tracks, tracks in the trash and tracks without a file are never loaded as candidates.
/// </summary>
internal static class RecommendationFilter
{
    private const long SameLengthMs = 3_000;

    internal static List<TrackCandidate> Apply(IReadOnlyCollection<TrackCandidate> pool, NeverList never, RecommendationPreferences preferences, long nowUtc,
        out bool onlyCooldown, IReadOnlySet<long>? among = null, IReadOnlySet<long>? except = null)
    {
        // Copies are recognised in the whole library: a track rests, or is already in the queue, also when its other edition is outside
        // of what is asked for.
        Copies resting = new(), taken = new();
        foreach (var track in pool)
        {
            if (Rests(track, nowUtc))
            {
                resting.Add(track);
            }

            if (except?.Contains(track.TrackId) == true || never.Recordings.Contains(track.RecordingId))
            {
                taken.Add(track);
            }
        }

        var allowed = new List<TrackCandidate>();
        var rested = false;
        foreach (var track in pool)
        {
            if (among?.Contains(track.TrackId) == false || taken.Contains(track) || track.ArtistIds.Concat(track.GuestIds).Any(never.Artists.Contains) ||
                track.Styles.Any(never.Styles.Contains) || preferences.ExcludedVersions.Contains(track.Version) ||
                preferences.Languages.Count > 0 && track.Language != TrackLanguage.Unknown && !preferences.Languages.Contains(track.Language) ||
                track.Year is { } year && (year < preferences.YearFrom || year > preferences.YearTo) || !FitsVoice(track, preferences.Voice))
            {
                continue;
            }

            if (resting.Contains(track))
            {
                rested = true;
                continue;
            }

            allowed.Add(track);
        }

        onlyCooldown = allowed.Count == 0 && rested;
        return WithoutCopies(allowed);
    }

    // A track that was not analysed stays: nobody knows whether it has a voice.
    private static bool FitsVoice(TrackCandidate track, VoiceFilter filter) => filter == VoiceFilter.Any || track.Sound?.Voice is not { } voice ||
        voice >= 0.5 == (filter == VoiceFilter.Vocal);

    private static bool Rests(TrackCandidate track, long nowUtc) =>
        track.LastStartedUtc is { } last && nowUtc - last < (long)Taste.TasteTuning.Cooldown.TotalMilliseconds || track.HeldUntilUtc > nowUtc;

    // One recording stands in the library as often as it has editions. The file of the collection wins over a stream, the studio
    // album over a compilation, then the older track.
    private static List<TrackCandidate> WithoutCopies(List<TrackCandidate> tracks)
    {
        var seen = new Copies();
        return tracks.OrderBy(t => t.Network).ThenBy(t => t.OnCompilation).ThenBy(t => t.TrackId).Where(seen.Add).OrderBy(t => t.TrackId).ToList();
    }

    private sealed class Copies
    {
        private readonly HashSet<long> _recordings = [];
        private readonly Dictionary<(long Artist, string Title, string Version), List<long>> _names = [];

        internal bool Contains(TrackCandidate track) => _recordings.Contains(track.RecordingId) ||
            Key(track) is { } key && _names.TryGetValue(key, out var lengths) &&
            lengths.Any(length => length > 0 && track.DurationMs > 0 && Math.Abs(length - track.DurationMs) <= SameLengthMs);

        internal bool Add(TrackCandidate track)
        {
            if (Contains(track))
            {
                return false;
            }

            _recordings.Add(track.RecordingId);
            if (Key(track) is { } key)
            {
                if (!_names.TryGetValue(key, out var lengths))
                {
                    _names[key] = lengths = [];
                }

                lengths.Add(track.DurationMs);
            }

            return true;
        }

        private static (long, string, string)? Key(TrackCandidate track) => track.Title.Length == 0 || track.ArtistIds.Count == 0 ? null
            : (track.ArtistIds[0], track.Title, track.Version is "original" or "remaster" ? "unknown" : track.Version);
    }
}
