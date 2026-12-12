namespace PocketMusic.Core.Recommendations.Taste;

/// <summary>
/// An affinity and how much evidence stands behind it.
/// </summary>
/// <param name="Value">
/// From 0 (does not like) through 0.5 (neutral) to 1 (loves).
/// </param>
/// <param name="Weight">
/// The decayed weight of the signals; 0 when the value is the prior alone.
/// </param>
public readonly record struct Affinity(double Value, double Weight)
{
    /// <summary>
    /// No signals and a neutral prior.
    /// </summary>
    public static Affinity Neutral { get; } = new(0.5, 0);
}

/// <summary>
/// Decayed positive and negative observations.
/// </summary>
internal struct TasteSum
{
    internal double Positive;
    internal double Negative;

    internal readonly double Weight => Positive + Negative;

    internal static double Decay(double ageDays, double halfLifeDays) => Math.Pow(2, -Math.Max(0, ageDays) / halfLifeDays);

    internal void Add(double reward, double weight)
    {
        if (reward >= 0)
        {
            Positive += reward * weight;
        }
        else
        {
            Negative -= reward * weight;
        }
    }

    internal void Add(in TasteSum other, double share = 1)
    {
        Positive += other.Positive * share;
        Negative += other.Negative * share;
    }

    /// <summary>
    /// The mean of the Beta distribution: the prior worth <paramref name="strength"/> observations, then the signals.
    /// </summary>
    internal readonly Affinity Mean(double prior, double strength) =>
        new((strength * prior + Positive) / (strength + Weight), Weight);
}

/// <summary>
/// The signals of one recording: those that also tell about its artist, release and styles, and those about the track alone.
/// </summary>
internal struct RecordingSums
{
    internal TasteSum Shared;
    internal TasteSum Own;
}

/// <summary>
/// What a recording belongs to.
/// </summary>
/// <param name="Artists">
/// The artists with the share of a signal that counts for each.
/// </param>
/// <param name="Releases">
/// The releases its tracks stand on.
/// </param>
/// <param name="Styles">
/// The normalised styles.
/// </param>
internal sealed record RecordingLinks(IReadOnlyList<(long Artist, double Share)> Artists, IReadOnlyList<long> Releases, IReadOnlyList<string> Styles)
{
    internal static RecordingLinks None { get; } = new([], [], []);
}

/// <summary>
/// The owner's taste at one moment: affinities of tracks, artists, releases and styles, the mood of the last days beside them, and
/// the recordings that are not put on for now. Computed on the phone from its own journal; nothing of it leaves the phone.
/// </summary>
public sealed class TasteProfile
{
    private static readonly double DayMs = TimeSpan.FromDays(1).TotalMilliseconds;

    private readonly IReadOnlyDictionary<long, RecordingLinks> _links;
    private readonly IReadOnlyDictionary<long, RecordingSums> _recordings;
    private readonly Dictionary<long, TasteSum> _artists = [];
    private readonly Dictionary<long, TasteSum> _releases = [];
    private readonly Dictionary<string, TasteSum> _styles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TasteSum> _recentStyles = new(StringComparer.Ordinal);
    private readonly Dictionary<long, TasteSum> _recentArtists = [];
    private readonly Dictionary<long, TasteSum> _recentTracks = [];

    internal TasteProfile(long nowUtc, IReadOnlyDictionary<long, RecordingSums> recordings, IReadOnlyDictionary<long, RecordingLinks> links,
        IEnumerable<TasteEvent> recent, IEnumerable<(long Artist, TasteSignalKind Kind, long AtUtc)>? artistSignals = null,
        IEnumerable<(string Style, TasteSignalKind Kind, long AtUtc)>? styleSignals = null)
    {
        NowUtc = nowUtc;
        _recordings = recordings;
        _links = links;
        foreach (var (recording, sums) in recordings)
        {
            Spread(recording, sums.Shared, _artists, _releases, _styles);
        }

        foreach (var signal in artistSignals ?? [])
        {
            AddDirect(_artists, signal.Artist, signal.Kind, signal.AtUtc);
            AddRecent(_recentArtists, signal.Artist, signal.Kind, signal.AtUtc);
        }

        foreach (var signal in styleSignals ?? [])
        {
            AddDirect(_styles, signal.Style, signal.Kind, signal.AtUtc);
            AddRecent(_recentStyles, signal.Style, signal.Kind, signal.AtUtc);
        }

        foreach (var signal in recent)
        {
            AddRecent(signal);
        }
    }

