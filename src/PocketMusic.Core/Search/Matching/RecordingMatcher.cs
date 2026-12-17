using System.Text.RegularExpressions;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Search.Matching;

/// <summary>
/// The kind of version a title or a comment names.
/// </summary>
[Flags]
public enum RecordingVersion
{
    /// <summary>
    /// No mark: the original.
    /// </summary>
    Original = 0,

    /// <summary>
    /// A live recording.
    /// </summary>
    Live = 1,

    /// <summary>
    /// A remix.
    /// </summary>
    Remix = 2,

    /// <summary>
    /// A cover.
    /// </summary>
    Cover = 4,

    /// <summary>
    /// An instrumental.
    /// </summary>
    Instrumental = 8,

    /// <summary>
    /// A karaoke track.
    /// </summary>
    Karaoke = 16,

    /// <summary>
    /// Sped up, slowed, nightcore or 8D.
    /// </summary>
    Altered = 32,

    /// <summary>
    /// An acoustic version.
    /// </summary>
    Acoustic = 64,

    /// <summary>
    /// A remastered recording: a note, not a reason to refuse.
    /// </summary>
    Remaster = 128,

    /// <summary>
    /// An extended version: a note like <see cref="Remaster"/>, not a reason to refuse.
    /// </summary>
    Extended = 256,

    /// <summary>
    /// A radio edit: a note, not a reason to refuse.
    /// </summary>
    RadioEdit = 512,

    /// <summary>
    /// A tribute or sound-alike performance.
    /// </summary>
    Tribute = 1024,

    /// <summary>
    /// A lullaby arrangement.
    /// </summary>
    Lullaby = 2048,

    /// <summary>
    /// A piano arrangement.
    /// </summary>
    Piano = 4096,

    /// <summary>
    /// A vocal performance without accompaniment.
    /// </summary>
    Acapella = 8192,

    /// <summary>
    /// A demo recording.
    /// </summary>
    Demo = 16384,
}

/// <summary>
/// Version notes the search keeps as they are but the copy check tells apart: the same song, another recording or another edit of it.
/// </summary>
[Flags]
public enum VersionQualifiers
{
    /// <summary>
    /// No such note.
    /// </summary>
    None = 0,

    /// <summary>
    /// The artist recorded the song again («Taylor's Version», «Re-Recorded»).
    /// </summary>
    Rerecording = 1,

    /// <summary>
    /// A clean, censored or edited version: words are muted or replaced.
    /// </summary>
    Edited = 2,

    /// <summary>
    /// Another mix or take of the same recording session («Club Mix», «Alternate Take», «Mono»).
    /// </summary>
    AlternateMix = 4,
}

/// <summary>
/// What is looked for.
/// </summary>
/// <param name="Title">
/// The title as tagged.
/// </param>
/// <param name="Artists">
/// The artists as tagged.
/// </param>
/// <param name="DurationMs">
/// The duration of the file, or <see langword="null"/> when it is not known.
/// </param>
public sealed record MatchQuery(string Title, IReadOnlyList<string> Artists, long? DurationMs)
{
    public RecordingVersion Version { get; init; }
}

/// <summary>
/// A candidate to compare with the query.
/// </summary>
/// <typeparam name="T">
/// The item the candidate stands for.
/// </typeparam>
/// <param name="Item">
/// The item.
/// </param>
/// <param name="Title">
/// Its title.
/// </param>
/// <param name="Artists">
/// The credited artists in order.
/// </param>
/// <param name="DurationMs">
/// Its duration, or <see langword="null"/> when it is not known.
/// </param>
/// <param name="Comment">
/// The comment that tells versions apart («live», «remastered»).
/// </param>
public sealed record MatchCandidate<T>(T Item, string Title, IReadOnlyList<string> Artists, long? DurationMs, string? Comment = null)
{
    public RecordingVersion Version { get; init; }

    /// <summary>
    /// The whole credit written in other ways: as one text, or as a folder or a file names it. The best match counts.
    /// </summary>
    public IReadOnlyList<string> OtherCredits { get; init; } = [];

    /// <summary>
    /// Compares the credit, in whatever way it is written, with the wanted artists.
    /// </summary>
    internal double ArtistSimilarity(IReadOnlyList<string> wanted) =>
        OtherCredits.Select(credit => RecordingMatcher.ArtistSimilarity(wanted, [credit])).Append(RecordingMatcher.ArtistSimilarity(wanted, Artists)).Max();
}

