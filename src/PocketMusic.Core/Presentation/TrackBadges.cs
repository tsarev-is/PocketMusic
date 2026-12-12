using PocketMusic.Core.Text;

namespace PocketMusic.Core.Presentation;

/// <summary>
/// Selects track badges in display order from metadata and the date added.
/// </summary>
public static class TrackBadges
{
    /// <summary>
    /// Checks whether the addition date falls within the last fourteen days.
    /// </summary>
    public static bool IsNew(DateTimeOffset addedAt, DateTimeOffset now) =>
        addedAt <= now && now - addedAt < TimeSpan.FromDays(14);

    /// <summary>
    /// Returns up to three badges ordered by version, format, lyrics and recency.
    /// </summary>
    public static IReadOnlyList<string> Compute(string? version, string? codec, int bitrateKbps,
        bool hasSyncedLyrics, DateTimeOffset addedAt, DateTimeOffset now)
    {
        List<string> badges = [];
        if (!string.IsNullOrWhiteSpace(version)) badges.Add(version);
        var format = codec?.Trim().ToUpperInvariant();
        if (format is "FLAC" or "ALAC" or "WAV" or "WAVE" or "PCM" or "AIFF" or "APE" or "WAVPACK" or "WV" or "TTA")
            badges.Add("FLAC");
        else if (!string.IsNullOrEmpty(format) && bitrateKbps > 0)
        {
            bool preferred = format switch
            {
                "MP3" or "AAC" => bitrateKbps >= BadgeTuning.PreferredMp3AacKbps,
                "OPUS" => bitrateKbps >= BadgeTuning.PreferredOpusKbps,
                _ => false
            };
            if (!preferred) badges.Add(TextFormat.Number(bitrateKbps));
        }
        if (hasSyncedLyrics) badges.Add("♪");
        if (IsNew(addedAt, now) && badges.Count < 3) badges.Add("•");
        return badges;
    }
}
