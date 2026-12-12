namespace PocketMusic.Core.Recommendations.Ranking;

/// <summary>
/// The share of the new in a radio: of every ten tracks about as many are new as the slider says, spread evenly, and at least half of them come
/// from outside the collection while there are candidates, also when the collection itself has more new tracks than the slider asks for. A place
/// nobody of its kind can take goes to the next kind: an unheard track of the collection instead of a network track, then a familiar one.
/// </summary>
internal sealed class NoveltyShare
{
    /// <summary>
    /// How many tracks the share is counted over.
    /// </summary>
    internal const int Window = 10;

    private readonly double _share;
    private readonly bool _fromCollection;
    private readonly List<(bool New, bool Network)> _recent;

    /// <summary>
    /// Begins to count.
    /// </summary>
    /// <param name="share">
    /// The slider, 0 to 1.
    /// </param>
    /// <param name="recent">
    /// The tracks of the radio so far, the latest last.
    /// </param>
    /// <param name="fromCollection">
    /// The first track has to be one of the collection: a radio starts without waiting for a network.
    /// </param>
    internal NoveltyShare(double share, IEnumerable<(bool New, bool Network)> recent, bool fromCollection = false)
    {
        (_share, _fromCollection, _recent) = (share, fromCollection, [.. recent.TakeLast(Window - 1)]);
        Placed = 0;
    }

    private int Placed { get; set; }

    /// <summary>
    /// The kinds of tracks for the next place, the wanted one first.
    /// </summary>
    internal IReadOnlyList<Func<RankedTrack, bool>> Next()
    {
        Func<RankedTrack, bool> network = t => t.Track.Network, own = t => !t.Track.Network && t.Track.IsNew, familiar = t => !t.Track.IsNew;
        var fresh = _recent.Count(t => t.New);
        var target = Math.Round((_recent.Count + 1) * _share, MidpointRounding.AwayFromZero);
        var wanted = target > fresh;
        if (_fromCollection && Placed == 0)
        {
            return wanted ? [own, familiar] : [familiar, own];
        }

        return (IsNetworkDue(target, _recent.Count(t => t.Network)), wanted) switch
        {
            (true, true) => [network, own, familiar],
            (true, false) => [network, familiar, own],
            (false, true) => [own, network, familiar],
            _ => [familiar, own, network],
        };
    }

    /// <summary>
    /// Takes note of the track that got the place.
    /// </summary>
    internal void Add(TrackCandidate track)
    {
        Placed++;
        _recent.Add((track.IsNew, track.Network));
        if (_recent.Count >= Window)
        {
            _recent.RemoveAt(0);
        }
    }

    /// <summary>
    /// Whether the next track has to come from the network for them to be at least half of the new.
    /// </summary>
    /// <param name="target">
    /// How many tracks have to be new, this one counted. What the collection gives beyond it takes nothing from the network.
    /// </param>
    /// <param name="network">
    /// How many are from the network so far.
    /// </param>
    /// <returns>
    /// <see langword="true"/> while they are behind.
    /// </returns>
    internal static bool IsNetworkDue(double target, int network) => Math.Ceiling(target / 2) > network;
}
