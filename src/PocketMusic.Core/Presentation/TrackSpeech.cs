using PocketMusic.Core.Text;

namespace PocketMusic.Core.Presentation;

/// <summary>
/// Builds the Russian accessibility label describing a track and its availability.
/// </summary>
public static class TrackSpeech
{
    /// <summary>
    /// Composes the spoken row label, including the unavailability reason when present.
    /// </summary>
    public static string Format(string title, string artist, TimeSpan duration, TrackState state, string? reason)
    {
        var status = reason is { Length: > 0 }
            ? char.ToLowerInvariant(reason[0]) + reason[1..]
            : state switch
            {
                TrackState.Playing => "играет сейчас",
                TrackState.Paused => "на паузе",
                _ => null
            };
        if (reason is { Length: > 0 } && duration <= TimeSpan.Zero)
        {
            return $"Трек „{title}“, исполнитель {artist}, {status}";
        }

        return $"Трек „{title}“, исполнитель {artist}, {RuDuration.Spoken(duration)}" +
               (status is null ? "" : ", " + status);
    }
}
