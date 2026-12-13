using System.Text.Json.Serialization;

namespace PocketMusic.Core.Sources.Imports;

[JsonSerializable(typeof(TransferCounts))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class TransferJson : JsonSerializerContext;
