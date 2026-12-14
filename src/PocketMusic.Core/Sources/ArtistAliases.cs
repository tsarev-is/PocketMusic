using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Sources;

/// <summary>
/// The names the phone knows for its artists: each artist of the collection with its aliases.
/// </summary>
public interface IArtistAliases
{
    /// <summary>
    /// Reads the names, once for one search.
    /// </summary>
    /// <param name="token">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The names.
    /// </returns>
    Task<ArtistNames> LoadAsync(CancellationToken token);
}

/// <summary>
/// The names of the artists the phone knows, grouped by artist.
/// </summary>
public sealed class ArtistNames
{
    private readonly List<IReadOnlyList<string>> _artists = [];
    private readonly Dictionary<long, int> _byId = [];

    // The own names, the other spellings and aliases, and the transliterations of both: a stronger match is not blurred by a weaker one.
    private readonly Dictionary<string, HashSet<int>>[] _keys = [new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal)];

    /// <summary>
    /// Builds the names.
    /// </summary>
    /// <param name="artists">
    /// Each artist with every name it has: the name and its aliases.
    /// </param>
    public ArtistNames(IEnumerable<IReadOnlyList<string>> artists)
        : this(artists.Select(names => ((long?)null, names)))
    {
    }

    /// <summary>
    /// Builds the names of the artists of the library.
    /// </summary>
    /// <param name="artists">
    /// Each artist by <c>artist.id</c> with every name it has: the name and its aliases.
    /// </param>
    public ArtistNames(IEnumerable<(long? Id, IReadOnlyList<string> Names)> artists)
    {
        foreach (var (id, names) in artists.Where(a => a.Names.Count > 0))
        {
            var index = _artists.Count;
            _artists.Add(names.Distinct(StringComparer.Ordinal).ToList());
            if (id is { } known)
            {
                _byId[known] = index;
            }

            for (var i = 0; i < names.Count; i++)
            {
                Remember(_keys[i == 0 ? 0 : 1], NameNormalizer.Normalize(names[i]), index);
                Remember(_keys[2], TranslitKey.Compute(names[i]), index);
            }
        }
    }

    /// <summary>
    /// No names.
    /// </summary>
    public static ArtistNames None { get; } = new(Array.Empty<IReadOnlyList<string>>());

    /// <summary>
    /// Gets the other names of the given artists.
    /// </summary>
    /// <param name="artists">
    /// The artists of a record.
    /// </param>
    /// <returns>
    /// Every name of the artists the phone knows under one of the given names; nothing for a name that several artists have.
    /// </returns>
    public IReadOnlyList<string> Of(IEnumerable<string> artists) =>
        artists.Select(Find).OfType<int>().Distinct().SelectMany(index => _artists[index]).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// Gets the names of one artist of the library, whoever else has the same name.
    /// </summary>
    /// <param name="artist">
    /// <c>artist.id</c>.
    /// </param>
    /// <returns>
    /// The names; empty when the artist is not known.
    /// </returns>
    public IReadOnlyList<string> Of(long artist) => _byId.TryGetValue(artist, out var index) ? _artists[index] : [];

    /// <summary>
    /// Tells whether two names are names of one artist the phone knows.
    /// </summary>
    /// <param name="a">
    /// One name.
    /// </param>
    /// <param name="b">
    /// The other name.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when both name the same artist and no other.
    /// </returns>
    public bool Same(string a, string b) => Find(a) is { } first && first == Find(b);

    private int? Find(string name)
    {
        var (normal, translit) = (NameNormalizer.Normalize(name), TranslitKey.Compute(name));
        for (var i = 0; i < _keys.Length; i++)
        {
            if (_keys[i].TryGetValue(i < 2 ? normal : translit, out var found))
            {
                return found.Count == 1 ? found.First() : null;
            }
        }

        return null;
    }

    private static void Remember(Dictionary<string, HashSet<int>> keys, string key, int index)
    {
        if (key.Length == 0)
        {
            return;
        }

        if (!keys.TryGetValue(key, out var artists))
        {
            keys[key] = artists = [];
        }

        artists.Add(index);
    }
}

/// <summary>
/// The names of the artists of the collection: the original spellings of credits and MusicBrainz aliases.
/// </summary>
/// <param name="database">
/// The library.
/// </param>
public sealed class LibraryArtistAliases(LibraryDatabase database) : IArtistAliases
{
    /// <inheritdoc />
    public async Task<ArtistNames> LoadAsync(CancellationToken token)
    {
        try
        {
            var rows = await database.ReadAsync(c => c.Query(
                """
                SELECT a.id,a.name,group_concat(s.name,char(10)) FROM artist a
                LEFT JOIN artist_search_alias s ON s.artist_id=a.id WHERE a.kind='normal' GROUP BY a.id
                """,
                r => (Id: r.GetInt64(0), Name: r.GetString(1), Aliases: r.GetStringOrNull(2))), token).ConfigureAwait(false);
            return new ArtistNames(rows.Select(r => ((long?)r.Id, (IReadOnlyList<string>)new[] { r.Name }
                .Concat((r.Aliases ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList())));
        }
        catch (SqliteException)
        {
            return ArtistNames.None;
        }
    }
}