/// <summary>
/// A candidate with its identity.
/// </summary>
/// <typeparam name="T">
/// The item.
/// </typeparam>
/// <param name="Item">
/// The item.
/// </param>
/// <param name="Identity">
/// The confidence that it is the same recording, 0 to 1.
/// </param>
/// <param name="DurationChecked">
/// Whether the duration took part: when it did not, the result is marked «длительность не проверена».
/// </param>
/// <param name="Version">
/// The version the candidate names.
/// </param>
public sealed record ScoredCandidate<T>(T Item, double Identity, bool DurationChecked, RecordingVersion Version);

/// <summary>
/// How a search ended.
/// </summary>
public enum MatchKind
{
    /// <summary>
    /// One candidate is sure enough and clear of the others.
    /// </summary>
    Accepted,

    /// <summary>
    /// Several candidates are close, or none is sure but one is: the owner chooses.
    /// </summary>
    NeedsReview,

    /// <summary>
    /// No candidate reached the threshold.
    /// </summary>
    NotFound,
}

/// <summary>
/// The decision of stage 1.
/// </summary>
/// <typeparam name="T">
/// The item.
/// </typeparam>
/// <param name="Kind">
/// How it ended.
/// </param>
/// <param name="Ranked">
/// The candidates that were not refused, the best first.
/// </param>
public sealed record MatchDecision<T>(MatchKind Kind, IReadOnlyList<ScoredCandidate<T>> Ranked);

/// <summary>
/// Stage 1 of the matching: is it the same recording.
/// <c>id = 0.40·J(title) + 0.35·J(artist) + 0.25·T(Δ)</c>, with σ = 3 s; a candidate that is a live, cover, karaoke, instrumental or
/// altered version of an original is refused. The shared code of the identification after an import and of the search for copies.
/// </summary>
public static partial class RecordingMatcher
{
    /// <summary>
    /// The identity from which a candidate is taken without the owner.
    /// </summary>
    public const double AcceptThreshold = 0.85;

    /// <summary>
    /// How far the best candidate must be ahead of the next one.
    /// </summary>
    public const double MinGap = 0.1;

    /// <summary>
    /// The width of the duration term in seconds.
    /// </summary>
    public const double SigmaSeconds = 3;

    private const RecordingVersion Refused = RecordingVersion.Live | RecordingVersion.Cover | RecordingVersion.Karaoke | RecordingVersion.Instrumental |
        RecordingVersion.Altered | RecordingVersion.Tribute | RecordingVersion.Lullaby | RecordingVersion.Piano |
        RecordingVersion.Acapella | RecordingVersion.Demo;

    /// <summary>
    /// Scores a candidate.
    /// </summary>
    /// <typeparam name="T">
    /// The item.
    /// </typeparam>
    /// <param name="query">
    /// What is looked for.
    /// </param>
    /// <param name="candidate">
    /// The candidate.
    /// </param>
    /// <returns>
    /// The score; its <see cref="ScoredCandidate{T}.Identity"/> is 0 for a refused version.
    /// </returns>
    public static ScoredCandidate<T> Score<T>(MatchQuery query, MatchCandidate<T> candidate)
    {
        var wanted = query.Version | VersionOf(query.Title);
        var found = candidate.Version | VersionOf(candidate.Title) | VersionOf(candidate.Comment);
        if (((found ^ wanted) & Refused) != 0)
        {
            return new ScoredCandidate<T>(candidate.Item, 0, false, found);
        }

        var title = Similarity(StripMarks(query.Title), StripMarks(candidate.Title));
        var artist = candidate.ArtistSimilarity(query.Artists);
        if (query.DurationMs is not { } wantedMs || candidate.DurationMs is not { } foundMs)
        {
            return new ScoredCandidate<T>(candidate.Item, (0.40 * title + 0.35 * artist) / 0.75, false, found);
        }

        var delta = Math.Abs(wantedMs - foundMs) / 1000.0 / SigmaSeconds;
        return new ScoredCandidate<T>(candidate.Item, 0.40 * title + 0.35 * artist + 0.25 * Math.Exp(-delta * delta), true, found);
    }

