using System.Text.RegularExpressions;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Tags;

/// <summary>
/// Keeps what a title says of the version of a song («(Remastered 2011)», «- Live», «(X Remix)», «feat. Y») when a service names the song without it.
/// The service knows how the song is called; which version the owner has, the tags of the owner say.
/// </summary>
internal static partial class TitleQualifiers
{
    private sealed record Piece(string Text, string Inner)
    {
        public RecordingVersion Version { get; } = RecordingMatcher.VersionOf(Inner);

        public bool Guest { get; } = GuestWord().IsMatch(Inner);

        public bool Known => Guest || Version != RecordingVersion.Original || VersionWord().IsMatch(NameNormalizer.Normalize(Inner));
    }

    /// <summary>
    /// The title of a file as it is compared with the one of a service: without the number, the artist and the junk of a download, with «(Explicit)».
    /// </summary>
    /// <param name="path">
    /// The path of the file, whose name stands for a missing title.
    /// </param>
    /// <param name="tags">
    /// The tags of the file.
    /// </param>
    /// <returns>
    /// The title.
    /// </returns>
    public static string LocalTitle(string path, TagSnapshot tags)
    {
        var title = TrackDescriptor.From(path, tags).Title;
        var tidy = TagNoise.Propose(new TidyInput
        {
            Title = title, Artists = tags.Artists, Album = tags.Album, AlbumArtist = tags.AlbumArtist, TrackNumber = tags.TrackNumber, DiscNumber = tags.DiscNumber,
            FileName = Path.GetFileName(path),
        }).Full.Title ?? title;
        return TagNoise.ExplicitMark(title) is { } mark && TagNoise.ExplicitMark(tidy) is null ? $"{tidy} {mark}" : tidy;
    }

    /// <summary>
    /// Puts the version of the local title into the title a service gives.
    /// </summary>
    /// <param name="local">
    /// The title of the tags, without the junk of a download.
    /// </param>
    /// <param name="provided">
    /// The title of the service.
    /// </param>
    /// <returns>
    /// The title, and whether it keeps everything the local one says: a title that does not is only offered.
    /// </returns>
    public static (string Title, bool Sure) Merge(string local, string provided)
    {
        if (TagNoise.IsGenericTitle(local) || NameNormalizer.Normalize(local) == NameNormalizer.Normalize(provided))
        {
            return (provided, true);
        }

        var (localBase, own) = Split(local);
        var (providedBase, theirs) = Split(provided);
        var (localInline, providedInline) = (new Piece(localBase, localBase), new Piece(providedBase, providedBase));
        if (NameNormalizer.Normalize(localBase) != NameNormalizer.Normalize(providedBase))
        {
            // A version or a guest written into the name itself («Song Live at Wembley») has no place of its own: the title of the service has to say the same
            // of it in full, and «Song Live in Paris» is no name for a file that says «(Live at Wembley)».
            var said = Words(provided);
            if ((localInline.Version != RecordingVersion.Original || localInline.Guest) && Words(localBase).Any(word => !Filler().IsMatch(word) && !said.Contains(word))
                || own.Exists(piece => piece.Guest && providedInline.Guest || (piece.Version & providedInline.Version) != RecordingVersion.Original)
                    && !own.TrueForAll(piece => Words(piece.Inner).IsSubsetOf(said)))
            {
                return (provided, false);
            }
        }

        var kept = new List<string>();
        var free = theirs.ToList();
        var replaced = new Dictionary<Piece, string>();
        foreach (var piece in own)
        {
            if (free.Find(other => SameMeaning(piece, other)) is { } same)
            {
                free.Remove(same);
                replaced[same] = piece.Text;
            }
            else if (NameNormalizer.Normalize(piece.Inner) is { Length: > 0 } inner
                && $" {NameNormalizer.Normalize(providedBase)} ".Contains($" {inner} ", StringComparison.Ordinal)
                && !$" {NameNormalizer.Normalize(localBase)} ".Contains($" {inner} ", StringComparison.Ordinal))
            {
                // The service has it inside the name of the song. «Live and Let Die (Live)» says it twice, and the second is the version.
            }
            else if (!piece.Known || free.Exists(other => other.Known && other.Guest == piece.Guest))
            {
                // Words nobody can judge, or another version or another guest than the local one: the owner knows what this file is.
                return (provided, false);
            }
            else
            {
                kept.Add(piece.Text);
            }
        }

        // A version or a number inside the name itself («Song Live», «Song 2») has no place of its own to be kept in.
        var missing = RecordingMatcher.VersionOf(localBase) & ~RecordingMatcher.VersionOf(provided);
        if (missing != RecordingVersion.Original || Numbers(localBase).Except(Numbers(provided)).Any())
        {
            return (provided, false);
        }

        var title = providedBase + string.Concat(theirs.Select(piece => replaced.GetValueOrDefault(piece, piece.Text))) + string.Concat(kept);
        return (title, true);
    }

