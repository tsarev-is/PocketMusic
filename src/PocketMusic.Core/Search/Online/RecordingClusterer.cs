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
        // A copy whose duration differs from the canonical one by more than 15 % is not taken as the same version without the owner.
        if (a.DurationDiffers || b.DurationDiffers)
            return false;
        // A title alone never joins two copies: both must name an artist (in a tag, a file name or a folder).
        if (a.AllArtistNames.Count == 0 || b.AllArtistNames.Count == 0)
            return false;
        if (RecordingMatcher.TitleSimilarity(a.Title, b.Title) < TitleThreshold || ArtistSimilarity(a, b) < ArtistThreshold)
            return false;
        if (a.Raw.DurationMs is { } first && b.Raw.DurationMs is { } second)
        {
            // The official video of the artist differs from the release audio by an intro; an upload of somebody else by more.
            var officialPair = a.Raw.Officiality != b.Raw.Officiality && Math.Min(a.Raw.Officiality, b.Raw.Officiality) >= 0.8;
            var tolerance = officialPair ? OfficialVideoToleranceMs
                : a.Raw.ArtistIsChannel || b.Raw.ArtistIsChannel ? VideoToleranceMs : AudioToleranceMs;
            if (Math.Abs(first - second) > tolerance)
                return false;
        }

        // Stage 1 decides every pair without an MBID: the identity reaches 0.85 (an allowed intro of a video is not counted against it).
        return Identity(a, b) >= RecordingMatcher.AcceptThreshold;
    }

    /// <summary>
    /// Gets the identity of two copies by stage 1: <c>0.40·J(title) + 0.35·J(artist) + 0.25·T(Δ)</c>, or
    /// <c>0.55·J(title) + 0.45·J(artist)</c> when a duration is not known. <c>J(artist)</c> is the best over the tags, the folders and the
    /// file names of both copies.
    /// </summary>
    /// <param name="a">
    /// A copy.
    /// </param>
    /// <param name="b">
    /// Another copy.
    /// </param>
    /// <returns>
    /// The identity, 0 to 1.
    /// </returns>
    public static double Identity(NormalizedCopy a, NormalizedCopy b)
    {
        var title = RecordingMatcher.TitleSimilarity(a.Title, b.Title);
        var artist = a.AllArtistNames.Count > 0 && b.AllArtistNames.Count > 0 ? ArtistSimilarity(a, b) : 0;
        if (a.Raw.DurationMs is not { } first || b.Raw.DurationMs is not { } second)
            return 0.55 * title + 0.45 * artist;
        var officialPair = a.Raw.Officiality != b.Raw.Officiality && Math.Min(a.Raw.Officiality, b.Raw.Officiality) >= 0.8;
        var allowance = officialPair ? OfficialVideoToleranceMs - AudioToleranceMs
            : a.Raw.ArtistIsChannel || b.Raw.ArtistIsChannel ? VideoToleranceMs - AudioToleranceMs : 0;
        var delta = Math.Max(0, Math.Abs(first - second) - allowance) / 1000.0 / RecordingMatcher.SigmaSeconds;
        return 0.40 * title + 0.35 * artist + 0.25 * Math.Exp(-delta * delta);
    }

    /// <summary>
    /// Compares the credits of two copies. A folder or file name is an alternative to the whole credit.
    /// </summary>
    /// <param name="a">
    /// A copy.
    /// </param>
    /// <param name="b">
    /// Another copy.
    /// </param>
    /// <returns>
    /// The similarity, 0 to 1.
    /// </returns>
    public static double ArtistSimilarity(NormalizedCopy a, NormalizedCopy b)
    {
        var best = RecordingMatcher.ArtistSimilarity(a.Artists, b.Artists);
        foreach (var name in a.ArtistFields)
        {
            best = Math.Max(best, RecordingMatcher.ArtistSimilarity([name], b.Artists));
            foreach (var other in b.ArtistFields)
                best = Math.Max(best, RecordingMatcher.ArtistSimilarity([name], [other]));
        }
        foreach (var name in b.ArtistFields)
            best = Math.Max(best, RecordingMatcher.ArtistSimilarity(a.Artists, [name]));
        return best;
    }
}
