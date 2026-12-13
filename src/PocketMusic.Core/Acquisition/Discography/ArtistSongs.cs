using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Acquisition.Discography;

/// <summary>
/// The songs of an artist found in the sources outside the catalogs.
/// </summary>
/// <param name="Songs">
/// The songs of the artist, the surest first.
/// </param>
/// <param name="Namesakes">
/// Songs credited to the same name that nothing ties to the artist of the collection: perhaps another artist.
/// </param>
/// <param name="FailedSources">
/// The IDs of the sources that did not answer.
/// </param>
public sealed record ArtistSongs(IReadOnlyList<RawResult> Songs, IReadOnlyList<RawResult> Namesakes, IReadOnlyList<string> FailedSources)
{
    /// <summary>
    /// Whether nothing was found.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty => Songs.Count == 0 && Namesakes.Count == 0;
}

/// <summary>
/// A song of the artist in the collection.
/// </summary>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="DurationMs">
/// The length of the file.
/// </param>
/// <param name="SourceRef">
/// The copy it was downloaded from (<c>Source:Id</c>).
/// </param>
/// <param name="Album">
/// The title of its album.
/// </param>
internal sealed record KnownSong(string Title, long? DurationMs, string? SourceRef = null, string? Album = null);

/// <summary>
/// The uploads of a channel of YouTube.
/// </summary>
/// <param name="ChannelId">
/// The ID of the channel.
/// </param>
/// <param name="Name">
/// The name of the channel.
/// </param>
/// <param name="Uploads">
/// Its newest videos, whoever they are by: they tell whose channel it is.
/// </param>
/// <param name="Found">
/// What the search inside the channel gave for the name of the artist.
/// </param>
internal sealed record ChannelListing(string ChannelId, string Name, IReadOnlyList<RawResult> Uploads, IReadOnlyList<RawResult> Found);

/// <summary>
/// What is known about the artist before its songs are sorted out.
/// </summary>
/// <param name="Names">
/// The name and the other spellings of it.
/// </param>
/// <param name="Known">
/// The songs of the artist in the collection.
/// </param>
/// <param name="Accounts">
/// The accounts the artist is known by (<see cref="ArtistSongRules.AccountOf"/>): the channels of the downloaded songs and the page the
/// owner opened.
/// </param>
internal sealed record ArtistEvidence(IReadOnlyList<string> Names, IReadOnlyList<KnownSong> Known, IReadOnlyCollection<string> Accounts);
