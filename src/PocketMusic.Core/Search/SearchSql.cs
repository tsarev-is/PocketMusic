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
    /// Finds artists and albums whose names are close to a text, as a whole or by a word with a typing error: «creeence» is far from
    /// «Creedence Clearwater Revival» but close to its first word.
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

        var whole = found.Select(f => (f.Kind, f.Id)).ToHashSet();
        found.AddRange(ByWords(connection, snapshot, text).Where(f => !whole.Contains((f.Kind, f.Id))));

        // Of equally close names the artist goes first: it brings its albums and tracks.
        var builder = new StringBuilder("[");
        foreach (var (kind, id, similarity) in found.OrderByDescending(f => f.Similarity).ThenBy(f => f.Kind).ThenBy(f => f.Id).Take(SearchTuning.TypoCandidates))
        {
            if (builder.Length > 1)
            {
                builder.Append(',');
            }

            builder.Append(CultureInfo.InvariantCulture, $"{{\"k\":{(int)kind},\"i\":{id},\"s\":{similarity:R}}}");
        }

        var json = builder.Append(']').ToString();
        if (snapshot.Results.Count >= 64)
        {
            // The texts of earlier queries make room: without it nothing more is remembered until the names of the library change.
            snapshot.Results.Clear();
        }

        snapshot.Results[text] = json;

        return json;
    }

    // The names that have every word of the query, at least one of them with a typing error. A word some track has is not an error, and
    // neither is the beginning of one at the end of the query, so a right query brings nothing from here.
    private static List<(SearchKind Kind, long Id, double Similarity)> ByWords(SqliteConnection connection, NameSnapshot snapshot, string text)
    {
        var words = TextNormalizer.Words(text);
        if (snapshot.Names.Length == 0 || words.All(word => word.Length < SearchTuning.TypoWordMinLength))
        {
            return [];
        }

        Dictionary<int, double>? matches = null;
        var typo = false;
        for (var i = 0; i < words.Length && matches is not { Count: 0 }; i++)
        {
            var word = words[i];
            var last = i == words.Length - 1;
            Dictionary<int, double> found = [];
            if (IsKnown(connection, word, last))
            {
                foreach (var (candidate, names) in snapshot.Words)
                {
                    if (last ? candidate.StartsWith(word, StringComparison.Ordinal) : candidate == word)
                    {
                        Add(names, 1);
                    }
                }
            }
            else if (word.Length >= SearchTuning.TypoWordMinLength)
            {
                typo = true;
                var errors = word.Length >= SearchTuning.TypoLongWord ? 2 : 1;
                foreach (var (candidate, names) in snapshot.Words)
                {
                    // People rarely miss the first letter; without this rule many other words are close.
                    if (candidate[0] == word[0] && EditDistance.IsWithin(word, candidate, errors))
                    {
                        Add(names, JaroWinkler.Similarity(word, candidate));
                    }
                }
            }

            matches = matches is null ? found
                : found.Where(f => matches.ContainsKey(f.Key)).ToDictionary(f => f.Key, f => Math.Min(f.Value, matches[f.Key]));

            void Add(List<int> names, double similarity)
            {
                foreach (var name in names)
                {
                    found[name] = Math.Max(similarity, found.GetValueOrDefault(name));
                }
            }
        }

        return !typo || matches is null ? []
            : matches.Select(m => (snapshot.Names[m.Key].Kind, snapshot.Names[m.Key].Id, m.Value * SearchTuning.TypoWordPart)).ToList();
    }

    private static bool IsKnown(SqliteConnection connection, string word, bool unfinished) => connection.Scalar<long>(
        "SELECT EXISTS (SELECT 1 FROM track_fts WHERE track_fts MATCH @match)",
        ("@match", "{title artist album} : \"" + word + "\"" + (unfinished ? "*" : ""))) == 1;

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

        // The names each word is in, made at the first query that needs it.
        public Dictionary<string, List<int>> Words => _words.Value;

        private readonly Lazy<Dictionary<string, List<int>>> _words = new(() =>
        {
            var words = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (var i = 0; i < Names.Length; i++)
            {
                foreach (var word in TextNormalizer.Words(Names[i].Name).Distinct())
                {
                    (words.TryGetValue(word, out var names) ? names : words[word] = []).Add(i);
                }
            }

            return words;
        });
    }
}
