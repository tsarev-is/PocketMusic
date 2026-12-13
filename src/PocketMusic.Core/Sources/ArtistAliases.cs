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
    private readonly Dictionary<string, IReadOnlyList<string>> _groups = new(StringComparer.Ordinal);

    /// <summary>
    /// Builds the names.
    /// </summary>
    /// <param name="artists">
    /// Each artist with every name it has: the name and its aliases.
    /// </param>
    public ArtistNames(IEnumerable<IReadOnlyList<string>> artists)
    {
        foreach (var names in artists.Where(n => n.Count > 0))
        {
            foreach (var key in names.SelectMany(Keys))
            {
                _groups[key] = _groups.TryGetValue(key, out var known) ? [.. known, .. names] : names;
            }
        }
    }

    /// <summary>
    /// No names.
    /// </summary>
    public static ArtistNames None { get; } = new([]);

    /// <summary>
    /// Gets the other names of the given artists.
    /// </summary>
    /// <param name="artists">
    /// The artists of a record.
    /// </param>
    /// <returns>
    /// Every name of the artists the phone knows under one of the given names; empty when it knows none.
    /// </returns>
    public IReadOnlyList<string> Of(IEnumerable<string> artists) =>
        artists.SelectMany(Keys).Distinct().SelectMany(k => _groups.GetValueOrDefault(k) ?? []).Distinct(StringComparer.Ordinal).ToList();

    private static IEnumerable<string> Keys(string name)
    {
        var normal = NameNormalizer.Normalize(name);
        if (normal.Length > 0)
            yield return normal;
        var translit = TranslitKey.Compute(name);
        if (translit.Length > 0)
            yield return "t:" + translit;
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
                SELECT a.name,group_concat(s.name,char(10)) FROM artist a
                LEFT JOIN artist_search_alias s ON s.artist_id=a.id WHERE a.kind='normal' GROUP BY a.id
                """,
                r => (Name: r.GetString(0), Aliases: r.GetStringOrNull(1))), token).ConfigureAwait(false);
            return new ArtistNames(rows.Select(r => (IReadOnlyList<string>)new[] { r.Name }
                .Concat((r.Aliases ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList()));
        }
        catch (SqliteException)
        {
            return ArtistNames.None;
        }
    }
}
