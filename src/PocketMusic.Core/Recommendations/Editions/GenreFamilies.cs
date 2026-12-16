using Microsoft.Data.Sqlite;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Facets;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Ranking;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// The kind of music a mix keeps to. A mix holds tracks of one family only; the sound chooses among them.
/// </summary>
internal enum GenreFamily
{
    /// <summary>
    /// Nothing tells the family, or what tells it disagrees.
    /// </summary>
    Unknown,

    /// <summary>
    /// Hip hop and rap.
    /// </summary>
    HipHop,

    /// <summary>
    /// Electronic music.
    /// </summary>
    Electronic,

    /// <summary>
    /// Rock and metal.
    /// </summary>
    Rock,

    /// <summary>
    /// Pop.
    /// </summary>
    Pop,

    /// <summary>
    /// Classical music.
    /// </summary>
    Classical,

    /// <summary>
    /// Jazz.
    /// </summary>
    Jazz,

    /// <summary>
    /// Folk, country and the music of the world.
    /// </summary>
    Folk,

    /// <summary>
    /// What belongs to none of the others: blues, soul, soundtracks and the like.
    /// </summary>
    Other,
}

/// <summary>
/// The family of a recording, from what tells it now: its own genre tags first, then the styles the sound model heard in it, and only when neither
/// tells anything, the family nearly all the other recordings of its artist have. Tags that disagree, and styles that disagree with them or among
/// themselves, leave the recording <see cref="GenreFamily.Unknown"/>. Nothing is stored: a changed tag or a new model takes effect at once.
/// </summary>
internal static class GenreFamilies
{
    /// <summary>
    /// The styles of one family the model heard weigh at least so much together when it names the family.
    /// </summary>
    internal const double LeastScore = 0.15;

    /// <summary>
    /// And at least so many times more than those of any other family.
    /// </summary>
    internal const double Lead = 2;

    /// <summary>
    /// An artist lends its family to a recording nothing else tells about when at least so many of its recordings tell their family ...
    /// </summary>
    internal const int ArtistRecordings = 3;

    /// <summary>
    /// ... and at least this share of them, or of the weight of its connections for an artist outside the collection, agrees.
    /// </summary>
    internal const double Agreement = 0.8;

    private static readonly Dictionary<string, GenreFamily> Parents = new(StringComparer.Ordinal)
    {
        ["Hip Hop"] = GenreFamily.HipHop,
        ["Electronic"] = GenreFamily.Electronic,
        ["Rock"] = GenreFamily.Rock,
        ["Pop"] = GenreFamily.Pop,
        ["Classical"] = GenreFamily.Classical,
        ["Jazz"] = GenreFamily.Jazz,
        ["Folk, World, & Country"] = GenreFamily.Folk,
        ["Latin"] = GenreFamily.Folk,
        ["Reggae"] = GenreFamily.Folk,
        ["Blues"] = GenreFamily.Other,
        ["Funk / Soul"] = GenreFamily.Other,
        ["Stage & Screen"] = GenreFamily.Other,
        ["Non-Music"] = GenreFamily.Other,
        ["Children's"] = GenreFamily.Other,
        ["Brass & Military"] = GenreFamily.Other,
    };

    // The styles Discogs files under a parent of another sound; the whole label is matched before its parent.
    private static readonly Dictionary<string, GenreFamily> Labels = new(StringComparer.Ordinal)
    {
        ["Hip Hop---Trip Hop"] = GenreFamily.Electronic,
        ["Hip Hop---Bass Music"] = GenreFamily.Electronic,
        ["Electronic---Grime"] = GenreFamily.HipHop,
    };

