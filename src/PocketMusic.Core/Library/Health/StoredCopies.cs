using System.Text.Json;
using System.Text.Json.Serialization;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// The copy of an album the check found, kept with its offer: «Заменить» downloads this very copy instead of searching again, which would not
/// find a copy whose peer is offline now.
/// </summary>
/// <param name="Edition">
/// The tracklist the copy was matched to.
/// </param>
/// <param name="Candidate">
/// The copy with its tracks at the positions of the edition.
/// </param>
/// <param name="Pairs">
/// The track of the library at each position of the edition.
/// </param>
public sealed record StoredAlbumCopy(DiscographyEdition Edition, AlbumCandidate Candidate, IReadOnlyDictionary<int, long> Pairs);

/// <summary>
/// The copy of a track the check found, kept with its offer.
/// </summary>
/// <param name="Raw">
/// The result of the source, as the search gave it.
/// </param>
/// <param name="Source">
/// The label of the source («Soulseek»).
/// </param>
public sealed record StoredTrackCopy(RawResult Raw, string Source);

/// <summary>
/// The stored copies as the offers keep them.
/// </summary>
internal static class StoredCopies
{
    /// <summary>
    /// Writes the copy of an album.
    /// </summary>
    internal static string Write(StoredAlbumCopy copy) => JsonSerializer.Serialize(copy, StoredCopyJson.Default.StoredAlbumCopy);

    /// <summary>
    /// Writes the copy of a track.
    /// </summary>
    internal static string Write(StoredTrackCopy copy) => JsonSerializer.Serialize(copy, StoredCopyJson.Default.StoredTrackCopy);

    /// <summary>
    /// Reads the copy of an album; <see langword="null"/> for an offer of an older version, or a text this version cannot read.
    /// </summary>
    internal static StoredAlbumCopy? ReadAlbum(string? json) => Read(json, StoredCopyJson.Default.StoredAlbumCopy);

    /// <summary>
    /// Reads the copy of a track; <see langword="null"/> for an offer of an older version, or a text this version cannot read.
    /// </summary>
    internal static StoredTrackCopy? ReadTrack(string? json) => Read(json, StoredCopyJson.Default.StoredTrackCopy);

    private static T? Read<T>(string? json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class
    {
        if (string.IsNullOrEmpty(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize(json, type);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Trim-safe JSON of the stored copies.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(StoredAlbumCopy))]
[JsonSerializable(typeof(StoredTrackCopy))]
internal sealed partial class StoredCopyJson : JsonSerializerContext;