    /// <summary>
    /// Ranks the candidates and decides.
    /// </summary>
    /// <typeparam name="T">
    /// The item.
    /// </typeparam>
    /// <param name="query">
    /// What is looked for.
    /// </param>
    /// <param name="candidates">
    /// The candidates.
    /// </param>
    /// <returns>
    /// Accepted when the best candidate has identity 0.85 or more and is 0.1 or more ahead of the next one; needs review when the best
    /// is sure but the next is close; not found when the best is below the threshold.
    /// </returns>
    public static MatchDecision<T> Decide<T>(MatchQuery query, IEnumerable<MatchCandidate<T>> candidates)
    {
        var ranked = candidates.Select(c => Score(query, c)).Where(s => s.Identity > 0).OrderByDescending(s => s.Identity).ToList();
        if (ranked.Count == 0 || ranked[0].Identity < AcceptThreshold)
        {
            return new MatchDecision<T>(MatchKind.NotFound, ranked);
        }

        // Rounded: 0.91 against 0.81 is a gap of 0.1, not 0.0999999.
        var close = ranked.Count > 1 && WithinGap(ranked[0].Identity, ranked[1].Identity);
        return new MatchDecision<T>(close ? MatchKind.NeedsReview : MatchKind.Accepted, ranked);
    }

    internal static bool WithinGap(double best, double next) => Math.Round(best - next, 6) < MinGap;

