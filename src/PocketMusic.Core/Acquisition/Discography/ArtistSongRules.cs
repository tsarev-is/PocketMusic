using System.Text.RegularExpressions;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Bandcamp;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Core.Acquisition.Discography;

/// <summary>
/// Sorts out what the sources gave for the name of an artist: which uploads are its songs, which are by somebody else, and which may be by
/// another artist of the same name.
/// </summary>
internal static partial class ArtistSongRules
{
    /// <summary>
    /// The most songs kept of each kind.
    /// </summary>
    internal const int Limit = 100;

    /// <summary>
    /// A shorter upload is a short clip or a teaser, not a song. Longer than <see cref="CardOrder.MixMs"/> it is a mix or a whole album.
    /// </summary>
    internal const long ShortestUploadMs = 60_000;

    // A channel is the artist's when nearly all it uploads is credited to the artist.
    private const int FewestUploads = 3;
    private const double OwnShare = 0.8;

    // A channel named as the artist that credits most of its uploads to others only shares the name.
    private const int ClearCredits = 5;

    // Other people's takes on a song: they name the artist of the song, not of the recording.
    private const RecordingVersion NotByTheArtist = RecordingVersion.Cover | RecordingVersion.Karaoke | RecordingVersion.Altered | RecordingVersion.Tribute |
        RecordingVersion.Lullaby | RecordingVersion.Piano | RecordingVersion.Instrumental | RecordingVersion.Acapella;

    private const int RichCatalog = 10;

    /// <summary>
    /// Tells whether the catalogs know too little of an artist, so that its other songs are worth looking for at once.
    /// </summary>
    /// <param name="catalog">
    /// The opened catalog.
    /// </param>
    /// <param name="known">
    /// The songs of the artist in the collection.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the releases hold about ten songs at most, or when none of them is what the collection has of the artist:
    /// such a catalog is often of another artist with the same name.
    /// </returns>
    internal static bool IsPoor(ArtistCatalog catalog, IReadOnlyList<KnownSong> known)
    {
        // The owner chooses the artist first: until then nothing is known about the catalog.
        if (catalog.Choices.Count > 0)
            return false;
        var songs = catalog.Releases.Sum(r => (r.Types & ReleaseTypes.Album) != 0 || r.PrimaryType == "Album" ? 8
            : (r.Types & ReleaseTypes.Single) != 0 || r.PrimaryType == "Single" ? 1 : 4);
        if (songs < RichCatalog)
            return true;
        var titles = known.SelectMany(k => new[] { k.Album, k.Title }).OfType<string>().Select(DiscographyMatching.AlbumKey).Where(k => k.Length > 0).ToHashSet(StringComparer.Ordinal);
        return titles.Count > 0 && !catalog.Releases.Any(r => titles.Contains(DiscographyMatching.AlbumKey(r.Title)));
    }

    /// <summary>
    /// Tells whether the page of the artist already offers a song: on a release of the catalog, or as a single of it.
    /// </summary>
    /// <param name="catalog">
    /// The opened catalog.
    /// </param>
    /// <param name="card">
    /// The song.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when a copy of the song names a release of the catalog, or when the song has the title of a single.
    /// </returns>
    internal static bool IsListed(ArtistCatalog catalog, TrackCard card) => card.Copies.Any(copy => catalog.Releases.Any(release =>
        DiscographyMatching.AlbumKey(release.Title) is { Length: > 0 } key &&
        (key == DiscographyMatching.AlbumKey(copy.Raw.Album) ||
            ((release.Types & ReleaseTypes.Single) != 0 || release.PrimaryType == "Single") && key == DiscographyMatching.AlbumKey(copy.Title) &&
            RecordingMatcher.VersionOf(copy.Raw.Title) == RecordingMatcher.VersionOf(release.Title))));

    /// <summary>
    /// Gets the account a copy comes from: the channel that uploaded a video, the page of the artist a song is credited to, the account of
    /// SoundCloud or the page of Bandcamp.
    /// </summary>
    /// <param name="raw">
    /// The copy.
    /// </param>
    /// <returns>
    /// <c>Source:Id</c>, or <see langword="null"/> when the source does not tell it.
    /// </returns>
    internal static string? AccountOf(RawResult raw) => (raw.ChannelId ?? raw.ArtistId) is { Length: > 0 } id ? Account(raw.Source, id) : null;