    // Names of tags beside those of Discogs. A specific one names a style, a broad one only the kind of music: when the tags of a recording
    // disagree, the specific ones speak.
    private static readonly (string Name, GenreFamily Family, bool Specific)[] Names =
    [
        ("hip hop", GenreFamily.HipHop, false), ("hiphop", GenreFamily.HipHop, false), ("хип хоп", GenreFamily.HipHop, false), ("хипхоп", GenreFamily.HipHop, false),
        ("rap", GenreFamily.HipHop, true), ("рэп", GenreFamily.HipHop, true), ("реп", GenreFamily.HipHop, true), ("trap", GenreFamily.HipHop, true),
        ("трэп", GenreFamily.HipHop, true), ("drill", GenreFamily.HipHop, true), ("дрилл", GenreFamily.HipHop, true), ("grime", GenreFamily.HipHop, true),
        ("грайм", GenreFamily.HipHop, true), ("phonk", GenreFamily.HipHop, true), ("фонк", GenreFamily.HipHop, true),
        ("electronic", GenreFamily.Electronic, false), ("electronica", GenreFamily.Electronic, false), ("электроника", GenreFamily.Electronic, false),
        ("электронная", GenreFamily.Electronic, false), ("электронная музыка", GenreFamily.Electronic, false), ("dance", GenreFamily.Electronic, false),
        ("танцевальная", GenreFamily.Electronic, false), ("dubstep", GenreFamily.Electronic, true), ("дабстеп", GenreFamily.Electronic, true),
        ("techno", GenreFamily.Electronic, true), ("техно", GenreFamily.Electronic, true), ("house", GenreFamily.Electronic, true), ("хаус", GenreFamily.Electronic, true),
        ("trance", GenreFamily.Electronic, true), ("транс", GenreFamily.Electronic, true), ("drum and bass", GenreFamily.Electronic, true),
        ("drum n bass", GenreFamily.Electronic, true), ("drum bass", GenreFamily.Electronic, true), ("dnb", GenreFamily.Electronic, true),
        ("драм н бейс", GenreFamily.Electronic, true), ("edm", GenreFamily.Electronic, true), ("idm", GenreFamily.Electronic, true),
        ("trip hop", GenreFamily.Electronic, true), ("трип хоп", GenreFamily.Electronic, true), ("ambient", GenreFamily.Electronic, true),
        ("эмбиент", GenreFamily.Electronic, true), ("synthwave", GenreFamily.Electronic, true),
        ("rock", GenreFamily.Rock, false), ("рок", GenreFamily.Rock, false), ("metal", GenreFamily.Rock, true), ("метал", GenreFamily.Rock, true),
        ("металл", GenreFamily.Rock, true), ("punk", GenreFamily.Rock, true), ("панк", GenreFamily.Rock, true), ("grunge", GenreFamily.Rock, true),
        ("гранж", GenreFamily.Rock, true), ("post punk", GenreFamily.Rock, true), ("пост панк", GenreFamily.Rock, true),
        ("pop", GenreFamily.Pop, false), ("поп", GenreFamily.Pop, false), ("попса", GenreFamily.Pop, false), ("эстрада", GenreFamily.Pop, true),
        ("шансон", GenreFamily.Pop, true), ("k pop", GenreFamily.Pop, true), ("j pop", GenreFamily.Pop, true),
        ("classical", GenreFamily.Classical, false), ("classic", GenreFamily.Classical, false), ("классика", GenreFamily.Classical, false),
        ("классическая", GenreFamily.Classical, false), ("классическая музыка", GenreFamily.Classical, false), ("opera", GenreFamily.Classical, true),
        ("опера", GenreFamily.Classical, true), ("symphony", GenreFamily.Classical, true), ("симфоническая", GenreFamily.Classical, true),
        ("барокко", GenreFamily.Classical, true),
        ("jazz", GenreFamily.Jazz, false), ("джаз", GenreFamily.Jazz, false), ("свинг", GenreFamily.Jazz, true),
        ("folk", GenreFamily.Folk, false), ("фолк", GenreFamily.Folk, false), ("world", GenreFamily.Folk, false), ("world music", GenreFamily.Folk, false),
        ("народная", GenreFamily.Folk, false), ("народная музыка", GenreFamily.Folk, false), ("кантри", GenreFamily.Folk, true), ("регги", GenreFamily.Folk, true),
        ("авторская песня", GenreFamily.Folk, true), ("бардовская песня", GenreFamily.Folk, true),
        ("блюз", GenreFamily.Other, true), ("соул", GenreFamily.Other, true), ("фанк", GenreFamily.Other, true), ("r b", GenreFamily.Other, true),
        ("rnb", GenreFamily.Other, true),
    ];

