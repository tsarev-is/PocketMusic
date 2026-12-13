using PocketMusic.Core.Text;
using PocketMusic.Core.Resources;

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
                TrackState.Playing => CoreStrings.Speech_Playing,
                TrackState.Paused => CoreStrings.Speech_Paused,
                _ => null
            };
        if (reason is { Length: > 0 } && duration <= TimeSpan.Zero)
        {
            return Format(title, artist, status);
        }

        return Format(title, artist, TextFormat.SpokenTime(duration)) + (status is null ? "" : ", " + status);
    }

    private static string Format(string title, string artist, string? rest) =>
        CoreText.Format(CoreStrings.Speech_Track, title, artist, rest);
}
