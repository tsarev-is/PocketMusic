using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Search.Online;

/// <summary>
/// Collects the results of a search into cards that stay under the finger. The first snapshot orders cards by rank; every later one
/// only appends new cards at the end of their section and adds copies to «Другие копии». A card shown once keeps its identity and its
/// primary copy while it is available and has no download failure. A better copy that comes later is only marked.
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
        public BetterCopyReason Reason { get; set; }
    }

    private sealed class Group(RawResult first)
    {
        public RawResult First { get; } = first;
        public List<RawResult> Sources { get; } = [first];
        public IReadOnlyList<ArtistCard>? ArtistCards { get; set; }
    }

    private readonly long _sequence;
    private readonly string _query;
    private readonly SearchCopyOrigin? _openedFrom;
    private readonly List<Cluster> _clusters = [];
    private readonly HashSet<string> _trackRefs = new(StringComparer.Ordinal);
    private readonly List<Group> _albums = [];
    private readonly List<Group> _artists = [];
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
    /// <param name="openedFrom">
    /// The copy that prompted the search, when one is known.
    /// </param>
    public OnlineResultsBuilder(long sequence, string query, SearchCopyOrigin? openedFrom = null)
    {
        _sequence = sequence;
        _query = query;
        _openedFrom = openedFrom;
    }

    /// <summary>
    /// The names of the artists the phone knows: two sources may write one artist in two ways. <see langword="null"/> until they are read.
    /// </summary>
    internal Sources.ArtistNames? Names { get; set; }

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
    public string? Add(RawResult raw, string? mbid = null) => Add(raw, mbid, null);

    /// <summary>
    /// Adds one result with what a remembered MusicBrainz answer tells about its recording.
    /// </summary>
    /// <param name="raw">
    /// The result.
    /// </param>
    /// <param name="mbid">
    /// The MBID of the recording, if a remembered answer names it.
    /// </param>
    /// <param name="canonicalMs">
    /// The duration of the recording in MusicBrainz, if known: a copy more than 15 % off is marked «длительность отличается» and is not
    /// taken into a card by the MBID.
    /// </param>
    /// <returns>
    /// The key of the card the result went to, or <see langword="null"/> when it was already there.
    /// </returns>
    public string? Add(RawResult raw, string? mbid, long? canonicalMs)
    {
        switch (raw.Kind)
        {
            case RawKind.Artist:
                return AddArtist(raw);
            case RawKind.Album:
                return AddAlbum(raw);
        }

        if (ContainsTrack(raw.Ref))
            return null;
        return AddTrack(ResultNormalizer.Normalize(raw).WithIdentity(mbid, canonicalMs));
    }

    internal bool ContainsTrack(string reference) => _trackRefs.Contains(reference);

    internal string AddTrack(NormalizedCopy copy)
    {
        _trackRefs.Add(copy.Ref);
        // Around the recording of MusicBrainz when one is known; otherwise greedily, to the card whose copy is closest by stage 1.
        var cluster = (copy.Mbid is not null ? _clusters.FirstOrDefault(c => c.Copies.Any(x => x.Mbid == copy.Mbid && x.Version == copy.Version)) : null)
            // A copy joins a card only when it is the same recording as every copy of the card, not only its face: a chain of close
            // durations does not drift into another recording.
            ?? _clusters.Where(c => c.Copies.All(x => RecordingClusterer.SameRecording(x, copy)))
                .Select(c => (Cluster: c, Identity: RecordingClusterer.Identity(c.Primary, copy)))
                .OrderByDescending(x => x.Identity).Select(x => x.Cluster).FirstOrDefault();
        if (cluster is null)
        {
            cluster = new Cluster("c" + _next++, copy);
            _clusters.Add(cluster);
            return cluster.Id;
        }

        cluster.Copies.Add(copy);
        if (copy.Raw.CopyOrigin is not null)
            return cluster.Id;
        var better = CopyRanking.Instance.Compare(CopyRanking.Of(copy.Raw), CopyRanking.Of(cluster.Primary.Raw)) < 0;
        if (cluster.Primary.Raw.CopyOrigin is not null)
        {
            cluster.Primary = copy;
        }
        else if (!cluster.Frozen)
        {
            if (better)
                cluster.Primary = copy;
        }
        else if (CopyRanking.Unavailable(cluster.Primary.Raw) && !CopyRanking.Unavailable(copy.Raw))
        {
            // A shown card whose copy cannot be had without an account takes the first copy that can: the card keeps its place and
            // its identity, and «Скачать» and «Послушать фрагмент» act on a copy that works.
            cluster.Primary = copy;
        }
        else if (better && CopyRanking.ReasonOf(CopyRanking.Of(copy.Raw), CopyRanking.Of(cluster.Primary.Raw)) is var reason and not BetterCopyReason.None)
        {
            // The label names why by what the sources declared; officiality wins over quality when a later copy is both.
            cluster.HasBetter = true;
            if (cluster.Reason != BetterCopyReason.Officiality)
                cluster.Reason = reason;
        }

        return cluster.Id;
    }

    internal void SetArtistCards(string key, IReadOnlyList<ArtistCard> cards)
    {
        var group = _artists.Single(g => g.First.Ref == key);
        group.ArtistCards ??= cards;
    }

    private string? AddArtist(RawResult raw)
    {
        if (_artists.Any(g => g.Sources.Any(a => a.Ref == raw.Ref)))
            return null;
        // One artist is one row, whatever sources found it; a label stays apart from an artist of the same name.
        if (_artists.FirstOrDefault(g => g.First.IsLabel == raw.IsLabel && g.Sources.All(a => a.Source != raw.Source) && SameName(g.First.Title, raw.Title)) is { } group)
        {
            group.Sources.Add(raw);
            return group.First.Ref;
        }

        _artists.Add(new Group(raw));
        return raw.Ref;
    }

    private string? AddAlbum(RawResult raw)
    {
        if (_albums.Any(g => g.Sources.Any(a => a.Ref == raw.Ref)))
            return null;
        // One edition is one card with every source that has it: the same artist, the same title, and a year at most one apart.
        if (_albums.FirstOrDefault(g => SameEdition(g.First, raw)) is { } group)
        {
            group.Sources.Add(raw);
            return group.First.Ref;
        }

        _albums.Add(new Group(raw));
        return raw.Ref;
    }

    private bool SameEdition(RawResult a, RawResult b)
    {
        // Two releases of one site with the same title are two editions; two folders of peers are copies of one.
        if (a.Source == b.Source && (a.FilePath is null || b.FilePath is null))
            return false;
        if (TextNormalizer.Normalize(a.Title) != TextNormalizer.Normalize(b.Title))
            return false;
        if (a.Year is { } first && b.Year is { } second && Math.Abs(first - second) > 1)
            return false;
        return a.Artists.Count == 0 || b.Artists.Count == 0 || a.Artists.Any(x => b.Artists.Any(y => SameName(x, y)));
    }

    private bool SameName(string a, string b)
    {
        var left = TextNormalizer.Normalize(a);
        if (left.Length == 0)
            return false;
        return left == TextNormalizer.Normalize(b) || TranslitKey.Compute(a) is { Length: > 0 } key && key == TranslitKey.Compute(b) || Names?.Same(a, b) == true;
    }

    private static int? TotalOf(Group group)
    {
        // The edition has as many tracks as its official release says. Without an official release nothing tells how many tracks the
        // edition has: a folder of 11 files is not «11/11».
        var official = group.Sources.Where(s => s.Officiality >= Officiality.Release && s.TrackCount is > 0).Select(s => s.TrackCount!.Value).ToList();
        return official.Count > 0 ? official.Max() : null;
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
            c.Copies.Where(x => x != c.Primary).OrderBy(x => x.Raw.CopyOrigin is not null).ThenBy(x => CopyRanking.Of(x.Raw), CopyRanking.Instance).ToList(),
            c.HasBetter,
            _owned.GetValueOrDefault(c.Id, OwnedMark.None))
        {
            BetterReason = c.Reason,
        }).ToList();
        var artists = new List<ArtistCard>();
        foreach (var group in _artists)
        {
            var others = group.Sources.Skip(1).ToList();
            var rows = group.ArtistCards ?? [new ArtistCard(group.First, _owned.GetValueOrDefault(group.First.Ref, OwnedMark.None))];
            artists.AddRange(rows.Select(card => card with { Others = others }));
        }

        return new OnlineResults(
            _sequence,
            _query,
            artists,
            _albums.Select(Album).ToList(),
            cards,
            _sources.Values.OrderBy(s => s.Name, StringComparer.Ordinal).ToList()) { OpenedFrom = _openedFrom };
    }

    private AlbumCard Album(Group group)
    {
        var sources = group.Sources.OrderBy(copy => copy.CopyOrigin is not null).ToList();
        return new AlbumCard(sources[0], _owned.GetValueOrDefault(group.First.Ref, OwnedMark.None))
        {
            Sources = sources.Count > 1 ? sources : [],
            Total = TotalOf(group),
            InitialRef = sources[0].Ref != group.First.Ref ? group.First.Ref : null,
        };
    }
}

/// <summary>
/// One of several artists of MusicBrainz with the same name.
/// </summary>
/// <param name="Mbid">
/// The MBID.
/// </param>
/// <param name="Detail">
/// The disambiguation the row shows after the type: the country, the years and the note.
/// </param>
/// <param name="Type">
/// The type as MusicBrainz names it; the row shows it in the language of the interface.
/// </param>
public sealed record ArtistIdentityChoice(string Mbid, string Detail, string? Type = null);
