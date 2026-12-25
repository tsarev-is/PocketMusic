using System.Text.Json;
using System.Text.Json.Serialization;
using PocketMusic.Core.Playback;

namespace PocketMusic.Core.Sync;

/// <summary>
/// The queue that was here before one of another device took its place.
/// </summary>
internal sealed record FormerQueue(string Device, long At, FormerEntry[] Entries, int Current, long Position)
{
    public bool Ended { get; init; }

    public bool Shuffle { get; init; }

    public int Seed { get; init; }

    public int Repeat { get; init; }

    public bool Stop { get; init; }

    public bool Autoplay { get; init; }

    public string? SourceType { get; init; }

    public string? SourceId { get; init; }

    public string? SourceTitle { get; init; }

    /// <summary>
    /// The source of the queue that took its place: once the owner has chosen something else there is nothing to go back from.
    /// </summary>
    public string? Taken { get; init; }

    internal static string NameOf(PlaybackQueue queue) => $"{queue.Source?.Type}/{queue.Source?.Id}/{queue.Source?.Title}";

    internal static string Write(PlaybackSnapshot former, string device, long at, PlaybackQueue taken)
    {
        var queue = former.Queue;
        return JsonSerializer.Serialize(new FormerQueue(device, at,
            [.. queue.Entries.Select(e => new FormerEntry(e.TrackId, (int)e.Part, e.SourceIndex, e.EffectiveOrigin.SurfaceType, e.EffectiveOrigin.SurfaceId, (int)e.EffectiveOrigin.InitiatedBy))],
            queue.CurrentIndex, former.PositionMs)
        {
            Ended = former.Ended, Shuffle = queue.Shuffle, Seed = queue.ShuffleSeed, Repeat = (int)queue.Repeat, Stop = queue.StopAfterCurrent, Autoplay = queue.Autoplay,
            SourceType = queue.Source?.Type, SourceId = queue.Source?.Id, SourceTitle = queue.Source?.Title, Taken = NameOf(taken),
        }, FormerQueueJson.Default.FormerQueue);
    }

    internal string Write() => JsonSerializer.Serialize(this, FormerQueueJson.Default.FormerQueue);

    internal static FormerQueue? Read(string? text)
    {
        try
        {
            return string.IsNullOrEmpty(text) ? null : JsonSerializer.Deserialize(text, FormerQueueJson.Default.FormerQueue);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal PlaybackSnapshot ToSnapshot() => new(new PlaybackQueue
    {
        Entries = [.. Entries.Select((e, i) => new QueueEntry(i + 1, e.Track, (QueuePart)e.Part, e.Index, new(e.Surface, e.SurfaceId, (PlaybackInitiator)e.By)))],
        CurrentIndex = Current, LastEntryId = Entries.Length, Shuffle = Shuffle, ShuffleSeed = Seed, Repeat = (RepeatMode)Repeat, StopAfterCurrent = Stop, Autoplay = Autoplay,
        Source = SourceType is { } type ? new(type, SourceId, SourceTitle) : null,
    }, Position, Ended);
}

/// <summary>
/// One track of it.
/// </summary>
internal sealed record FormerEntry(long Track, int Part, int Index, string Surface, string? SurfaceId, int By);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault, RespectRequiredConstructorParameters = false)]
[JsonSerializable(typeof(FormerQueue))]
internal sealed partial class FormerQueueJson : JsonSerializerContext;