    /// <summary>
    /// Reads the version a title or a comment names.
    /// </summary>
    /// <param name="text">
    /// The title or the comment.
    /// </param>
    /// <returns>
    /// The version flags; <see cref="RecordingVersion.Original"/> when there is no mark.
    /// </returns>
    public static RecordingVersion VersionOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return RecordingVersion.Original;
        }

        var normalized = TextNormalizer.Normalize(text);
        var version = RecordingVersion.Original;
        foreach (var (pattern, flag) in Marks)
        {
            if (pattern.IsMatch(normalized))
            {
                version |= flag;
            }
        }

        return version;
    }

    /// <summary>
    /// Reads the version notes of a title or an album that the copy check tells apart, though the search does not.
    /// </summary>
    /// <param name="text">
    /// The title or the album.
    /// </param>
    /// <returns>
    /// The notes; <see cref="VersionQualifiers.None"/> when there are none.
    /// </returns>
    public static VersionQualifiers QualifiersOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return VersionQualifiers.None;
        }

        text = PlainApostrophes(text);
        var qualifiers = VersionQualifiers.None;
        if (Rerecorded().IsMatch(text))
        {
            qualifiers |= VersionQualifiers.Rerecording;
        }

        if (EditedVersion().IsMatch(text))
        {
            qualifiers |= VersionQualifiers.Edited;
        }

        if (AlternateMix().IsMatch(text))
        {
            qualifiers |= VersionQualifiers.AlternateMix;
        }

        return qualifiers;
    }

    /// <summary>
    /// Names the mixes and takes of <see cref="VersionQualifiers.AlternateMix"/>, so that two different ones are told apart.
    /// </summary>
    /// <param name="texts">
    /// The title and the album.
    /// </param>
    /// <returns>
    /// The normalized names in alphabetical order, separated by «|», or <see langword="null"/> when there are none.
    /// </returns>
    public static string? MixesOf(params string?[] texts)
    {
        var names = texts.OfType<string>()
            .SelectMany(text => AlternateMix().Matches(text))
            .SelectMany(note => MixName().Matches(note.Value))
            .Select(match => Normalize(match.Value))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return names.Count == 0 ? null : string.Join('|', names);

        static string Normalize(string name)
        {
            var words = name.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words[0] is "alt" or "alternative")
                words[0] = "alternate";
            // «Mono Mix» and «Mono» say the same.
            return words is ["mono" or "stereo", ..] ? words[0] : string.Join(' ', words);
        }
    }

    private static string PlainApostrophes(string text) => ApostropheLike().Replace(text, "'");

    /// <summary>
    /// Compares two names: token-set Jaro-Winkler over the normal form and over the transliterated key, the better of the two.
    /// </summary>
    /// <param name="a">
    /// A name.
    /// </param>
    /// <param name="b">
    /// Another name.
    /// </param>
    /// <returns>
    /// The similarity, 0 to 1.
    /// </returns>
    public static double Similarity(string a, string b)
    {
        return Math.Max(
            JaroWinkler.Similarity(SortedTokens(TextNormalizer.Normalize(a)), SortedTokens(TextNormalizer.Normalize(b))),
            JaroWinkler.Similarity(SortedTokens(TranslitKey.Compute(a)), SortedTokens(TranslitKey.Compute(b))));
    }

    /// <summary>
    /// Compares two titles the way <see cref="Score{T}"/> does: version notes that do not change the song are ignored.
    /// </summary>
    /// <param name="a">
    /// One title.
    /// </param>
    /// <param name="b">
    /// The other title.
    /// </param>
    /// <returns>
    /// Similarity from 0 to 1.
    /// </returns>
    public static double TitleSimilarity(string a, string b) => Similarity(StripMarks(a), StripMarks(b));

    /// <summary>
    /// Compares the artists of a track with the names of a candidate the way <see cref="Score{T}"/> does.
    /// </summary>
    /// <param name="wanted">
    /// The artists of the track.
    /// </param>
    /// <param name="found">
    /// The names of the candidate.
    /// </param>
    /// <returns>
    /// Similarity of the credits, from 0 to 1.
    /// </returns>
    public static double ArtistSimilarity(IReadOnlyList<string> wanted, IReadOnlyList<string> found)
    {
        if (wanted.Count == 0 || found.Count == 0)
            return 0;
        var first = StripFeaturing(wanted[0]);
        var second = StripFeaturing(found[0]);
        var primary = Similarity(first, second);
        var jointWanted = wanted.Count > 1 || first != wanted[0];
        var jointFound = found.Count > 1 || second != found[0];
        if (!jointWanted && !jointFound)
            return primary;

        // A publisher may put all names in one field. Keep their order so a guest cannot stand for the first artist.
        static string Credit(IReadOnlyList<string> names) =>
            Featuring().Replace(string.Join(' ', names), " $1 ");

        var a = Credit(wanted);
        var b = Credit(found);
        if (TextNormalizer.Normalize(a) == TextNormalizer.Normalize(b) || TranslitKey.Compute(a) == TranslitKey.Compute(b))
            return 1;
        // One source may omit guests. When both list them, compare the whole credit as well.
        return jointWanted && jointFound ? Math.Min(primary, Similarity(a, b)) : primary;
    }

    private static string SortedTokens(string normalized)
    {
        return string.Join(' ', TextNormalizer.Words(normalized).Order(StringComparer.Ordinal));
    }

    private static string StripFeaturing(string name)
    {
        return Featuring().Replace(name, string.Empty).Trim();
    }

    /// <summary>
    /// A title without its guests and remaster notes: what the song is called (a live, remix or acoustic mark stays, it tells songs apart).
    /// </summary>
    private static string StripMarks(string title)
    {
        var text = Featuring().Replace(title, string.Empty);
        // The existing collection matcher groups clean uploads with the song. Keep that qualifier in source queries.
        return CleanEdition(CleanVersion().Replace(text, " "));
    }

    public static string CleanEdition(string text)
    {
        var clean = BracketedMarks().Replace(text, " ");
        return DashedMarks().Replace(clean, match => match.Groups["more"].Success ? " - " : "").Trim();
    }

    internal static bool PreservesQualifiers(string title, string candidate)
    {
        // A shared prefix alone can score above the acceptance threshold for a different recording.
        foreach (Match qualifier in VersionQualifier().Matches(title))
        {
            if (VersionOf(qualifier.Value) == RecordingVersion.Original &&
                !TextNormalizer.Normalize(candidate).Contains(TextNormalizer.Normalize(qualifier.Value), StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    internal const string InstrumentalMark = @"(?:instrumental|инструментал|инструментальная версия|минус)";

    private static readonly (Regex Pattern, RecordingVersion Flag)[] Marks =
    [
        (new Regex(@"\b(live|concert|unplugged|вживую|живьем|концерт(?:ный|ная|ное|е|а)?|живой звук|живое выступление)\b", RegexOptions.Compiled | RegexOptions.CultureInvariant), RecordingVersion.Live),
        (new Regex(@"\b(remix|rmx|mix by)\b|ремикс", RegexOptions.Compiled | RegexOptions.CultureInvariant), RecordingVersion.Remix),
        (new Regex(@"\b(cover|кавер)\b", RegexOptions.Compiled | RegexOptions.CultureInvariant), RecordingVersion.Cover),
        (new Regex(@"\b" + InstrumentalMark + @"\b", RegexOptions.Compiled | RegexOptions.CultureInvariant), RecordingVersion.Instrumental),
        (new Regex(@"\b(karaoke|караоке)\b", RegexOptions.Compiled | RegexOptions.CultureInvariant), RecordingVersion.Karaoke),
        (new Regex(@"\b(sped up|speed up|slowed|nightcore|8d(?: ?audio)?|reverb|tik ?tok|bass ?boosted|тик ?ток|(?:ускорен|замедлен)(?:н(?:ая|ый|ое|ые))?)\b", RegexOptions.Compiled | RegexOptions.CultureInvariant), RecordingVersion.Altered),
        (new Regex(@"\b(tribute|made famous by|in the style of|originally performed by|трибьют|в стиле)\b", RegexOptions.Compiled | RegexOptions.CultureInvariant), RecordingVersion.Tribute),
        (new Regex(@"\b(lullaby|lullabies|колыбельн(?:ая|ые|ой|ую))\b", RegexOptions.Compiled | RegexOptions.CultureInvariant), RecordingVersion.Lullaby),
        (new Regex(@"\b(piano (?:version|cover)|фортепианная версия)\b", RegexOptions.Compiled | RegexOptions.CultureInvariant), RecordingVersion.Piano),
        (new Regex(@"\b(acapella|a cappella|акапелла)\b", RegexOptions.Compiled | RegexOptions.CultureInvariant), RecordingVersion.Acapella),
        (new Regex(@"\b(demo|демо)\b", RegexOptions.Compiled | RegexOptions.CultureInvariant), RecordingVersion.Demo),
        (new Regex(@"\b(acoustic)\b|акустик|акустич", RegexOptions.Compiled | RegexOptions.CultureInvariant), RecordingVersion.Acoustic),
        (new Regex(@"\b(remaster|remastered)\b|ремастер", RegexOptions.Compiled | RegexOptions.CultureInvariant), RecordingVersion.Remaster),
        (new Regex(@"\b(extended|extended mix)\b|расширенн", RegexOptions.Compiled | RegexOptions.CultureInvariant), RecordingVersion.Extended),
        (new Regex(@"\bradio (edit|version|mix)\b|радио ?верси", RegexOptions.Compiled | RegexOptions.CultureInvariant), RecordingVersion.RadioEdit),
    ];

    [GeneratedRegex(@"\s*[\(\[]?\s*\b(?:feat|ft|featuring)\b\.?\s([^\)\]]*)[\)\]]?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Featuring();

    private const string Edition = @"(?:(?:\d{4}|\d+(?:st|nd|rd|th))\s+)?" +
        @"(?:remaster(?:ed)?|radio edit|(?:single|album) version|mono|stereo|deluxe|bonus|anniversary)\b" +
        @"(?:\s+(?:version|edition|tracks?))?(?:\s+\d{4})?";
    private const string Editions = Edition + @"(?:\s*/\s*" + Edition + @")*";

    [GeneratedRegex(@"\s*[\(\[]\s*" + Editions + @"\s*[\)\]]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BracketedMarks();

    [GeneratedRegex(@"\s+[-–]\s+" + Editions + @"(?:\s*$|(?<more>\s*[/–-]\s+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DashedMarks();

    [GeneratedRegex(@"\b(?:taylor'?s? version|re-?record(?:ed|ing)|new recording|перезапис)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Rerecorded();

    [GeneratedRegex(@"[\(\[][^\(\)\[\]]*\b(?:clean(?! bandit)|censored|edited)\b[^\(\)\[\]]*[\)\]]|\s[-–]\s(?:clean(?! bandit)|censored|edited)\b|[\(\[]\s*(?:цензур|без мата)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EditedVersion();

    private const string MixNames = @"\b(?:(?:club|dub|vocal|alternate|alternative|alt|early|rough|single|mono|stereo|\d{4})\s+mix|(?:alternate|alternative|alt)\s+(?:version|take)|take\s+\d+|mono|stereo)\b";

    [GeneratedRegex(@"[\(\[][^\(\)\[\]]*" + MixNames + @"[^\(\)\[\]]*[\)\]]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AlternateMix();

    [GeneratedRegex(MixNames, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MixName();

    [GeneratedRegex("[\u2018\u2019\u02BC\u2032\u00B4`]", RegexOptions.CultureInvariant)]
    private static partial Regex ApostropheLike();

    [GeneratedRegex(@"[\(\[]clean version[\)\]]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CleanVersion();

    [GeneratedRegex(@"[\(\[][^\(\)\[\]]*\b(?:version|edit)\b[^\(\)\[\]]*[\)\]]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionQualifier();
}