    // Words that describe the form or the purpose of a recording and not its kind of music: alone in a tag they tell nothing, although Discogs files
    // some of them under one parent («Hip Hop---Instrumental»). The whole label of the model still names its parent.
    private static readonly string[] Neutral =
    [
        "instrumental", "instrumentals", "инструментал", "инструментальная", "vocal", "вокал", "ballad", "баллада", "experimental", "экспериментальная",
        "novelty", "parody", "theme", "score", "soundtrack", "саундтрек", "ost", "musical", "мюзикл", "light music", "acoustic", "акустика", "cover",
        "field recording", "dialogue", "monolog", "interview", "promotional", "religious", "political", "poetry", "educational", "education", "story",
        "spoken word", "radioplay", "audiobook", "comedy", "nursery rhymes", "abstract",
    ];

    private static readonly Lazy<Dictionary<string, (GenreFamily Family, bool Specific)?>> Tags = new(BuildTags);

    /// <summary>
    /// The family of a style the model names, by the whole label first and then by its parent.
    /// </summary>
    /// <param name="label">
    /// The label as Discogs writes it: <c>Hip Hop---Trap</c>.
    /// </param>
    /// <returns>
    /// The family, <see cref="GenreFamily.Unknown"/> for a label of no known parent.
    /// </returns>
    internal static GenreFamily OfLabel(string label) => Labels.TryGetValue(label, out var family) ? family
        : label.IndexOf("---", StringComparison.Ordinal) is >= 0 and var end && Parents.TryGetValue(label[..end], out var parent) ? parent : GenreFamily.Unknown;

    /// <summary>
    /// The family a genre tag names, and whether it names a style or only the kind of music.
    /// </summary>
    /// <param name="tag">
    /// The tag, normalized by <see cref="TextNormalizer.Normalize"/>.
    /// </param>
    /// <returns>
    /// The family, or <see langword="null"/> for a tag that names none or names a style of several families.
    /// </returns>
    internal static (GenreFamily Family, bool Specific)? OfTag(string tag)
    {
        if (Tags.Value.TryGetValue(tag, out var known))
        {
            return known;
        }

        // «русский рэп», «melodic dubstep»: the last word that names a family.
        foreach (var word in TextNormalizer.Words(tag).Reverse())
        {
            if (Tags.Value.TryGetValue(word, out var named) && named is not null)
            {
                return named;
            }
        }

        return null;
    }

    /// <summary>
    /// What a recording tells of its family by itself.
    /// </summary>
    /// <param name="tags">
    /// Its genre tags, normalized.
    /// </param>
    /// <param name="styles">
    /// The styles the model heard in it, or <see langword="null"/> when it was not analysed.
    /// </param>
    /// <returns>
    /// The family; <see langword="null"/> when nothing tells it, <see cref="GenreFamily.Unknown"/> when what tells it disagrees.
    /// </returns>
    internal static GenreFamily? OfRecording(IReadOnlyList<string> tags, IReadOnlyList<SoundStyle>? styles)
    {
        var named = tags.Select(OfTag).OfType<(GenreFamily Family, bool Specific)>().ToArray();
        var specific = named.Where(n => n.Specific).Select(n => n.Family).Distinct().ToArray();
        var told = specific.Length > 0 ? specific : named.Select(n => n.Family).Distinct().ToArray();
        if (told.Length == 1)
        {
            return told[0];
        }

        // Tags that disagree leave the choice among them to the model.
        var sums = new Dictionary<GenreFamily, double>();
        foreach (var style in styles ?? [])
        {
            if (OfLabel(style.Name) is var family && family != GenreFamily.Unknown && (told.Length == 0 || told.Contains(family)))
            {
                sums[family] = sums.GetValueOrDefault(family) + style.Score;
            }
        }

        var ranked = sums.OrderByDescending(s => s.Value).ThenBy(s => s.Key).ToArray();
        if (ranked.Length > 0 && ranked[0].Value >= LeastScore)
        {
            return ranked.Length == 1 || ranked[0].Value >= Lead * ranked[1].Value ? ranked[0].Key : GenreFamily.Unknown;
        }

        return told.Length > 1 ? GenreFamily.Unknown : null;
    }