    private TasteProfile(TasteProfile known, TasteEvent signal)
    {
        NowUtc = known.NowUtc;
        _links = known._links;
        (_artists, _releases, _styles) = (new(known._artists), new(known._releases), new(known._styles, StringComparer.Ordinal));
        (_recentArtists, _recentTracks, _recentStyles) = (new(known._recentArtists), new(known._recentTracks), new(known._recentStyles, StringComparer.Ordinal));
        var recordings = new Dictionary<long, RecordingSums>(known._recordings);
        foreach (var (recording, added) in Sum([signal], NowUtc))
        {
            ref var sums = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(recordings, recording, out _);
            sums.Shared.Add(added.Shared);
            sums.Own.Add(added.Own);
            Spread(recording, added.Shared, _artists, _releases, _styles);
        }

        _recordings = recordings;
        AddRecent(signal);
    }

    /// <summary>
    /// The taste as it will be when one more thing happens.
    /// </summary>
    /// <param name="signal">
    /// What happens.
    /// </param>
    /// <returns>
    /// The other profile; this one stays.
    /// </returns>
    internal TasteProfile With(TasteEvent signal) => new(this, signal);

    private void AddRecent(TasteEvent signal)
    {
        var weight = TasteTuning.Of(signal.Kind);
        var age = (NowUtc - signal.AtUtc) / DayMs;
        if (age < 0 || age > TasteTuning.ShortWindow.TotalDays)
        {
            return;
        }

        var sum = default(TasteSum);
        sum.Add(weight.Reward, weight.Weight * signal.Factor * TasteSum.Decay(age, TasteTuning.ShortHalfLifeDays));
        Entry(_recentTracks, signal.RecordingId).Add(sum);

        // What is said about the track alone («Не сейчас», the skip of a loved track) stays with the track.
        if (!weight.Own)
        {
            Spread(signal.RecordingId, sum, _recentArtists, null, _recentStyles);
        }
    }

    /// <summary>
    /// The moment the profile describes, Unix milliseconds.
    /// </summary>
    public long NowUtc { get; }

    /// <summary>
    /// Artists with at least one signal.
    /// </summary>
    internal IEnumerable<long> Artists => _artists.Keys;

    /// <summary>
    /// What the signals of a recording itself add up to.
    /// </summary>
    /// <param name="recordingId">
    /// <c>recording.id</c>.
    /// </param>
    /// <returns>
    /// The good less the bad, and the weight of both; nothing without a signal.
    /// </returns>
    internal (double Reward, double Weight) Evidence(long recordingId)
    {
        var sums = _recordings.GetValueOrDefault(recordingId);
        return (sums.Shared.Positive + sums.Own.Positive - sums.Shared.Negative - sums.Own.Negative, sums.Shared.Weight + sums.Own.Weight);
    }

    /// <summary>
    /// The affinity of an artist.
    /// </summary>
    /// <param name="artistId">
    /// <c>artist.id</c>.
    /// </param>
    /// <returns>
    /// The affinity; neutral without signals.
    /// </returns>
    public Affinity Artist(long artistId) => _artists.GetValueOrDefault(artistId).Mean(0.5, TasteTuning.ArtistPrior);

    /// <summary>
    /// The affinity of a release: its own signals over the affinity of its artists.
    /// </summary>
    /// <param name="releaseId">
    /// <c>release.id</c>.
    /// </param>
    /// <param name="artistIds">
    /// The artists of the release.
    /// </param>
    /// <returns>
    /// The affinity.
    /// </returns>
    public Affinity Release(long releaseId, IReadOnlyList<long> artistIds) =>
        _releases.GetValueOrDefault(releaseId).Mean(Prior(artistIds), TasteTuning.TrackPrior);

    /// <summary>
    /// The affinity of a style.
    /// </summary>
    /// <param name="style">
    /// The normalised style.
    /// </param>
    /// <returns>
    /// The affinity; neutral without signals.
    /// </returns>
    public Affinity Style(string style) => _styles.GetValueOrDefault(style).Mean(0.5, TasteTuning.ArtistPrior);

    /// <summary>
    /// The affinity of a style in the last days.
    /// </summary>
    /// <param name="style">
    /// The normalised style.
    /// </param>
    /// <returns>
    /// The affinity; neutral without signals.
    /// </returns>
    public Affinity RecentStyle(string style) => _recentStyles.GetValueOrDefault(style).Mean(0.5, TasteTuning.TrackPrior);

    /// <summary>
    /// The affinity of an artist in the last days.
    /// </summary>
    /// <param name="artistId">
    /// <c>artist.id</c>.
    /// </param>
    /// <returns>
    /// The affinity; neutral without signals.
    /// </returns>
    public Affinity RecentArtist(long artistId) => _recentArtists.GetValueOrDefault(artistId).Mean(0.5, TasteTuning.TrackPrior);

