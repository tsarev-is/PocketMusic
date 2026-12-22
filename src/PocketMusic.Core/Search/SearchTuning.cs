namespace PocketMusic.Core.Search;

/// <summary>
/// Numbers that tune matching and ranking.
/// </summary>
public static class SearchTuning
{
    /// <summary>
    /// Weight of the query as typed.
    /// </summary>
    public const double OriginalWeight = 1.0;

    /// <summary>
    /// Weight of the transliteration key variant.
    /// </summary>
    public const double TranslitWeight = 0.8;

    /// <summary>
    /// Weight of the word-stem variant.
    /// </summary>
    public const double StemWeight = 0.7;

    /// <summary>
    /// Weight of the other-keyboard-layout variant.
    /// </summary>
    public const double LayoutWeight = 0.6;

    /// <summary>
    /// Weight of substring matches found through the trigram index.
    /// </summary>
    public const double SubstringWeight = 0.4;

    /// <summary>
    /// Weight of typo matches, multiplied by their similarity.
    /// </summary>
    public const double TypoWeight = 0.5;

    /// <summary>
    /// Score every match of the query as typed starts from; <c>bm25</c> adds to it. Matches of the other variants score their weight
    /// times this value, so a match of the original query always ranks above them.
    /// </summary>
    public const double OriginalFloor = 3.0;

    /// <summary>
    /// Base score of a substring or typo match, comparable with a title hit of <c>bm25</c>.
    /// </summary>
    public const double FallbackBase = 3.0;

    /// <summary>
    /// Bonus of a name equal to the query.
    /// </summary>
    public const double ExactBonus = 5.0;

    /// <summary>
    /// Bonus of a name that starts with the query.
    /// </summary>
    public const double PrefixBonus = 2.0;

    /// <summary>
    /// Bonus of a name that starts with a one or two character query (higher than a match in another word).
    /// </summary>
    public const double ShortPrefixBonus = 4.0;

    /// <summary>
    /// Shortest query (in characters) that uses transliteration, word stems, layout correction and substrings.
    /// </summary>
    public const int VariantMinLength = 3;

    /// <summary>
    /// Shortest query that looks for typos.
    /// </summary>
    public const int TypoMinLength = 4;

    /// <summary>
    /// Jaro-Winkler similarity at which a name counts as a typo of the query.
    /// </summary>
    public const double TypoThreshold = 0.90;

    /// <summary>
    /// Shortest word of a query that is compared with the single words of the names: shorter ones are close to too many other words.
    /// </summary>
    public const int TypoWordMinLength = 6;

    /// <summary>
    /// Length of a word that may have two typing errors instead of one.
    /// </summary>
    public const int TypoLongWord = 9;

    /// <summary>
    /// Part of the similarity of a word that a name found by it gets: a name that is close as a whole goes before.
    /// </summary>
    public const double TypoWordPart = 0.9;

    /// <summary>
    /// Most typo candidates.
    /// </summary>
    public const int TypoCandidates = 5;

    /// <summary>
    /// Artists shown in the «Исполнители» section.
    /// </summary>
    public const int ArtistSection = 3;

    /// <summary>
    /// Albums shown on the shelf.
    /// </summary>
    public const int AlbumSection = 10;

    /// <summary>
    /// Tracks shown in the «Треки» section.
    /// </summary>
    public const int TrackSection = 5;

    /// <summary>
    /// Playlists shown in the «Плейлисты» section.
    /// </summary>
    public const int PlaylistSection = 3;

    /// <summary>
    /// Folders shown in the «Папки» section.
    /// </summary>
    public const int FolderSection = 3;

    /// <summary>
    /// Tracks shown in the «В текстах» section.
    /// </summary>
    public const int LyricsSection = 3;

    /// <summary>
    /// How many words may stand between the words of a query for them to count as one place in the lyrics.
    /// </summary>
    public const int LyricsNearDistance = 10;

    /// <summary>
    /// The most matching lines of lyrics that are all read, so that their tracks are listed by name. A query that matches more lines
    /// (a common word) lists its tracks in the order of the library, which reads the index only up to the end of the page.
    /// </summary>
    public const int LyricsRankedLines = 1000;

    /// <summary>
    /// The fewest tracks whose visibility is looked up at once for a common word in the lyrics.
    /// </summary>
    public const int LyricsSmallBatch = 10;

    /// <summary>
    /// Objects of one type loaded at a time under a chip; the list goes on page by page.
    /// </summary>
    public const int ChipPage = 100;

    /// <summary>
    /// Candidates that get the exact and prefix bonuses.
    /// </summary>
    public const int BonusCandidates = 600;

    /// <summary>
    /// Delay before skeletons replace the previous results.
    /// </summary>
    public static readonly TimeSpan SkeletonDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Recent queries kept.
    /// </summary>
    public const int RecentQueries = 20;

    /// <summary>
    /// Recently opened objects kept.
    /// </summary>
    public const int RecentObjects = 10;
}
