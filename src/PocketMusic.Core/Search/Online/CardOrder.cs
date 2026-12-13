using System.Text.RegularExpressions;

namespace PocketMusic.Core.Search.Online;

/// <summary>
/// The order of the track cards of the first portion of a search: the release audio of the artist first, then the official video,
/// then the uploads of others; inside a tier the cards that fit the query best come first, and mixes and compilations come last.
/// </summary>
public static partial class CardOrder
{
    /// <summary>
    /// The length from which a track is a mix or a compilation, whatever the others last, in milliseconds.
    /// </summary>
    public const long MixMs = 10 * 60 * 1000;

    /// <summary>
    /// How many times longer than the typical official track a track is a mix.
    /// </summary>
    public const double MixFactor = 3;

    /// <summary>
    /// Tells how well a copy fits the query: the share of the words of the query that the title, the artists or the album have.
    /// </summary>
    /// <param name="query">
    /// The searched text.
    /// </param>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// From 0 to 1; 0 when the query has no words.
    /// </returns>
    public static double Relevance(string query, NormalizedCopy copy)
    {
        var wanted = Words(query);
        if (wanted.Count == 0)
            return 0;
        var have = Words(copy.Title + " " + string.Join(' ', copy.Artists) + " " + copy.Raw.Album);
        return wanted.Count(w => have.Any(h => h.StartsWith(w, StringComparison.Ordinal))) / (double)wanted.Count;
    }

    /// <summary>
    /// Tells the tier of a copy: 2 for the release audio, 1 for the official video or the account of the artist, 0 for the rest.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// The tier.
    /// </returns>
    public static int Tier(NormalizedCopy copy) => copy.Raw.Officiality >= 1.0 ? 2 : copy.Raw.Officiality >= OfficialChannel ? 1 : 0;

    // The official channel of YouTube (0.8) and the account of the artist on SoundCloud (0.7) are one tier: above a reupload, below the
    // release audio.
    private const double OfficialChannel = 0.7;

    /// <summary>
    /// Tells whether a copy is a mix or a compilation: far longer than a track.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <param name="typicalMs">
    /// The typical length of the official tracks of the search, or <see langword="null"/> when it is not known.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a mix.
    /// </returns>
    public static bool IsMix(NormalizedCopy copy, long? typicalMs) =>
        copy.Raw.DurationMs is { } length && (length >= MixMs || typicalMs is { } typical && length >= typical * MixFactor);

    /// <summary>
    /// Gets the typical length of the official tracks: the median, when at least three are known.
    /// </summary>
    /// <param name="copies">
    /// The primary copies of the cards.
    /// </param>
    /// <returns>
    /// The length in milliseconds, or <see langword="null"/>.
    /// </returns>
    public static long? Typical(IEnumerable<NormalizedCopy> copies)
    {
        var lengths = copies.Where(c => Tier(c) == 2 && c.Raw.DurationMs is not null).Select(c => c.Raw.DurationMs!.Value).Order().ToList();
        return lengths.Count >= 3 ? lengths[lengths.Count / 2] : null;
    }

    private static List<string> Words(string text) =>
        Letters().Matches(text.ToLowerInvariant()).Select(m => m.Value).ToList();

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Letters();
}
