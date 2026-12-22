using System.Globalization;
using System.Text.RegularExpressions;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Sources.SoundCloud;

/// <summary>
/// The officiality of a SoundCloud copy: the account of the artist (0.7) when SoundCloud
/// verified the account or its name is the artist of the recording, by aliases and by the transliteration key; a reupload (0.2) otherwise.
/// </summary>
public static class SoundCloudOfficiality
{
    /// <summary>
    /// The officiality of the account of the artist.
    /// </summary>
    public const double ArtistAccount = 0.7;

    /// <summary>
    /// The officiality of a reupload.
    /// </summary>
    public const double Reupload = 0.2;

    /// <summary>
    /// Tells the officiality of a copy.
    /// </summary>
    /// <param name="account">
    /// The account that uploaded it.
    /// </param>
    /// <param name="artists">
    /// The artists of the recording the copy is of, and their aliases; empty when only the account names the artist.
    /// </param>
    /// <returns>
    /// 0.7 or 0.2.
    /// </returns>
    public static double Of(SoundCloudUser? account, IEnumerable<string> artists)
    {
        if (account is null)
            return Reupload;
        if (account.Verified)
            return ArtistAccount;
        var wanted = artists.SelectMany(Keys).Where(k => k.Length > 0).ToHashSet(StringComparer.Ordinal);
        return account.Names.SelectMany(Keys).Any(wanted.Contains) ? ArtistAccount : Reupload;
    }

    /// <summary>
    /// The label of the officiality kept in the provenance: <c>artist_account</c> or <c>reupload</c>.
    /// </summary>
    /// <param name="officiality">
    /// The officiality.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string Label(double officiality) => officiality >= ArtistAccount ? "artist_account" : "reupload";

    private static IEnumerable<string> Keys(string name)
    {
        yield return NameNormalizer.Normalize(name);
        yield return TranslitKey.Compute(name);
    }
}

/// <summary>
/// Turns the items of SoundCloud into results of the search.
/// </summary>
public static partial class SoundCloudResults
{
    /// <summary>
    /// The result of a track.
    /// </summary>
    /// <param name="track">
    /// The track.
    /// </param>
    /// <param name="aliases">
    /// More names of the artist of the recording, when they are known.
    /// </param>
    /// <returns>
    /// The result.
    /// </returns>
    public static RawResult Track(SoundCloudTrack track, IEnumerable<string>? aliases = null)
    {
        var named = NamedArtists(track);
        var officiality = SoundCloudOfficiality.Of(track.User, named.Concat(aliases ?? []));
        var stream = track.BestStream;
        var restriction = track.Restriction;
        return new RawResult(RawKind.Track, SoundCloudParser.SourceName, Id(track.Id), track.Title,
            track.PublisherArtist is { } artist ? [artist] : track.User is { } user ? [user.Username] : [],
            track.PublisherAlbum, track.DurationMs, officiality)
        {
            ArtistId = track.User is { } owner ? Id(owner.Id) : null,
            SourceArtistName = track.User?.Username,
            ArtistIsChannel = track.PublisherArtist is null,
            Popularity = track.Plays,
            Year = track.Year,
            Format = restriction == SourceRestriction.None ? stream?.Format : null,
            ThumbnailUrl = Picture(track.ArtworkUrl ?? track.User?.AvatarUrl),
            PageUrl = track.PermalinkUrl,
            Restriction = restriction == SourceRestriction.None && stream is null ? SourceRestriction.SubscriptionOnly : restriction,
            OriginalOnSite = track.OriginalOnSite,
        };
    }

    /// <summary>
    /// The artists a track names apart from its account: the artist the label told, or «Artist» of «Artist - Title».
    /// </summary>
    /// <param name="track">
    /// The track.
    /// </param>
    /// <returns>
    /// The artists; empty when only the account names the artist.
    /// </returns>
    public static IReadOnlyList<string> NamedArtists(SoundCloudTrack track) => track.PublisherArtist is { } publisher ? [publisher]
        : UploadTitle.Read(track.Title, Split) is { Artist: { } artist } ? [artist] : [];

    /// <summary>
    /// The title and the artist of a downloaded track: the artist its label told; else «Artist» of an upload titled «Artist - Title»,
    /// whose title is then the rest; else the account.
    /// </summary>
    /// <param name="track">
    /// The track.
    /// </param>
    /// <returns>
    /// The title and the artist.
    /// </returns>
    public static (string Title, string? Artist) Named(SoundCloudTrack track)
    {
        if (track.PublisherArtist is { } publisher)
            return (track.Title, publisher);
        var (artist, title) = UploadTitle.Read(track.Title, Split);
        return (title, artist ?? track.User?.Username);
    }

    private static (string Left, string Right)? Split(string title) =>
        ArtistDashTitle().Match(title) is { Success: true } m && m.Groups["title"].Value.Trim() is { Length: > 0 } song
            ? (m.Groups["artist"].Value.Trim(), song) : null;

    /// <summary>
    /// The result of a playlist or an album.
    /// </summary>
    /// <param name="playlist">
    /// The playlist.
    /// </param>
    /// <returns>
    /// The result: an album, with the kind of the release (<c>Album</c>, <c>EP</c>, <c>Single</c>, <c>Playlist</c>).
    /// </returns>
    public static RawResult Playlist(SoundCloudPlaylist playlist) =>
        new(RawKind.Album, SoundCloudParser.SourceName, Id(playlist.Id), playlist.Title, playlist.User is { } user ? [user.Username] : [], null,
            playlist.DurationMs, SoundCloudOfficiality.Of(playlist.User, []))
        {
            ArtistId = playlist.User is { } owner ? Id(owner.Id) : null,
            ArtistIsChannel = true,
            Year = playlist.Year,
            ReleaseType = playlist.SetType?.ToLowerInvariant() switch
            {
                "ep" => "EP",
                "single" => "Single",
                "compilation" => "Compilation",
                _ when playlist.IsAlbum => "Album",
                _ => "Playlist",
            },
            ThumbnailUrl = Picture(playlist.ArtworkUrl ?? playlist.User?.AvatarUrl),
            PageUrl = playlist.PermalinkUrl,
            TrackCount = playlist.TrackCount,
        };

    /// <summary>
    /// The result of an account.
    /// </summary>
    /// <param name="user">
    /// The account.
    /// </param>
    /// <returns>
    /// The result: an artist.
    /// </returns>
    public static RawResult Account(SoundCloudUser user) =>
        new(RawKind.Artist, SoundCloudParser.SourceName, Id(user.Id), user.Username, [], null, null, SoundCloudOfficiality.Of(user, []))
        {
            ThumbnailUrl = Picture(user.AvatarUrl),
            PageUrl = user.PermalinkUrl,
        };

    /// <summary>
    /// The picture in the size the rows need: SoundCloud gives 100 px (<c>-large</c>); 300 px is the next size it has.
    /// </summary>
    /// <param name="url">
    /// The address the answer gave.
    /// </param>
    /// <returns>
    /// The address of the 300 px picture, or <see langword="null"/>.
    /// </returns>
    public static string? Picture(string? url) => url?.Replace("-large.", "-t300x300.", StringComparison.Ordinal);

    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

    // The first dash between spaces divides the title; one inside a word belongs to the name («Jay-Z - Title»).
    [GeneratedRegex(@"^(?<artist>(?![-–—]).{1,80}?)\s+[-–—]\s+(?<title>.+)$")]
    private static partial Regex ArtistDashTitle();
}