    // The name of the song and what follows it: brackets, notes after a dash, guests.
    private static (string Base, List<Piece> Pieces) Split(string title)
    {
        var pieces = new List<Piece>();
        var rest = title.Trim();
        while (true)
        {
            var match = LastBrackets().Match(rest);
            if (!match.Success)
            {
                match = LastDash().Match(rest);
                if (match.Success && !new Piece(match.Value, match.Groups["inner"].Value).Known)
                {
                    match = Match.Empty;
                }
            }

            if (!match.Success)
            {
                match = LastGuest().Match(rest);
            }

            if (!match.Success || match.Index == 0)
            {
                return (rest, pieces);
            }

            pieces.Insert(0, new Piece(match.Value, match.Groups["inner"].Value.Trim()));
            rest = rest[..match.Index].TrimEnd();
        }
    }

    // «2011 Remaster» and «Remastered 2011» are one; «Live at Wembley» and «Live in Paris», «2011» and «2018» are not.
    private static bool SameMeaning(Piece local, Piece provided)
    {
        if (NameNormalizer.Normalize(local.Inner) == NameNormalizer.Normalize(provided.Inner))
        {
            return true;
        }

        if (!local.Known || !provided.Known || local.Guest != provided.Guest || local.Version != provided.Version)
        {
            return false;
        }

        var words = Words(local.Inner);
        return local.Version == RecordingVersion.Original && !local.Guest
            ? words.SetEquals(Words(provided.Inner))
            : words.Where(word => !Filler().IsMatch(word)).ToHashSet().SetEquals(Words(provided.Inner).Where(word => !Filler().IsMatch(word)));
    }

    private static HashSet<string> Words(string text) => [.. TextNormalizer.Words(TextNormalizer.Normalize(text))];

    private static IEnumerable<string> Numbers(string text) => Number().Matches(text).Select(match => match.Value.TrimStart('0'));

    [GeneratedRegex(@"\s*[\(\[\{](?<inner>[^\(\)\[\]\{\}]*)[\)\]\}]\s*$")]
    private static partial Regex LastBrackets();

    [GeneratedRegex(@"\s+[-–—]\s+(?<inner>(?:(?!\s[-–—]\s).)+)$")]
    private static partial Regex LastDash();

    [GeneratedRegex(@"\s+(?<inner>(?:feat|ft|featuring|при уч|при участии)\b\.?\s.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LastGuest();

    [GeneratedRegex(@"\b(?:feat|ft|featuring|with|при уч|при участии|prod)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GuestWord();

    [GeneratedRegex(
        @"\b(?:mix|edit|version|ver|mono|stereo|reprise|sessions?|bonus|takes?|part|pt|interlude|intro|outro|dub|explicit|clean|uncensored|censored|uncut|deluxe|"
        + @"anniversary|alternat(?:e|ive)|rehearsal|rework|bootleg|vip|flip|medley|cut|edition|unplugged|single|original|outtake|orchestral|acoustic|"
        + @"версия|микс|часть|сессия|издание|оригинал)\b|\b(?:19|20)[0-9]{2}\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionWord();

    // The words that only lead to what tells one version from another.
    [GeneratedRegex(@"^(?:the|a|an|at|in|from|on|of|version|ver|edition|live|remaster|remastered|remix|rmx|feat|ft|featuring|with|and|digital|digitally|версия|из|в|на)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Filler();

    [GeneratedRegex("[0-9]+")]
    private static partial Regex Number();
}
