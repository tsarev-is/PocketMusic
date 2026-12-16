namespace PocketMusic.Core.Recommendations.Facets;

/// <summary>
/// The constants of the sound in the recommendations. Two different tracks have a median cosine of 0.41 and
/// at most 0.76.
/// </summary>
internal static class FacetTuning
{
    /// <summary>
    /// The numbers of facets.
    /// </summary>
    internal const int Fewest = 4, Most = 24;

    /// <summary>
    /// So many listens at the usual shares stand beside the real ones of a moment.
    /// </summary>
    internal const double ContextSmoothing = 5;

    /// <summary>
    /// The neighbours whose reception tells about a track.
    /// </summary>
    internal const int Neighbours = 20;

    /// <summary>
    /// How many of the refused recordings nearest to a track make it sound like them, and the latest refusals that are looked at.
    /// </summary>
    internal const int RefusedNeighbours = 3, MostRefused = 300;

    /// <summary>
    /// From this cosine on a track is named as the one the other sounds like.
    /// </summary>
    internal const double Alike = 0.5;

    /// <summary>
    /// From this cosine on a track belongs to a radio without any connection of the artists or the styles.
    /// </summary>
    internal const double Related = 0.55;

    /// <summary>
    /// From this affinity on, with a signal of its own, a track may be named in «Похоже по звучанию».
    /// </summary>
    internal const double LovedAffinity = 0.7;

    /// <summary>
    /// From this cosine of the middles on a facet is the one of yesterday.
    /// </summary>
    internal const double SameFacet = 0.8;

    /// <summary>
    /// From this cosine of the middles on a facet too small for a mix gives its tracks of one family to the mix of that family; a farther one leaves them out.
    /// </summary>
    internal const double SameKind = 0.5;

    /// <summary>
    /// «Моё радио»: every facet with more than this share gets a place among so many tracks.
    /// </summary>
    internal const double SmallestShare = 0.05;

    /// <inheritdoc cref="SmallestShare"/>
    internal const int Window = 20;

    /// <summary>
    /// How far the seed of a radio moves to what was accepted and away from what was skipped.
    /// </summary>
    internal const double SeedShare = 0.7, AcceptedShare = 0.3, SkippedShare = 0.15;

    /// <summary>
    /// The share of the latest accepted track in the sound of the session.
    /// </summary>
    internal const double SessionShare = 0.3;
}
