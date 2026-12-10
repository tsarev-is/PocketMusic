using System.Text.Json.Serialization;

namespace PocketMusic.Core.Platform;

[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class SecretJson : JsonSerializerContext;
