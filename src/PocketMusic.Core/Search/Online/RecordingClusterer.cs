using PocketMusic.Core.Search.Matching;

namespace PocketMusic.Core.Search.Online;

/// <summary>
/// Decides whether two network copies are the same recording, so that they share one card.
/// </summary>
public static class RecordingClusterer
{
    /// <summary>
    /// The title similarity from which two titles are one song.
    /// </summary>
    public const double TitleThreshold = 0.9;

    /// <summary>
    /// The artist similarity from which two credits are one artist.
    /// </summary>
    public const double ArtistThreshold = 0.85;

    /// <summary>
    /// The allowed difference of durations for audio, in milliseconds.
    /// </summary>
    public const long AudioToleranceMs = 3000;

    /// <summary>
    /// The allowed difference when one copy is a video (an intro and an outro), in milliseconds.
    /// </summary>
    public const long VideoToleranceMs = 8000;

    /// <summary>
    /// The allowed difference between the release audio and the official video of the same recording (a film intro), in milliseconds.
    /// </summary>
    public const long OfficialVideoToleranceMs = 15000;

    /// <summary>
    /// Tells whether two copies are one recording: the same MBID, or the same version, a close title, a close artist and a close duration.
    /// </summary>
    /// <param name="a">
    /// A copy.
    /// </param>
    /// <param name="b">
    /// Another copy.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the copies belong in one card.
    /// </returns>
    public static bool SameRecording(NormalizedCopy a, NormalizedCopy b)
    {
        // A studio recording and a live one are never one recording, whatever the MBID of a remembered answer says.
        if (a.Version != b.Version)
            return false;
        if (a.Mbid is not null && b.Mbid is not null)
            return a.Mbid == b.Mbid;
        if (RecordingMatcher.TitleSimilarity(a.Title, b.Title) < TitleThreshold)
            return false;
        var artistsKnown = a.Artists.Count > 0 && b.Artists.Count > 0;
        if (artistsKnown)
        {
            if (RecordingMatcher.ArtistSimilarity(a.Artists, b.Artists) < ArtistThreshold)
                return false;
        }
        else if (RecordingMatcher.TitleSimilarity(a.Title, b.Title) < 0.97)
        {
            return false;
        }

        var durationsKnown = a.Raw.DurationMs is not null && b.Raw.DurationMs is not null;
        if (durationsKnown)
        {
            // The official video of the artist differs from the release audio by an intro; an upload of somebody else by more.
            var officialPair = a.Raw.Officiality != b.Raw.Officiality && Math.Min(a.Raw.Officiality, b.Raw.Officiality) >= 0.8;
            var tolerance = officialPair ? OfficialVideoToleranceMs
                : a.Raw.ArtistIsChannel || b.Raw.ArtistIsChannel ? VideoToleranceMs : AudioToleranceMs;
            if (Math.Abs(a.Raw.DurationMs!.Value - b.Raw.DurationMs!.Value) > tolerance)
                return false;
        }

        // A title alone is not enough to merge two copies: the artist or the duration must agree too.
        return artistsKnown || durationsKnown;
    }
}