    /// <summary>
    /// The families of the recordings of the collection.
    /// </summary>
    /// <param name="connection">
    /// The library, for the styles the model heard.
    /// </param>
    /// <param name="pool">
    /// The tracks of the collection.
    /// </param>
    /// <param name="sounds">
    /// The sounds of the active model.
    /// </param>
    /// <returns>
    /// The family of every recording of the pool, and the styles the model heard in every recording that was analysed.
    /// </returns>
    internal static (Dictionary<long, GenreFamily> Families, Dictionary<long, IReadOnlyList<SoundStyle>> Heard) Read(SqliteConnection connection,
        IReadOnlyList<TrackCandidate> pool, SoundSpace sounds)
    {
        var heard = sounds.Model is null ? []
            : connection.Query("SELECT recording_id, styles_topk FROM track_vec WHERE model = @model AND state = 'done' AND styles_topk IS NOT NULL",
                r => (Recording: r.GetInt64(0), Styles: r.GetString(1)), ("@model", sounds.Model))
                .ToDictionary(r => r.Recording, r => (IReadOnlyList<SoundStyle>)SoundStore.ReadStyles(r.Styles));
        return (Resolve(pool.DistinctBy(t => t.RecordingId).Select(t => (t.RecordingId, t.ArtistIds.Count > 0 ? t.ArtistIds[0] : (long?)null, t.Styles,
            heard.GetValueOrDefault(t.RecordingId)))), heard);
    }

    /// <summary>
    /// The families of recordings, each by itself and, when nothing tells it, by the other recordings of its artist.
    /// </summary>
    /// <param name="recordings">
    /// Every recording with its main artist, its genre tags and the styles the model heard in it.
    /// </param>
    /// <returns>
    /// The family of every recording.
    /// </returns>
    internal static Dictionary<long, GenreFamily> Resolve(IEnumerable<(long Recording, long? Artist, IReadOnlyList<string> Tags, IReadOnlyList<SoundStyle>? Styles)> recordings)
    {
        var own = recordings.Select(r => (r.Recording, r.Artist, Family: OfRecording(r.Tags, r.Styles))).ToArray();
        var artists = own.Where(r => r.Artist is not null && r.Family is { } family && family != GenreFamily.Unknown).GroupBy(r => r.Artist!.Value)
            .ToDictionary(g => g.Key, g => Dominant(g.CountBy(r => r.Family!.Value).Select(c => (c.Key, (double)c.Value)), g.Count() >= ArtistRecordings));
        return own.ToDictionary(r => r.Recording, r => r.Family ?? (r.Artist is { } artist ? artists.GetValueOrDefault(artist) : GenreFamily.Unknown));
    }

    /// <summary>
    /// The families of the recordings of every artist of the collection, by its node.
    /// </summary>
    /// <param name="pool">
    /// The tracks of the collection.
    /// </param>
    /// <param name="families">
    /// The family of every recording.
    /// </param>
    /// <param name="nodes">
    /// The node of every artist.
    /// </param>
    /// <returns>
    /// How many recordings of each known family every artist has.
    /// </returns>
    internal static Dictionary<string, Dictionary<GenreFamily, double>> OfArtists(IReadOnlyList<TrackCandidate> pool, IReadOnlyDictionary<long, GenreFamily> families,
        IReadOnlyDictionary<long, string> nodes)
    {
        var result = new Dictionary<string, Dictionary<GenreFamily, double>>(StringComparer.Ordinal);
        foreach (var track in pool.DistinctBy(t => t.RecordingId))
        {
            if (track.ArtistIds.Count > 0 && families.GetValueOrDefault(track.RecordingId) is var family && family != GenreFamily.Unknown &&
                nodes.TryGetValue(track.ArtistIds[0], out var node))
            {
                var counts = result.TryGetValue(node, out var known) ? known : result[node] = [];
                counts[family] = counts.GetValueOrDefault(family) + 1;
            }
        }

        return result;
    }

