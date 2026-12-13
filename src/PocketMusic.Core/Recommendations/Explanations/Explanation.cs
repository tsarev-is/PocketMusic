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
    /// «Похоже на ...»: the subject is the artist or track of the seed or a loved artist, the detail the style they share.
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
    /// Nothing particular speaks for the track: it is one of the owner's own.
    /// </summary>
    OwnCollection,

    /// <summary>
    /// The owner played the track often in the last 30 days; the detail is how many times.
    /// </summary>
    OnRepeat,

    /// <summary>
    /// The owner played the track often and has not for more than two months; the detail is how many times.
    /// </summary>
    LongSilent,

    /// <summary>
    /// The release was added to the collection within a week.
    /// </summary>
    AddedLately,

    /// <summary>
    /// A new release of an artist the owner often listens to.
    /// </summary>
    NewByFavorite,

    /// <summary>
    /// A new release of an artist close to the subject.
    /// </summary>
    NewBySimilar,

    /// <summary>
    /// The artist has many tracks in the collection or the track was added lately: the lists of the first weeks.
    /// </summary>
    InCollection,

    /// <summary>
    /// A new release of a style the owner listens to; the detail is the style.
    /// </summary>
    NewInStyle,

    /// <summary>
    /// A place in the top of a month or a year; the detail is how many times the track was played.
    /// </summary>
    RecapTop,

    /// <summary>
    /// The track sounds like the subject, a track the owner took to lately; the detail is the artist of that track.
    /// </summary>
    SimilarSound,

    /// <summary>
    /// The track has the mood that prevailed in the last seven days.
    /// </summary>
    MoodOfWeek,

    /// <summary>
    /// The owner usually listens to such music at this time; the subject is the artist who speaks for it, if there is one.
    /// </summary>
    UsualNow,

    /// «Похоже по звучанию на ...»: the subject is a track the owner loves or the seed of a radio, the detail the artist of that track.
    /// </summary>
    SoundsLike,

    /// <summary>
    /// «Ваш вкус: ...»: the subject is the label of a facet of the taste.
    /// </summary>
    TasteFacet,
}

/// <summary>
/// A reason with its evidence. The names are the ones of the moment the list was made: it is saved with the list and never computed again.
/// </summary>
/// <param name="Kind">
/// The reason.
/// </param>
/// <param name="Subject">
/// The artist or track the reason points at.
/// </param>
/// <param name="Artist">
/// The artist of the recommended track.
/// </param>
/// <param name="Detail">
/// The style or label, when the reason has one.
/// </param>
/// <param name="TrackId">
/// The track the subject names, to open it.
/// </param>
public sealed record Explanation(ExplanationKind Kind, string? Subject = null, string? Artist = null, string? Detail = null, long? TrackId = null)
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
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(Dictionary<string, int>))]
[JsonSerializable(typeof(Sources.RawResult))]
[JsonSerializable(typeof(Editions.ReleaseOffer))]
[JsonSerializable(typeof(Editions.OfferSnapshot))]
[JsonSerializable(typeof(Editions.MixSubtitle))]
[JsonSerializable(typeof(NetworkTracks.NetworkSnapshot))]
[JsonSerializable(typeof(Recaps.RecapData))]
internal sealed partial class RecommendationJson : JsonSerializerContext;
