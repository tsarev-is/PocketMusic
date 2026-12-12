using System.Globalization;
using PocketMusic.Core.Playback;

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
/// The track, artist, release or playlist; 0 for the taste.
/// </param>
public sealed record RadioSeed(RadioSeedKind Kind, long Id = 0)
{
    /// <summary>
    /// «Моё радио».
    /// </summary>
    public static RadioSeed MyRadio { get; } = new(RadioSeedKind.Taste);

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
    public QueueSource ToSource(string title) => new(Surface, Kind == RadioSeedKind.Taste ? null : Code, title);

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
        if (source?.Type == RecommendationSurfaces.MyRadio)
        {
            return MyRadio;
        }

        return source?.Type == RecommendationSurfaces.Radio && source.Id?.Split(':') is [var kind, var id] && Enum.TryParse<RadioSeedKind>(kind, true, out var parsed) &&
            parsed != RadioSeedKind.Taste && long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? new RadioSeed(parsed, number) : null;
    }

    private string Code => Kind.ToString().ToLowerInvariant() + ":" + Id.ToString(CultureInfo.InvariantCulture);
}
