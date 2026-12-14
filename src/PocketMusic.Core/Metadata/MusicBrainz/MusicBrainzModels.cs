namespace PocketMusic.Core.Metadata.MusicBrainz;

/// <summary>
/// One name of an artist credit.
/// </summary>
/// <param name="Name">
/// The name as credited.
/// </param>
/// <param name="ArtistId">
/// The MBID of the artist.
/// </param>
/// <param name="JoinPhrase">
/// The text that joins this name to the next one.
/// </param>
public sealed record MbCredit(string Name, string? ArtistId, string JoinPhrase);

/// <summary>
/// A track of a medium of a release.
/// </summary>
/// <param name="Id">
/// The MBID of the track.
/// </param>
/// <param name="Position">
/// The position on the medium.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="LengthMs">
/// The length.
/// </param>
/// <param name="RecordingId">
/// The MBID of the recording; empty when the answer does not name it.
/// </param>
/// <param name="Credits">
/// The artist credit of the track.
/// </param>
public sealed record MbTrack(string Id, int Position, string Title, long? LengthMs, string RecordingId, IReadOnlyList<MbCredit> Credits, long? RecordingLengthMs = null);

/// <summary>
/// A medium (disc) of a release.
/// </summary>
/// <param name="Position">
/// The number of the disc.
/// </param>
/// <param name="TrackCount">
/// The number of tracks.
/// </param>
/// <param name="Tracks">
/// The tracks the answer lists (all of them in a release, only the searched one in a search result).
/// </param>
public sealed record MbMedium(int Position, int TrackCount, IReadOnlyList<MbTrack> Tracks);

/// <summary>
/// The release group a release belongs to.
/// </summary>
/// <param name="Id">
/// The MBID.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="PrimaryType">
/// The primary type (<c>Album</c>, <c>EP</c>, <c>Single</c>).
/// </param>
/// <param name="SecondaryTypes">
/// The secondary types (<c>Live</c>, <c>Compilation</c>).
/// </param>
/// <param name="FirstReleaseDate">
/// The date of the first release.
/// </param>
public sealed record MbReleaseGroup(string Id, string Title, string? PrimaryType, IReadOnlyList<string> SecondaryTypes, string? FirstReleaseDate);

/// <summary>
/// An edition of an album.
/// </summary>
/// <param name="Id">
/// The MBID.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="Status">
/// The status (<c>Official</c>, <c>Promotion</c>, <c>Bootleg</c>).
/// </param>
/// <param name="Date">
/// The release date (<c>1997-05-21</c>, <c>1997</c>).
/// </param>
/// <param name="Country">
/// The country.
/// </param>
/// <param name="Group">
/// The release group.
/// </param>
/// <param name="Credits">
/// The artist credit of the release.
/// </param>
/// <param name="Media">
/// The media.
/// </param>
public sealed record MbRelease(string Id, string Title, string? Status, string? Date, string? Country, MbReleaseGroup? Group, IReadOnlyList<MbCredit> Credits, IReadOnlyList<MbMedium> Media)
{
    /// <summary>
    /// Gets the year of the release date.
    /// </summary>
    public int? Year => Date is { Length: >= 4 } date && int.TryParse(date.AsSpan(0, 4), out var year) && year > 0 ? year : null;

    /// <summary>
    /// Gets whether the status is <c>Official</c>.
    /// </summary>
    public bool IsOfficial => string.Equals(Status, "Official", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// A recording.
/// </summary>
/// <param name="Id">
/// The MBID.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="LengthMs">
/// The length.
/// </param>
/// <param name="Disambiguation">
/// The comment that tells versions apart («live», «remastered»).
/// </param>
/// <param name="Credits">
/// The artist credit.
/// </param>
/// <param name="Releases">
/// The releases the answer lists.
/// </param>
/// <param name="Score">
/// The score MusicBrainz gave in a search.
/// </param>
public sealed record MbRecording(string Id, string Title, long? LengthMs, string? Disambiguation, IReadOnlyList<MbCredit> Credits, IReadOnlyList<MbRelease> Releases, int? Score)
{
    /// <summary>
    /// Gets the artists as credited, with their join phrases.
    /// </summary>
    public string ArtistText => MbCreditText.Join(Credits);
}

/// <summary>
/// An artist found by a search.
/// </summary>
/// <param name="Id">
/// The MBID.
/// </param>
/// <param name="Name">
/// The name.
/// </param>
/// <param name="SortName">
/// The name for sorting.
/// </param>
/// <param name="Type">
/// The type (<c>Person</c>, <c>Group</c>).
/// </param>
/// <param name="Country">
/// The country.
/// </param>
/// <param name="Disambiguation">
/// The comment that tells namesakes apart.
/// </param>
/// <param name="Begin">
/// The first year of activity.
/// </param>
/// <param name="End">
/// The last year of activity.
/// </param>
/// <param name="Score">
/// The score MusicBrainz gave.
/// </param>
public sealed record MbArtist(string Id, string Name, string? SortName, string? Type, string? Country, string? Disambiguation, string? Begin, string? End, int? Score);

/// <summary>
/// Text of artist credits.
/// </summary>
public static class MbCreditText
{
    /// <summary>
    /// Joins the credited names with their join phrases: <c>Artist feat. Guest</c>.
    /// </summary>
    /// <param name="credits">
    /// The credits.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Join(IReadOnlyList<MbCredit> credits)
    {
        var text = string.Concat(credits.Select(c => c.Name + c.JoinPhrase));
        return text.Trim();
    }

    /// <summary>
    /// The credit as the tags keep it.
    /// </summary>
    /// <param name="credits">
    /// The credits.
    /// </param>
    /// <returns>
    /// The written credit; the MBID of its first artist; and, when it names several artists, each of them with the own MBID. An identifier
    /// is never given to another artist of the credit: when one is missing, the joint credit has none.
    /// </returns>
    internal static (string? Text, string? Mbid, IReadOnlyList<Library.Tags.CreditedArtist>? Artists) Tags(IReadOnlyList<MbCredit> credits)
    {
        if (credits.Count < 2)
        {
            return credits.Count == 0 ? (null, null, null) : (Join(credits), credits[0].ArtistId, null);
        }

        var complete = credits.All(c => c.ArtistId is not null);
        return (Join(credits), complete ? credits[0].ArtistId : null, credits.Select(c => new Library.Tags.CreditedArtist(c.Name, complete ? c.ArtistId : null)).ToList());
    }
}

/// <summary>
/// How an artist is related to another one.
/// </summary>
internal enum MbArtistRelationKind
{
    /// <summary>
    /// The artist is a member of the other one.
    /// </summary>
    MemberOf,

    /// <summary>
    /// The other one is a member of the artist.
    /// </summary>
    HasMember,

    /// <summary>
    /// They made music together.
    /// </summary>
    WorkedWith,
}

/// <summary>
/// One relation of an artist.
/// </summary>
/// <param name="ArtistId">
/// The MusicBrainz ID of the other artist.
/// </param>
/// <param name="Name">
/// The name of the other artist.
/// </param>
/// <param name="Kind">
/// The relation.
/// </param>
internal sealed record MbArtistRelation(string ArtistId, string Name, MbArtistRelationKind Kind);

internal sealed record MbArtistAlias(string Name, string? Locale, string? Kind);

internal sealed record MbArtistDetails(IReadOnlyList<MbArtistRelation> Relations, IReadOnlyList<MbArtistAlias> Aliases);
