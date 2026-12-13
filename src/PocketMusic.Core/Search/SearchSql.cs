using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Index;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Search;

/// <summary>
/// SQL functions of the search that every library connection has: <c>pm_typos</c>, <c>pm_norm</c> and <c>pm_translit</c>.
/// </summary>
internal static class SearchSql
{
    private static readonly ConcurrentDictionary<string, NameSnapshot> Snapshots = new();

    /// <summary>
    /// Drops the lists of names read from databases (after the database file was replaced).
    /// </summary>
    internal static void ClearCaches() => Snapshots.Clear();

    /// <summary>
    /// Registers the functions on a connection.
    /// </summary>
    /// <param name="connection">
    /// An open connection.
    /// </param>
    public static void Register(SqliteConnection connection)
    {
        connection.CreateFunction("pm_typos", (string? text) => Typos(connection, text));
        connection.CreateFunction("pm_norm", (string? text) => TextNormalizer.Normalize(text), isDeterministic: true);
        connection.CreateFunction("pm_translit", (string? text) => TranslitKey.Compute(text), isDeterministic: true);
    }

    /// <summary>
    /// Finds artists and albums whose names are close to a text.
    /// </summary>
    /// <param name="connection">
    /// A connection to the library.
    /// </param>
    /// <param name="text">
    /// A normalised query of four characters or more.
    /// </param>
    /// <returns>
    /// A JSON array of <c>{"k": kind, "i": id, "s": similarity}</c>, at most five, best first.
    /// </returns>
    internal static string Typos(SqliteConnection connection, string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length < SearchTuning.TypoMinLength)
        {
            return "[]";
        }

        var snapshot = Load(connection);
        if (snapshot.Results.TryGetValue(text, out var memo))
        {
            return memo;
        }

        var found = new List<(SearchKind Kind, long Id, double Similarity)>();
        foreach (var (kind, id, name) in snapshot.Names)
        {
            if (Math.Abs(name.Length - text.Length) > 4 || name == text)
            {
                continue;
            }

            var similarity = JaroWinkler.Similarity(text, name);
            if (similarity >= SearchTuning.TypoThreshold)
            {
                found.Add((kind, id, similarity));
            }
        }

        var builder = new StringBuilder("[");
        foreach (var (kind, id, similarity) in found.OrderByDescending(f => f.Similarity).ThenBy(f => f.Id).Take(SearchTuning.TypoCandidates))
        {
            if (builder.Length > 1)
            {
                builder.Append(',');
            }

            builder.Append(CultureInfo.InvariantCulture, $"{{\"k\":{(int)kind},\"i\":{id},\"s\":{similarity:R}}}");
        }

        var json = builder.Append(']').ToString();
        if (snapshot.Results.Count < 64)
        {
            snapshot.Results[text] = json;
        }

        return json;
    }

    private static NameSnapshot Load(SqliteConnection connection)
    {
        string token;
        try
        {
            token = SearchIndexWriter.Meta(connection, "names_token") ?? "";
        }
        catch (SqliteException)
        {
            return NameSnapshot.Empty;
        }

        var key = connection.DataSource;
        if (Snapshots.TryGetValue(key, out var cached) && cached.Token == token)
        {
            return cached;
        }

        try
        {
            var names = connection.Query("SELECT rowid, name FROM artist_fts", r => (SearchKind.Artist, r.GetInt64(0), r.GetString(1)));
            names.AddRange(connection.Query("SELECT rowid, title FROM album_fts", r => (SearchKind.Album, r.GetInt64(0), r.GetString(1))));
            var snapshot = new NameSnapshot(token, names.Where(n => n.Item3.Length > 0).ToArray());
            Snapshots[key] = snapshot;
            return snapshot;
        }
        catch (SqliteException)
        {
            return NameSnapshot.Empty;
        }
    }

    // The answers for the latest queries live as long as the names do: a query is asked once per type of object.
    private sealed record NameSnapshot(string Token, (SearchKind Kind, long Id, string Name)[] Names)
    {
        public static NameSnapshot Empty { get; } = new("\0", []);

        public ConcurrentDictionary<string, string> Results { get; } = new();
    }
}
