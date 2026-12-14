namespace PocketMusic.Core.Acquisition.Discography;

/// <summary>
/// The catalog of one source for an artist without MusicBrainz.
/// </summary>
/// <param name="Source">
/// The ID of the source: <c>YouTubeMusic</c>, <c>Bandcamp</c>, <c>SoundCloud</c>.
/// </param>
/// <param name="Releases">
/// The releases it gave.
/// </param>
/// <param name="Failed">
/// Whether the source did not answer: the page then shows a part of the catalog.
/// </param>
public sealed record SourceCatalog(string Source, IReadOnlyList<CatalogRelease> Releases, bool Failed = false);

/// <summary>
/// Joins the catalogs of the sources of an artist, and completes them with MusicBrainz when it knows the artist. Between the sources one
/// release is one card with every source that knows it. Releases are one when their normalized titles are equal, their years at most one
/// apart and their numbers of tracks at most one apart (each only when both catalogs tell it). Titles that are equal only without «Deluxe»
/// or «Remastered» are not joined: both are marked «Проверьте издание».
/// </summary>
public static class CatalogMerge
{
    /// <summary>
    /// Joins the catalogs.
    /// </summary>
    /// <param name="catalogs">
    /// The catalogs in the order of the sources: the release of the first source that has it is the face of the card.
    /// </param>
    /// <returns>
    /// The releases, with their sources.
    /// </returns>
    public static IReadOnlyList<CatalogRelease> Merge(IEnumerable<SourceCatalog> catalogs)
    {
        var merged = new List<CatalogRelease>();
        foreach (var catalog in catalogs)
        {
            foreach (var release in catalog.Releases)
            {
                var index = merged.FindIndex(m => !m.KnownSources.Contains(catalog.Source) && Same(m, release));
                if (index >= 0)
                {
                    merged[index] = merged[index] with
                    {
                        KnownSources = [.. merged[index].KnownSources, catalog.Source],
                        Alternates = [.. merged[index].Alternates, release],
                        TrackCount = merged[index].TrackCount ?? release.TrackCount,
                    };
                    continue;
                }

                merged.Add(release with { KnownSources = [catalog.Source] });
            }
        }

        // A title that matches another catalog only without the note of the edition may be another edition: the owner checks it.
        var fuzzy = merged.GroupBy(r => DiscographyMatching.AlbumKey(r.Title), StringComparer.Ordinal)
            .Where(g => g.Select(r => DiscographyMatching.ExactKey(r.Title)).Distinct(StringComparer.Ordinal).Count() > 1 &&
                g.SelectMany(r => r.KnownSources).Distinct(StringComparer.Ordinal).Count() > 1)
            .SelectMany(g => g).ToHashSet();
        return merged.Select(r => fuzzy.Contains(r) ? r with { CheckEdition = true } : r).ToList();
    }

    /// <summary>
    /// Completes the releases the sources gave with the catalog of MusicBrainz: a release group takes the place of the releases with its
    /// title and keeps their IDs and picture, and a release MusicBrainz does not know stays.
    /// </summary>
    /// <param name="musicBrainz">
    /// The catalog of MusicBrainz.
    /// </param>
    /// <param name="shown">
    /// The releases of the sources.
    /// </param>
    /// <returns>
    /// One catalog.
    /// </returns>
    public static ArtistCatalog Complete(ArtistCatalog musicBrainz, IReadOnlyList<CatalogRelease> shown)
    {
        var releases = musicBrainz.Releases.ToList();
        var rest = new List<CatalogRelease>();
        foreach (var release in shown)
        {
            var key = DiscographyMatching.ExactKey(release.Title);
            // An album and its single often share the title: the group of the same category comes first, then the nearest year.
            var same = key.Length == 0 ? -1 : Enumerable.Range(0, musicBrainz.Releases.Count)
                .Where(i => DiscographyMatching.ExactKey(releases[i].Title) == key)
                .OrderBy(i => (releases[i].Category & release.Category) == 0)
                .ThenBy(i => Math.Abs((releases[i].Year ?? 0) - (release.Year ?? releases[i].Year ?? 0)))
                .DefaultIfEmpty(-1).First();
            if (same < 0)
            {
                rest.Add(release);
                continue;
            }

            releases[same] = releases[same] with
            {
                Aliases = [.. releases[same].Aliases, .. release.AllIds, .. release.Alternates.SelectMany(a => a.AllIds)],
                CoverUrl = releases[same].CoverUrl ?? release.CoverUrl,
            };
        }

        return musicBrainz with { Releases = [.. releases, .. rest], Total = musicBrainz.Total + rest.Count };
    }

    /// <summary>
    /// Tells whether two releases of two catalogs are one release.
    /// </summary>
    /// <param name="a">
    /// A release.
    /// </param>
    /// <param name="b">
    /// A release of another catalog.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the titles are equal and the year and the number of tracks agree where both are known.
    /// </returns>
    public static bool Same(CatalogRelease a, CatalogRelease b)
    {
        if (DiscographyMatching.ExactKey(a.Title) is not { Length: > 0 } key || key != DiscographyMatching.ExactKey(b.Title))
            return false;
        if (a.Year is { } first && b.Year is { } second && Math.Abs(first - second) > 1)
            return false;
        return a.TrackCount is not { } left || b.TrackCount is not { } right || Math.Abs(left - right) <= 1;
    }
}