    /// <summary>
    /// The family of an artist outside the collection: the one its neighbours in the collection play, when nearly all the weight of its connections
    /// agrees. Its genre tags are only those of the neighbours, and the sound of its tracks names no style yet.
    /// </summary>
    /// <param name="graph">
    /// The graph of artists.
    /// </param>
    /// <param name="node">
    /// The artist.
    /// </param>
    /// <param name="artists">
    /// The families of the artists of the collection (<see cref="OfArtists"/>).
    /// </param>
    /// <returns>
    /// The family, <see cref="GenreFamily.Unknown"/> when the neighbours disagree or there are none.
    /// </returns>
    internal static GenreFamily OfNeighbours(ArtistGraph graph, string? node, IReadOnlyDictionary<string, Dictionary<GenreFamily, double>> artists)
    {
        var sums = new Dictionary<GenreFamily, double>();
        foreach (var neighbour in node is null ? [] : graph.Neighbours(node))
        {
            if (artists.TryGetValue(neighbour.Node, out var counts))
            {
                var total = counts.Values.Sum();
                foreach (var (family, count) in counts)
                {
                    sums[family] = sums.GetValueOrDefault(family) + neighbour.Strength * count / total;
                }
            }
        }

        return Dominant(sums.Select(s => (s.Key, s.Value)), sums.Count > 0);
    }

    /// <summary>
    /// The family a group of artists of the collection keeps to, as a mix made before the families.
    /// </summary>
    /// <param name="nodes">
    /// The artists.
    /// </param>
    /// <param name="artists">
    /// The families of the artists of the collection (<see cref="OfArtists(IReadOnlyList{TrackCandidate}, IReadOnlyDictionary{long, GenreFamily}, IReadOnlyDictionary{long, string})"/>).
    /// </param>
    /// <returns>
    /// The family nearly all of their recordings are of, <see cref="GenreFamily.Unknown"/> when they play several or none is known.
    /// </returns>
    internal static GenreFamily OfArtists(IEnumerable<string> nodes, IReadOnlyDictionary<string, Dictionary<GenreFamily, double>> artists)
    {
        var sums = new Dictionary<GenreFamily, double>();
        foreach (var counts in nodes.Distinct(StringComparer.Ordinal).Select(artists.GetValueOrDefault).OfType<Dictionary<GenreFamily, double>>())
        {
            foreach (var (family, count) in counts)
            {
                sums[family] = sums.GetValueOrDefault(family) + count;
            }
        }

        return Dominant(sums.Select(s => (s.Key, s.Value)), sums.Count > 0);
    }

    /// <summary>
    /// The name a family is stored under.
    /// </summary>
    /// <param name="family">
    /// The family.
    /// </param>
    /// <returns>
    /// The name, <see langword="null"/> for none.
    /// </returns>
    internal static string? Code(GenreFamily? family) => family?.ToString();

    /// <summary>
    /// The family stored under a name.
    /// </summary>
    /// <param name="code">
    /// The name, or <see langword="null"/> for an edition made before the families.
    /// </param>
    /// <returns>
    /// The family, <see langword="null"/> without one.
    /// </returns>
    internal static GenreFamily? Parse(string? code) => Enum.TryParse<GenreFamily>(code, out var family) ? family : null;

    // The family nearly all of the weight agrees on.
    private static GenreFamily Dominant(IEnumerable<(GenreFamily Family, double Weight)> weights, bool enough)
    {
        var all = weights.ToArray();
        var total = all.Sum(w => w.Weight);
        return enough && total > 0 && all.MaxBy(w => w.Weight) is var (family, weight) && weight >= Agreement * total ? family : GenreFamily.Unknown;
    }

    private static Dictionary<string, (GenreFamily Family, bool Specific)?> BuildTags()
    {
        var result = new Dictionary<string, (GenreFamily Family, bool Specific)?>(StringComparer.Ordinal);

        // A style of Discogs by its name alone is specific when all its parents are of one family; otherwise the name tells nothing by itself.
        foreach (var group in DiscogsEffNet.ReadStyles().GroupBy(label => TextNormalizer.Normalize(label.Split("---")[^1]), StringComparer.Ordinal))
        {
            var families = group.Select(OfLabel).Distinct().ToArray();
            result[group.Key] = families.Length == 1 ? (families[0], true) : null;
        }

        foreach (var label in DiscogsEffNet.ReadStyles())
        {
            result[TextNormalizer.Normalize(label.Replace("---", " ", StringComparison.Ordinal))] = (OfLabel(label), true);
        }

        foreach (var (parent, family) in Parents)
        {
            result[TextNormalizer.Normalize(parent)] = (family, false);
        }

        foreach (var (name, family, specific) in Names)
        {
            result[TextNormalizer.Normalize(name)] = (family, specific);
        }

        foreach (var name in Neutral)
        {
            result[TextNormalizer.Normalize(name)] = null;
        }

        return result;
    }
}
