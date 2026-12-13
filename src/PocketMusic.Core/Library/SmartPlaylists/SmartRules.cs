using System.Text.Json;
using System.Text.Json.Serialization;

namespace PocketMusic.Core.Library.SmartPlaylists;

/// <summary>
/// A field comparison with an optional scalar or two inclusive bounds.
/// </summary>
public sealed record SmartRule(string Field, string Op, JsonElement? Value = null)
{
    /// <summary>
    /// Builds a comparison against trimmed text.
    /// </summary>
    public static SmartRule Text(string field, string op, string value) =>
        new(field, op, JsonSerializer.SerializeToElement(value.Trim(), RulesJson.Default.String));

    /// <summary>
    /// Builds a numeric comparison or an inclusive range when an upper bound is supplied.
    /// </summary>
    public static SmartRule Number(string field, string op, long value, long? upper = null) =>
        new(field, op, upper is long end
            ? JsonSerializer.SerializeToElement([value, end], RulesJson.Default.Int64Array)
            : JsonSerializer.SerializeToElement(value, RulesJson.Default.Int64));

    /// <summary>
    /// Lists the supported comparisons for a field.
    /// </summary>
    public static string[] Operations(string field) => field switch
    {
        "genre" or "artist" or "album" => ["is", "is_not", "contains"],
        "format" or "playlist" => ["is", "is_not"],
        "year" or "duration" or "bitrate" or "bpm" or "plays" => ["gte", "lte", "between"],
        "added" => ["within_days", "not_within_days"],
        "last_played" => ["within_days", "not_within_days", "never"],
        "favorite" => ["is_true", "is_false"],
        _ => [],
    };

    internal bool Valid()
    {
        if (!Operations(Field).Contains(Op)) return false;
        if (Op is "never" or "is_true" or "is_false") return Value is null;
        if (Value is not { } v) return false;
        if (Field is "genre" or "artist" or "album" or "format")
            return v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString());

        bool Numeric(JsonElement number) => number.ValueKind == JsonValueKind.Number && number.TryGetInt64(out var n)
            && Field switch
            {
                "playlist" => n > 0,
                "year" => n is > 0 and <= 9999,
                "added" or "last_played" => n is > 0 and <= 365000,
                _ => n is >= 0 and <= int.MaxValue,
            };

        return Op == "between"
            ? v.ValueKind == JsonValueKind.Array && v.GetArrayLength() == 2 && Numeric(v[0]) && Numeric(v[1])
                && v[0].GetInt64() <= v[1].GetInt64()
            : Numeric(v);
    }
}

/// <summary>
/// Specifies the selection order and an optional track, minute or megabyte budget.
/// </summary>
public sealed record SmartLimit(string Kind = "none", int Value = 0, string Order = "recently_added");

/// <summary>
/// Versioned owner input. The history flag covers ordering even without a size limit.
/// </summary>
public sealed record SmartRules(string Match, SmartRule[] Rules, SmartLimit Limit, [property: JsonRequired] int Version = 1)
{
    [JsonIgnore]
    /// <summary>
    /// Identifies selections that depend on private listening history and cannot be exported.
    /// </summary>
    public bool UsesHistory => Rules.Any(r => r.Field is "plays" or "last_played")
        || Limit.Order is "most_played" or "least_played" or "least_recent_played";

    /// <summary>
    /// Rejects unsupported versions, fields, comparisons, values and limits.
    /// </summary>
    public void Validate()
    {
        if (Version != 1 || Match is not ("all" or "any") || Rules is not { Length: > 0 and <= 100 }
            || Rules.Any(r => r is null || !r.Valid()) || Limit is null
            || Limit.Kind is not ("none" or "tracks" or "minutes" or "mb")
            || Limit.Value < 0 || Limit.Kind != "none" && Limit.Value == 0
            || Limit.Order is not ("random" or "most_played" or "least_played" or "recently_added" or "least_recent_played"))
            throw new ArgumentException("Invalid smart playlist rules.");
    }

    /// <summary>
    /// Validates and serializes the definition for storage.
    /// </summary>
    public string ToJson()
    {
        Validate();
        return JsonSerializer.Serialize(this, RulesJson.Default.SmartRules);
    }

    /// <summary>
    /// Reads a supported definition, returning null for missing or invalid JSON.
    /// </summary>
    public static SmartRules? Parse(string? json)
    {
        if (json is null) return null;
        try
        {
            var rules = JsonSerializer.Deserialize(json, RulesJson.Default.SmartRules);
            rules?.Validate();
            return rules;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { return null; }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(SmartRules))]
[JsonSerializable(typeof(long[]))]
[JsonSerializable(typeof(string))]
internal partial class RulesJson : JsonSerializerContext;
