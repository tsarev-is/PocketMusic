using System.Text.Json;
using System.Text.Json.Serialization;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// Trim-safe JSON of the download jobs: the copies offered for a choice and the times of the stages.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(LinkMetadata))]
[JsonSerializable(typeof(DownloadArtwork))]
[JsonSerializable(typeof(Metadata.CoverArt.CoverSource))]
[JsonSerializable(typeof(List<DownloadCandidate>))]
[JsonSerializable(typeof(Dictionary<string, long>))]
internal sealed partial class DownloadJson : JsonSerializerContext;
