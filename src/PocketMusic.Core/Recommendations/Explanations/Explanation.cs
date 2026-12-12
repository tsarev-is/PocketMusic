using System.Text.Json;
using System.Text.Json.Serialization;

namespace PocketMusic.Core.Recommendations.Explanations;

/// <summary>
/// The main reason for which the app chose a track.
/// </summary>
public enum ExplanationKind
{
    /// <summary>
    /// «Пробуем новое».
    /// </summary>
    Exploring,

    /// <summary>
    /// «Похоже на …»: the subject is the artist or track of the seed or a loved artist, the detail the style they share.
    /// </summary>
    SimilarTo,

    /// <summary>
    /// «Слушатели A часто слушают и B (ListenBrainz)».
    /// </summary>
    ListenersAlsoPlay,

    /// <summary>
    /// «Участник группы Y».
    /// </summary>
    MemberOf,

    /// <summary>
    /// The group in which the subject plays.
    /// </summary>
    GroupWith,

    /// <summary>
    /// The artist worked with the subject.
    /// </summary>
    WorkedWith,

    /// <summary>
    /// The same producer, or the subject's producer.
    /// </summary>
    Producer,

    /// <summary>
    /// The artist released on the same label as the subject; the detail is the label.
    /// </summary>
    SameLabel,

    /// <summary>
    /// The artist stands beside the subject in the owner's playlists and sessions.
    /// </summary>
    OwnNeighbour,

    /// <summary>
    /// The owner often listens to the track to its end, or it has a ♥.
    /// </summary>
    FavoriteTrack,

    /// <summary>
    /// The owner often listens to the subject.
    /// </summary>
    FavoriteArtist,

    /// <summary>
    /// «Новый релиз исполнителя, на которого вы подписаны».
    /// </summary>
    NewRelease,

    /// <summary>
    /// «Из канала Telegram …».
    /// </summary>
    TelegramChannel,

    /// <summary>
    /// Nothing particular speaks for the track: it is one of the owner's own.
    /// </summary>
    OwnCollection,
}

/// <summary>
/// A reason with its evidence. The names are the ones of the moment the list was made: it is saved with the list and never computed again.
/// </summary>
/// <param name="Kind">
/// The reason.
/// </param>
/// <param name="Subject">
/// The artist, track or channel the reason points at.
/// </param>
/// <param name="Artist">
/// The artist of the recommended track.
/// </param>
/// <param name="Detail">
/// The style or label, when the reason has one.
/// </param>
public sealed record Explanation(ExplanationKind Kind, string? Subject = null, string? Artist = null, string? Detail = null)
{
    /// <summary>
    /// Writes the reason for <c>reason_json</c>.
    /// </summary>
    /// <returns>
    /// JSON.
    /// </returns>
    public string ToJson() => JsonSerializer.Serialize(this, RecommendationJson.Default.Explanation);

    /// <summary>
    /// Reads a saved reason.
    /// </summary>
    /// <param name="json">
    /// The value of <c>reason_json</c>.
    /// </param>
    /// <returns>
    /// The reason, or <see langword="null"/> without one or for a text this version does not know.
    /// </returns>
    public static Explanation? FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(json, RecommendationJson.Default.Explanation);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

[JsonSourceGenerationOptions(UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Explanation))]
[JsonSerializable(typeof(Ranking.ScoreParts))]
[JsonSerializable(typeof(Evaluation.SavedScore))]
[JsonSerializable(typeof(long[]))]
internal sealed partial class RecommendationJson : JsonSerializerContext;