    internal static string Account(string source, string id) => source + ":" + id;

    /// <summary>
    /// Tells whether two spellings are one name: the same letters and digits, also in the other alphabet.
    /// </summary>
    internal static bool SameName(string a, string b)
    {
        var left = Key(a);
        if (left.Length == 0)
            return string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase) && a.Trim().Length > 0;
        return left == Key(b) || TranslitKey.Compute(a).Replace(" ", "", StringComparison.Ordinal) is { Length: > 0 } translit &&
            translit == TranslitKey.Compute(b).Replace(" ", "", StringComparison.Ordinal);
    }

    /// <summary>
    /// Tells whether the name of a channel is the name of the artist, without the words a channel adds: «- Topic», «Official», «VEVO».
    /// </summary>
    internal static bool IsChannelName(string? channel, IReadOnlyList<string> names)
    {
        if (string.IsNullOrWhiteSpace(channel))
            return false;
        var bare = channel;
        for (var cut = ChannelWords().Replace(bare, "").Trim(); cut.Length > 0 && cut != bare; cut = ChannelWords().Replace(bare, "").Trim())
            bare = cut;
        return names.Any(name => SameName(channel, name) || SameName(bare, name));
    }

    /// <summary>
    /// Tells whether a copy credits the artist: in its metadata, or in the «Artist - Title» and «feat.» of an upload. The name alone
    /// somewhere in a title is no credit.
    /// </summary>
    internal static bool Credits(RawResult raw, IReadOnlyList<string> names)
    {
        var credits = new List<string>();
        if (IsUpload(raw))
        {
            if (ResultNormalizer.DashCredit(raw.Title) is not var (artist, title))
                return false;
            credits.AddRange([artist, .. Guests(title), .. Guests(artist)]);
        }
        else
            credits.AddRange([.. raw.Artists, string.Join(' ', raw.Artists), .. Guests(raw.Title)]);
        return credits.SelectMany(c => Separators().Split(c).Append(c)).Any(c => c is not null && names.Any(n => SameName(c, n)));
    }

    /// <summary>
    /// Keeps the songs of the artist.
    /// </summary>
    /// <param name="artist">
    /// What is known about the artist.
    /// </param>
    /// <param name="found">
    /// What the searches by the name gave.
    /// </param>
    /// <param name="channels">
    /// The channels whose uploads were read.
    /// </param>
    /// <returns>
    /// The songs, and the songs of possible namesakes.
    /// </returns>
    internal static (IReadOnlyList<RawResult> Songs, IReadOnlyList<RawResult> Namesakes) Sort(ArtistEvidence artist, IReadOnlyList<RawResult> found,
        IReadOnlyList<ChannelListing> channels)
    {
        // The search gives the title as the uploader wrote it, a listing may give a translated one: the search goes first.
        var all = found.Concat(channels.SelectMany(c => c.Found.Concat(c.Uploads)))
            .Where(r => r.Kind == RawKind.Track && !string.IsNullOrWhiteSpace(r.Title) && r.Restriction == SourceRestriction.None && r.StreamAvailable != false)
            .DistinctBy(r => r.Ref, StringComparer.Ordinal).ToList();
        var music = all.Where(r => !IsVideo(r) || IsSongLength(r) && !NotSongs().IsMatch(r.Title)).ToList();
        var own = OwnAccounts(artist, music, channels);
        var credited = music.Where(r => IsUpload(r) && AccountOf(r) is not null && Credits(r, artist.Names))
            .GroupBy(r => AccountOf(r)!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var oneWord = TextNormalizer.Words(TextNormalizer.Normalize(artist.Names[0])).Length < 2;
        var songs = music.Select(Judge).OfType<RawResult>().ToList();
        return Separate(artist, songs);

        RawResult? Judge(RawResult raw)
        {
            if (!IsUpload(raw))
                return Credits(raw, artist.Names) ? raw : null;
            var account = AccountOf(raw);
            var byOthers = (RecordingMatcher.VersionOf(raw.Title) & NotByTheArtist) != 0;
            // The artist may cover somebody on a channel of its own name; on any other channel a cover is of whoever made it.
            if (account is not null && own.Contains(account))
                return IsCoverByOthers(raw.Title, artist.Names) || byOthers && !IsChannelName(UploaderOf(raw), artist.Names) ? null : OfOwnChannel(raw, artist.Names);
            if (byOthers || !Credits(raw, artist.Names))
                return null;
            // «Signal - Something» may be a title before the dash as well: for a name of one word a stranger has to write the credit twice.
            return !oneWord || account is not null && (artist.Accounts.Contains(account) || credited.GetValueOrDefault(account) >= 2) ? raw : null;
        }
    }

    // The channels and accounts of the artist itself: everything musical on them is its songs.
    private static HashSet<string> OwnAccounts(ArtistEvidence artist, IReadOnlyList<RawResult> music, IReadOnlyList<ChannelListing> channels)
    {
        var own = new HashSet<string>(StringComparer.Ordinal);
        var listed = channels.ToDictionary(c => Account(InnerTubeSearchParser.SourceName, c.ChannelId), StringComparer.Ordinal);
        var oneWord = TextNormalizer.Words(TextNormalizer.Normalize(artist.Names[0])).Length < 2;
        foreach (var account in music.Where(IsUpload).GroupBy(AccountOf, StringComparer.Ordinal))
        {
            if (account.Key is not { } id)
                continue;
            var listing = listed.GetValueOrDefault(id);
            // What a search found by the name says nothing about the rest of a channel: only its own list is counted.
            var uploads = listing?.Uploads.Where(IsSongLength).ToList() ?? [];
            var mine = uploads.Count(u => Credits(u, artist.Names) && !IsCoverByOthers(u.Title, artist.Names));
            if (!IsChannelName(UploaderOf(account.First()), artist.Names))
            {
                if (uploads.Count >= FewestUploads && mine >= uploads.Count * OwnShare)
                    own.Add(id);
                continue;
            }

            var dashed = uploads.Count(u => ResultNormalizer.DashCredit(u.Title) is not null);
            if (dashed >= ClearCredits && mine * 2 < dashed)
                continue;
            // A channel of YouTube named with one common word may be about anything: something has to tie it to the music of the artist.
            if (oneWord && account.First().Source == InnerTubeSearchParser.SourceName && !artist.Accounts.Contains(id) && mine < 2 &&
                !account.Any(u => artist.Known.Any(k => IsKnown(k, u)) || music.Any(m => !IsUpload(m) && Credits(m, artist.Names) && SameRecording(m, u))))
                continue;
            own.Add(id);
        }

        return own;
    }

    // An upload of the artist's own channel needs no credit, but one it credits to somebody else is not its song.
    private static RawResult? OfOwnChannel(RawResult raw, IReadOnlyList<string> names)
    {
        var official = raw with { Officiality = Math.Max(raw.Officiality, Officiality.ArtistAccount) };
        if (ResultNormalizer.DashCredit(raw.Title) is not var (artist, title))
            return official with { Artists = [names[0]] };
        if (Credits(raw, names))
            return official;
        return names.Any(n => SameName(title, n)) ? official with { Title = names[0] + " - " + artist } : null;
    }

    // Two artists may have one name. Accounts that share a recording belong together; when some of them are tied to the collection or to the
    // page the owner opened, the rest may be of a namesake. Without such a tie nothing tells them apart.
    private static (IReadOnlyList<RawResult> Songs, IReadOnlyList<RawResult> Namesakes) Separate(ArtistEvidence artist, IReadOnlyList<RawResult> songs)
    {
        var groups = songs.Select((raw, i) => (Raw: raw, Copy: ResultNormalizer.Normalize(raw), Key: PageOf(raw, artist.Names) ?? "#" + i))
            .GroupBy(s => s.Key, StringComparer.Ordinal).ToList();
        var tied = groups.Where(g => artist.Accounts.Contains(g.Key) || g.Any(s => artist.Known.Any(k => IsKnown(k, s.Raw)))).ToList();
        if (tied.Count == 0)
            return (songs.Take(Limit).ToList(), []);
        var others = groups.Except(tied).ToList();
        for (var next = 0; next < tied.Count; next++)
        {
            var same = others.Where(o => o.Any(s => tied[next].Any(t => SameRecording(s.Raw, t.Raw, s.Copy, t.Copy)))).ToList();
            tied.AddRange(same);
            others = others.Except(same).ToList();
        }

        var mine = tied.SelectMany(g => g).Select(s => s.Raw.Ref).ToHashSet(StringComparer.Ordinal);
        return (songs.Where(s => mine.Contains(s.Ref)).Take(Limit).ToList(), songs.Where(s => !mine.Contains(s.Ref)).Take(Limit).ToList());
    }

    // The account that tells one artist from a namesake. The page of a song credited to several artists is of the first of them.
    private static string? PageOf(RawResult raw, IReadOnlyList<string> names) =>
        raw.Source == InnerTubeSearchParser.SourceName && !IsUpload(raw) && !(raw.Artists.FirstOrDefault() is { } first && names.Any(n => SameName(first, n)))
            ? null : AccountOf(raw);

    private static bool SameRecording(RawResult a, RawResult b, NormalizedCopy? first = null, NormalizedCopy? second = null) =>
        (a.DurationMs is not { } x || b.DurationMs is not { } y || Math.Abs(x - y) <= RecordingClusterer.OfficialVideoToleranceMs) &&
        RecordingMatcher.TitleSimilarity((first ?? ResultNormalizer.Normalize(a)).Title, (second ?? ResultNormalizer.Normalize(b)).Title) >= RecordingClusterer.TitleThreshold;

    private static bool IsKnown(KnownSong song, RawResult raw) => song.SourceRef == raw.Ref ||
        song.DurationMs is { } wanted && raw.DurationMs is { } length && Math.Abs(wanted - length) <= RecordingClusterer.OfficialVideoToleranceMs &&
        RecordingMatcher.TitleSimilarity(song.Title, ResultNormalizer.Normalize(raw).Title) >= RecordingClusterer.TitleThreshold;

    // An upload names its uploader instead of an artist; a song has the artist in its metadata.
    private static bool IsUpload(RawResult raw) => IsVideo(raw) && !IsOfficialVideo(raw);

    private static bool IsVideo(RawResult raw) => raw.ArtistIsChannel || raw.Artists.Count == 0;

    // YouTube Music credits an official video to the page of its artist, not to the channel that uploaded it.
    private static bool IsOfficialVideo(RawResult raw) => raw is { Source: InnerTubeSearchParser.SourceName, ArtistId: not null, ChannelId: null, Artists.Count: > 0 };

    private static bool IsCoverByOthers(string title, IReadOnlyList<string> names) => CoverNames().Match(title) is { Success: true } cover &&
        !Separators().Split(cover.Groups["names"].Value).Append(cover.Groups["names"].Value).Any(c => names.Any(n => SameName(c, n)));

    private static bool IsSongLength(RawResult raw) => raw.DurationMs is >= ShortestUploadMs and < CardOrder.MixMs;

    private static string? UploaderOf(RawResult raw) => raw.Source == SoundCloudParser.SourceName ? raw.SourceArtistName : raw.Artists.FirstOrDefault();

    private static IEnumerable<string> Guests(string text) => GuestNames().Matches(text).Select(m => m.Groups["names"].Value.Trim());

    private static string Key(string text) => TextNormalizer.Normalize(text).Replace(" ", "", StringComparison.Ordinal);

    [GeneratedRegex(@"(\s+[-–—]\s+topic|[\s\-_|(\[]*(official|vevo|music|channel|band|tv|официальный|канал|музыка)[)\]]*)\s*$|^\s*(official|официальный канал)\s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChannelWords();

    // The names of a credit: «A & B», «A x B», «A feat. B», «A и B». The Cyrillic letter is typed for the Latin one.
    [GeneratedRegex(@"\s*[,;/+&×]\s*|\s+(?:feat|ft|featuring|vs|with|and|x|х|и|при уч)\.?\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Separators();

    [GeneratedRegex(@"\b(?:feat|ft|featuring|при уч|при участии)\.?\s+(?<names>[^()\[\]]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GuestNames();

    // Who made a cover: «(cover by B)», «кавер от B».
    [GeneratedRegex(@"\b(?:cover(?:ed)?\s+by|кавер\s+(?:от|в исполнении))\s+(?<names>[^()\[\]|]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CoverNames();

    // What a channel uploads besides songs.
    [GeneratedRegex(@"\b(interview|podcast|vlog|teaser|trailer|announcement|behind the scenes|making of|backstage|reaction|tutorial|livestream|full album|megamix|playlist|"
        + @"интервью|подкаст|влог|тизер|трейлер|анонс|бэкстейдж|реакция|обзор|разбор|стрим|сборник|полный альбом|весь альбом|приглашение)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NotSongs();
}