    /// <summary>
    /// The affinity of a track: its own signals over the affinity of its artists.
    /// </summary>
    /// <param name="recordingId">
    /// <c>recording.id</c>.
    /// </param>
    /// <param name="artistIds">
    /// The main artists of the recording.
    /// </param>
    /// <param name="inLibrary">
    /// The track stands in the library: the owner put it there on purpose.
    /// </param>
    /// <returns>
    /// The affinity.
    /// </returns>
    public Affinity Track(long recordingId, IReadOnlyList<long> artistIds, bool inLibrary = true)
    {
        var sums = _recordings.GetValueOrDefault(recordingId);
        var total = sums.Shared;
        total.Add(sums.Own);
        var prior = Math.Min(TasteTuning.MaxPrior, Prior(artistIds) + (inLibrary ? TasteTuning.LibraryBonus : 0));
        return total.Mean(prior, TasteTuning.TrackPrior);
    }

    /// <summary>
    /// The affinity to a recording over the last days, with «Не сейчас» and the skips of loved tracks.
    /// </summary>
    /// <param name="recordingId">
    /// The recording.
    /// </param>
    /// <returns>
    /// The affinity; neutral when nothing was said about the recording lately.
    /// </returns>
    public Affinity RecentTrack(long recordingId) => _recentTracks.GetValueOrDefault(recordingId).Mean(0.5, TasteTuning.TrackPrior);

    /// <summary>
    /// Sums the signals of recordings as of one moment.
    /// </summary>
    /// <param name="signals">
    /// The signals; later ones than the moment are left out.
    /// </param>
    /// <param name="nowUtc">
    /// The moment.
    /// </param>
    /// <returns>
    /// The sums by recording.
    /// </returns>
    internal static Dictionary<long, RecordingSums> Sum(IEnumerable<TasteEvent> signals, long nowUtc)
    {
        var result = new Dictionary<long, RecordingSums>();
        foreach (var signal in signals)
        {
            var weight = TasteTuning.Of(signal.Kind);
            if (weight.ShortTermOnly || signal.AtUtc > nowUtc)
            {
                continue;
            }

            ref var sums = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(result, signal.RecordingId, out _);
            var value = weight.Weight * signal.Factor * TasteSum.Decay((nowUtc - signal.AtUtc) / DayMs, weight.HalfLifeDays);
            if (weight.Own)
            {
                sums.Own.Add(weight.Reward, value);
            }
            else
            {
                sums.Shared.Add(weight.Reward, value);
            }
        }

        return result;
    }

    private double Prior(IReadOnlyList<long> artistIds) => artistIds.Count == 0 ? 0.5 : artistIds.Average(id => Artist(id).Value);

    private void Spread(long recording, in TasteSum sum, Dictionary<long, TasteSum> artists, Dictionary<long, TasteSum>? releases, Dictionary<string, TasteSum> styles)
    {
        if (sum.Weight <= 0 || !_links.TryGetValue(recording, out var links))
        {
            return;
        }

        foreach (var (artist, share) in links.Artists)
        {
            Entry(artists, artist).Add(sum, share);
        }

        foreach (var release in releases is null ? [] : links.Releases)
        {
            Entry(releases!, release).Add(sum);
        }

        foreach (var style in links.Styles)
        {
            Entry(styles, style).Add(sum);
        }
    }

    private void AddDirect<T>(Dictionary<T, TasteSum> sums, T key, TasteSignalKind kind, long at) where T : notnull
    {
        var weight = TasteTuning.Of(kind);
        if (at <= NowUtc)
        {
            Entry(sums, key).Add(weight.Reward, weight.Weight * TasteSum.Decay((NowUtc - at) / DayMs, weight.HalfLifeDays));
        }
    }

    private void AddRecent<T>(Dictionary<T, TasteSum> sums, T key, TasteSignalKind kind, long at) where T : notnull
    {
        var weight = TasteTuning.Of(kind);
        var age = (NowUtc - at) / DayMs;
        if (age >= 0 && age <= TasteTuning.ShortWindow.TotalDays)
        {
            Entry(sums, key).Add(weight.Reward, weight.Weight * TasteSum.Decay(age, TasteTuning.ShortHalfLifeDays));
        }
    }

    private static ref TasteSum Entry<T>(Dictionary<T, TasteSum> sums, T key) where T : notnull =>
        ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(sums, key, out _);
}
