using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Search.Online;

/// <summary>
/// Collects the results of a search into cards that stay under the finger. The first snapshot orders cards by rank; every later one
/// only appends new cards at the end of their section and adds copies to «Другие копии». A card shown once keeps its identity and its
/// primary copy; a better copy that comes later is only marked.
/// </summary>
public sealed class OnlineResultsBuilder
{
    private sealed class Cluster(string id, NormalizedCopy first)
    {
        public string Id { get; } = id;
        public List<NormalizedCopy> Copies { get; } = [first];
        public NormalizedCopy Primary { get; set; } = first;
        public bool Frozen { get; set; }
        public bool HasBetter { get; set; }
    }

    private readonly long _sequence;
    private readonly string _query;
    private readonly List<Cluster> _clusters = [];
    private readonly List<RawResult> _albums = [];
    private readonly List<RawResult> _artists = [];
    private readonly Dictionary<string, SourceState> _sources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, OwnedMark> _owned = new(StringComparer.Ordinal);
    private bool _published;
    private int _next;

    /// <summary>
    /// Starts the results of one search.
    /// </summary>
    /// <param name="sequence">
    /// The number of the search.
    /// </param>
    /// <param name="query">
    /// The searched text.
    /// </param>
    public OnlineResultsBuilder(long sequence, string query)
    {
        _sequence = sequence;
        _query = query;
    }

    /// <summary>
    /// Whether a card, an album or an artist was added.
    /// </summary>
    public bool HasCards => _clusters.Count > 0 || _albums.Count > 0 || _artists.Count > 0;

    /// <summary>
    /// Sets the state of a source.
    /// </summary>
    /// <param name="state">
    /// The state.
    /// </param>
    public void SetSource(SourceState state) => _sources[state.Name] = state;

    /// <summary>
    /// Sets the mark «есть» of a card.
    /// </summary>
    /// <param name="key">
    /// The cluster ID of a track card, or the reference of an album or artist.
    /// </param>
    /// <param name="mark">
    /// The mark.
    /// </param>
    public void SetOwned(string key, OwnedMark mark) => _owned[key] = mark;

    /// <summary>
    /// Adds one result.
    /// </summary>
    /// <param name="raw">
    /// The result.
    /// </param>
    /// <param name="mbid">
    /// The MBID of the recording from a remembered MusicBrainz answer, if one names it.
    /// </param>
    /// <returns>
    /// The key of the card the result went to, or <see langword="null"/> when it was already there.
    /// </returns>
    public string? Add(RawResult raw, string? mbid = null)
    {
        switch (raw.Kind)
        {
            case RawKind.Artist:
                return _artists.Any(a => a.Ref == raw.Ref) ? null : Remember(_artists, raw);
            case RawKind.Album:
                return _albums.Any(a => a.Ref == raw.Ref) ? null : Remember(_albums, raw);
        }

        if (_clusters.Any(c => c.Copies.Any(x => x.Ref == raw.Ref)))
            return null;
        var copy = ResultNormalizer.Normalize(raw) with { Mbid = mbid };
        var cluster = _clusters.FirstOrDefault(c => RecordingClusterer.SameRecording(c.Primary, copy));
        if (cluster is null)
        {
            cluster = new Cluster("c" + _next++, copy);
            _clusters.Add(cluster);
            return cluster.Id;
        }

        cluster.Copies.Add(copy);
        var better = CopyRanking.Instance.Compare(CopyRanking.Of(copy.Raw), CopyRanking.Of(cluster.Primary.Raw)) < 0;
        if (!cluster.Frozen)
        {
            if (better)
                cluster.Primary = copy;
        }
        else if (cluster.Primary.Raw.Restriction != SourceRestriction.None && copy.Raw.Restriction == SourceRestriction.None)
        {
            // A shown card whose copy cannot be had without an account takes the first copy that can: the card keeps its place and
            // its identity, and «Скачать» and «Послушать фрагмент» act on a copy that works.
            cluster.Primary = copy;
        }
        else if (better)
        {
            cluster.HasBetter = true;
        }

        return cluster.Id;
    }

    /// <summary>
    /// Takes a snapshot, which counts as shown: cards in it are frozen.
    /// </summary>
    /// <returns>
    /// The snapshot.
    /// </returns>
    public OnlineResults Publish()
    {
        if (!_published && _clusters.Count > 0)
        {
            // The first portion with cards is ordered (stable: the order of the source decides between equals); later ones only append.
            // A snapshot without cards (the sources are asked) shows nothing to keep still, so it does not close the first portion.
            var typical = CardOrder.Typical(_clusters.Select(c => c.Primary));
            var ordered = _clusters.Select((c, i) => (c, i))
                .OrderBy(x => CardOrder.IsMix(x.c.Primary, typical) ? 1 : 0)
                // A copy that cannot be had without an account is shown, muted, after the others.
                .ThenBy(x => x.c.Primary.Raw.Restriction == SourceRestriction.None ? 0 : 1)
                .ThenByDescending(x => CardOrder.Tier(x.c.Primary))
                .ThenByDescending(x => CardOrder.Relevance(_query, x.c.Primary))
                .ThenBy(x => x.i)
                .Select(x => x.c).ToList();
            _clusters.Clear();
            _clusters.AddRange(ordered);
            _published = true;
        }

        foreach (var cluster in _clusters)
            cluster.Frozen = true;
        var cards = _clusters.Select(c => new TrackCard(
            c.Id,
            c.Primary,
            c.Copies.Where(x => x != c.Primary).OrderBy(x => CopyRanking.Of(x.Raw), CopyRanking.Instance).ToList(),
            c.HasBetter,
            _owned.GetValueOrDefault(c.Id, OwnedMark.None))).ToList();
        return new OnlineResults(
            _sequence,
            _query,
            _artists.Select(a => new ArtistCard(a, _owned.GetValueOrDefault(a.Ref, OwnedMark.None))).ToList(),
            _albums.Select(a => new AlbumCard(a, _owned.GetValueOrDefault(a.Ref, OwnedMark.None))).ToList(),
            cards,
            _sources.Values.OrderBy(s => s.Name, StringComparer.Ordinal).ToList());
    }

    private static string Remember(List<RawResult> list, RawResult raw)
    {
        list.Add(raw);
        return raw.Ref;
    }
}
