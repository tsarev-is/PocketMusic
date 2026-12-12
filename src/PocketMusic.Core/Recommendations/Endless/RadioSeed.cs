using System.Globalization;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations.Facets;

namespace PocketMusic.Core.Recommendations.Endless;

/// <summary>
/// What a radio starts from.
/// </summary>
public enum RadioSeedKind
{
    /// <summary>
    /// «Моё радио»: the taste.
    /// </summary>
    Taste,

    /// <summary>
    /// «Радио по треку».
    /// </summary>
    Track,

    /// <summary>
    /// An artist.
    /// </summary>
    Artist,

    /// <summary>
    /// An album.
    /// </summary>
    Album,

    /// <summary>
    /// A playlist.
    /// </summary>
    Playlist,
}

/// <summary>
/// The seed of a radio. It is written into the source of the queue, so a radio goes on after the process was unloaded.
/// </summary>
/// <param name="Kind">
/// What it is.
/// </param>
/// <param name="Id">
/// The track, artist, release or playlist. For the taste the number of a <see cref="RadioMood"/>, 0 for all of it.
/// </param>
public sealed record RadioSeed(RadioSeedKind Kind, long Id = 0)
{
    /// <summary>
    /// «Моё радио».
    /// </summary>
    public static RadioSeed MyRadio { get; } = new(RadioSeedKind.Taste);

    /// <summary>
    /// «Моё радио» of one mood.
    /// </summary>
    /// <param name="mood">
    /// The mood.
    /// </param>
    /// <returns>
    /// The seed.
    /// </returns>
    public static RadioSeed Of(RadioMood mood) => new(RadioSeedKind.Taste, (long)mood);

    /// <summary>
    /// The mood the tracks of «Моё радио» have to fit, or <see langword="null"/> for any.
    /// </summary>
    public RadioMood? Mood => Kind == RadioSeedKind.Taste && Enum.IsDefined((RadioMood)Id) ? (RadioMood)Id : null;

    /// <summary>
    /// The surface its tracks are recorded under.
    /// </summary>
    public string Surface => Kind == RadioSeedKind.Taste ? RecommendationSurfaces.MyRadio : RecommendationSurfaces.Radio;

    /// <summary>
    /// The source of the queue it plays in.
    /// </summary>
    /// <param name="title">
    /// The name shown in «Играет из».
    /// </param>
    /// <returns>
    /// The source.
    /// </returns>
    public QueueSource ToSource(string title) => new(Surface, Kind == RadioSeedKind.Taste && Id == 0 ? null : Code, title);

    /// <summary>
    /// Reads the seed back from the source of a queue.
    /// </summary>
    /// <param name="source">
    /// The source.
    /// </param>
    /// <returns>
    /// The seed, or <see langword="null"/> when the queue is no radio.
    /// </returns>
    public static RadioSeed? Of(QueueSource? source)
    {
        var mine = source?.Type == RecommendationSurfaces.MyRadio;
        var seed = (mine || source?.Type == RecommendationSurfaces.Radio) && source!.Id?.Split(':') is [var kind, var id] && Enum.TryParse<RadioSeedKind>(kind, true, out var parsed) &&
            long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? new RadioSeed(parsed, number) : null;

        // A mood this version does not know is the whole radio.
        return mine ? seed?.Mood is null ? MyRadio : seed : seed is { Kind: not RadioSeedKind.Taste } ? seed : null;
    }

    private string Code => Kind.ToString().ToLowerInvariant() + ":" + Id.ToString(CultureInfo.InvariantCulture);
}
