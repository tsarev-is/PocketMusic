using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Search.Online;

/// <summary>
/// The filters of the results of «Найти и скачать»: «Источник», «Формат» and «Только полный альбом». They apply to what came and never
/// send a request.
/// </summary>
/// <param name="Source">
/// The ID of the chosen source, or <see langword="null"/>.
/// </param>
/// <param name="Format">
/// The chosen format family («MP3», «AAC», «Opus», «FLAC»...), or <see langword="null"/>.
/// </param>
/// <param name="FullAlbumOnly">
/// Whether only albums that a source has in full stay.
/// </param>
public sealed record ResultFilter(string? Source = null, string? Format = null, bool FullAlbumOnly = false)
{
    /// <summary>
    /// No filter.
    /// </summary>
    public static ResultFilter None { get; } = new();

    /// <summary>
    /// Whether something is chosen: «Сбросить» is shown.
    /// </summary>
    public bool Active => Source is not null || Format is not null || FullAlbumOnly;

    /// <summary>
    /// Gets the family of a format the chip «Формат» offers.
    /// </summary>
    /// <param name="format">
    /// The format of a copy.
    /// </param>
    /// <returns>
    /// «MP3», «AAC», «Opus», «FLAC», «Vorbis» or the codec in capitals; <see langword="null"/> when it is not known.
    /// </returns>
    public static string? FamilyOf(AudioFormat? format) => format?.Codec.Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        "mp3" => "MP3",
        "aac" or "m4a" or "mp4a" or "mp4a.40.2" => "AAC",
        "opus" => "Opus",
        "flac" => "FLAC",
        "vorbis" or "ogg" => "Vorbis",
        var other => other.ToUpperInvariant(),
    };

    /// <summary>
    /// Gets the sources that the results have, for the list of the chip «Источник».
    /// </summary>
    /// <param name="results">
    /// The results.
    /// </param>
    /// <returns>
    /// The IDs of the sources in the order of their first result.
    /// </returns>
    public static IReadOnlyList<string> SourcesOf(OnlineResults results) =>
        results.Tracks.SelectMany(t => t.Copies).Select(c => c.Raw.Source)
            .Concat(results.Albums.SelectMany(a => a.AllSources).Select(a => a.Source))
            .Concat(results.Artists.SelectMany(a => a.AllSources).Select(a => a.Source))
            .Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// Gets the format families that the copies have, for the list of the chip «Формат».
    /// </summary>
    /// <param name="results">
    /// The results.
    /// </param>
    /// <returns>
    /// The families in the order of their first copy.
    /// </returns>
    public static IReadOnlyList<string> FormatsOf(OnlineResults results) =>
        results.Tracks.SelectMany(t => t.Copies).Select(c => FamilyOf(c.Raw.Format))
            .Concat(results.Albums.SelectMany(a => a.AllSources).Select(a => FamilyOf(a.Format)))
            .OfType<string>().Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// Applies the filter to the results that came.
    /// </summary>
    /// <param name="results">
    /// The results.
    /// </param>
    /// <returns>
    /// The results that fit: a track card keeps only if it has a copy that fits and shows the best such copy; an album keeps if one of its
    /// sources fits; an artist keeps if found in the chosen source. «Только полный альбом» leaves only albums that one source has in full.
    /// </returns>
    public OnlineResults Apply(OnlineResults results)
    {
        if (!Active)
            return results;
        var tracks = FullAlbumOnly ? [] : results.Tracks.Select(Fit).OfType<TrackCard>().ToList();
        // The source, the format and the fullness hold for one copy of the album, not each for another.
        var albums = results.Albums.Where(a => a.AllSources.Any(s => Fits(s) && (!FullAlbumOnly || a.Total is > 0 && s.TrackCount >= a.Total))).ToList();
        var artists = FullAlbumOnly || Format is not null ? [] : results.Artists.Where(a => a.AllSources.Any(r => Source is null || r.Source == Source)).ToList();
        return results with { Tracks = tracks, Albums = albums, Artists = artists };
    }

    private bool Fits(RawResult raw) =>
        (Source is null || raw.Source == Source) && (Format is null || string.Equals(FamilyOf(raw.Format), Format, StringComparison.Ordinal));

    // The card shows the best copy that fits. A marked copy can lead the card when it is the only one that fits.
    private TrackCard? Fit(TrackCard card)
    {
        var best = card.Copies.Where(c => Fits(c.Raw))
            .OrderBy(c => c.Raw.CopyOrigin is not null).ThenBy(c => CopyRanking.Of(c.Raw), CopyRanking.Instance).FirstOrDefault();
        if (best is null)
            return null;
        if (ReferenceEquals(best, card.Primary))
            return card with { HasBetterCopy = false };
        return card with
        {
            Primary = best,
            Alternatives = card.Copies.Where(c => !ReferenceEquals(c, best))
                .OrderBy(c => c.Raw.CopyOrigin is not null).ThenBy(c => CopyRanking.Of(c.Raw), CopyRanking.Instance).ToList(),
            HasBetterCopy = false,
        };
    }
}

/// <summary>
/// Chooses the copy that «Послушать фрагмент» plays.
/// </summary>
public static class PreviewChoice
{
    /// <summary>
    /// Gets the copy of a card that has a fragment: the copy the card shows, or, when it has none (Soulseek), the best other copy
    /// of the card that has one, by the order of stage 2.
    /// </summary>
    /// <param name="card">
    /// The card.
    /// </param>
    /// <param name="canPreview">
    /// Tells whether a copy has a fragment.
    /// </param>
    /// <returns>
    /// The copy, or <see langword="null"/> when no copy of the card has a fragment: «Послушать фрагмент» is not shown.
    /// </returns>
    public static NormalizedCopy? CopyFor(TrackCard card, Func<NormalizedCopy, bool> canPreview) =>
        canPreview(card.Primary) ? card.Primary : card.Alternatives.FirstOrDefault(canPreview);
}
