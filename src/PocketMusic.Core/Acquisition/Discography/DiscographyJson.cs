using System.Text.Json;
using System.Text.Json.Serialization;

using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Core.Acquisition.Discography;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(DiscographyEdition))]
[JsonSerializable(typeof(IReadOnlyList<DiscographyEdition>))]
[JsonSerializable(typeof(DiscographyJob))]
[JsonSerializable(typeof(IReadOnlyList<AlbumCopyTrack>))]
[JsonSerializable(typeof(IReadOnlyList<CatalogRelease>))]
[JsonSerializable(typeof(IReadOnlyList<AlbumCandidate>))]
[JsonSerializable(typeof(DownloadRequest))]
[JsonSerializable(typeof(IReadOnlyList<WishlistOption>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(ArtistSongs))]
[JsonSerializable(typeof(VideoChannel))]
internal sealed partial class DiscographyJson : JsonSerializerContext;
