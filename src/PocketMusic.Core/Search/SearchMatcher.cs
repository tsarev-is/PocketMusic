using System.Globalization;
using PocketMusic.Core.Search.Index;

namespace PocketMusic.Core.Search;

/// <summary>
/// Builds the SQL that selects the objects of one kind that match a planned query. The Search tab and the filters of library
/// lists both use it, so they find the same things.
/// </summary>
internal static class SearchMatcher
{
    /// <summary>
    /// Builds a query that returns the IDs of the objects that match.
    /// </summary>
    /// <param name="kind">
    /// The kind of object.
    /// </param>
    /// <param name="plan">
    /// The planned query.
    /// </param>
    /// <param name="scored">
    /// <see langword="true"/> to return <c>(id, score)</c> with one row per ID and the best score; otherwise only <c>id</c>.
    /// </param>
    /// <param name="parameter">
    /// Registers a value as a parameter and returns its name.
    /// </param>
    /// <returns>
    /// A <c>SELECT</c> statement; it returns nothing for an empty plan.
    /// </returns>
    public static string Candidates(SearchKind kind, QueryPlan plan, bool scored, Func<object?, string> parameter)
    {
        if (plan.IsEmpty)
        {
            return scored ? "SELECT NULL AS id, 0.0 AS score WHERE 0" : "SELECT NULL AS id WHERE 0";
        }

        var table = SearchSchema.Table(kind);
        var weights = SearchSchema.Bm25Weights(kind);
        var parts = new List<string>();
        var floor = Number(SearchTuning.OriginalFloor);

        // In scored mode every row is (id, score, part): part 0 rows are scores of a match, part 1 rows are bonuses; an object
        // scores its best match plus its best bonus.
        foreach (var variant in plan.Variants)
        {
            var match = parameter(plan.Match(variant, kind));
            if (!scored)
            {
                parts.Add($"SELECT rowid AS id FROM {table} WHERE {table} MATCH {match}");
            }
            else if (plan.IsShort)
            {
                // One or two characters: a name that starts with the query beats a name with another word that does.
                var anchored = parameter(plan.Match(variant, kind, anchored: true));
                parts.Add($"SELECT rowid AS id, {Number(SearchTuning.ShortPrefixBonus)} AS score, 1 AS part FROM {table} WHERE {table} MATCH {anchored}");
                parts.Add($"SELECT rowid AS id, 0.0 AS score, 0 AS part FROM {table} WHERE {table} MATCH {match}");
            }
            else if (variant.Kind == VariantKind.Original)
            {
                // LIMIT -1 keeps SQLite from flattening the subquery into the aggregate, where bm25 would lose its MATCH context.
                parts.Add($"SELECT id, score, 0 AS part FROM (SELECT rowid AS id, {floor} - bm25({table}, {weights}) AS score FROM {table} WHERE {table} MATCH {match} LIMIT -1)");

                // A name that starts with the query, and a name that is the query: bonuses found by the index, not by reading names.
                var anchored = parameter(plan.NameMatch(kind, exact: false));
                parts.Add($"SELECT rowid AS id, {Number(SearchTuning.PrefixBonus)} AS score, 1 AS part FROM {table} WHERE {table} MATCH {anchored}");
                var whole = parameter(plan.NameMatch(kind, exact: true));
                var text = parameter(variant.Text);
                parts.Add(
                    $"SELECT rowid AS id, {Number(SearchTuning.ExactBonus)} AS score, 1 AS part FROM {table} WHERE {table} MATCH {whole} " +
                    $"AND (SELECT n.name FROM search_name n WHERE n.key = {table}.rowid * 8 + {(int)kind}) = {text}");
            }
            else
            {
                // The other variants skip bm25 (it dominates the time) and score a constant below any match of the original.
                parts.Add($"SELECT rowid AS id, {Number(variant.Weight * SearchTuning.OriginalFloor)} AS score, 0 AS part FROM {table} WHERE {table} MATCH {match}");
            }
        }

        if (plan.SubstringMatch() is { } phrase && !plan.IsShort)
        {
            var match = parameter(phrase);
            var score = Number(SearchTuning.SubstringWeight * SearchTuning.FallbackBase);
            parts.Add(scored
                ? $"SELECT ref_id AS id, {score} AS score, 0 AS part FROM name_tri WHERE name_tri MATCH {match} AND kind = {(int)kind}"
                : $"SELECT ref_id AS id FROM name_tri WHERE name_tri MATCH {match} AND kind = {(int)kind}");
        }

        if (kind is SearchKind.Track or SearchKind.Artist or SearchKind.Album)
        {
            foreach (var text in plan.TypoTexts)
            {
                parts.AddRange(TypoParts(kind, parameter(text), scored));
            }
        }

        var union = string.Join(" UNION ALL ", parts);
        return scored
            ? "SELECT id, round(coalesce(max(CASE WHEN part = 0 THEN score END), 0.0) + coalesce(max(CASE WHEN part = 1 THEN score END), 0.0), 6) AS score, " +
              $"coalesce(max(CASE WHEN part = 1 THEN score END), 0.0) AS bonus FROM ({union}) GROUP BY id"
            : $"SELECT id FROM ({union})";
    }

    /// <summary>
    /// Escapes <c>LIKE</c> wildcards (escape character <c>!</c>).
    /// </summary>
    /// <param name="text">
    /// A text.
    /// </param>
    /// <returns>
    /// The text that matches literally.
    /// </returns>
    public static string EscapeLike(string text) => text.Replace("!", "!!", StringComparison.Ordinal).Replace("%", "!%", StringComparison.Ordinal).Replace("_", "!_", StringComparison.Ordinal);

    private static IEnumerable<string> TypoParts(SearchKind kind, string text, bool scored)
    {
        // CROSS JOIN keeps the list of typos as the outer loop, so pm_typos runs once, not once per track.
        var list = $"json_each(pm_typos({text})) j";
        var score = scored
            ? $", {Number(SearchTuning.TypoWeight * SearchTuning.FallbackBase)} * json_extract(j.value, '$.s') AS score, 0 AS part"
            : "";
        const string Id = "json_extract(j.value, '$.i')";
        const string Kind = "json_extract(j.value, '$.k')";
        switch (kind)
        {
            case SearchKind.Artist:
                yield return $"SELECT {Id} AS id{score} FROM {list} WHERE {Kind} = {(int)SearchKind.Artist}";
                break;
            case SearchKind.Album:
                yield return $"SELECT {Id} AS id{score} FROM {list} WHERE {Kind} = {(int)SearchKind.Album}";
                yield return $"SELECT r.id AS id{score} FROM {list} CROSS JOIN release r ON r.album_artist_id = {Id} OR r.album_artist_id IN (SELECT credit_id FROM credit_part WHERE artist_id = {Id}) WHERE {Kind} = {(int)SearchKind.Artist}";
                break;
            default:
                yield return $"SELECT t.id AS id{score} FROM {list} CROSS JOIN track t ON t.release_id = {Id} WHERE {Kind} = {(int)SearchKind.Album}";
                yield return $"SELECT t.id AS id{score} FROM {list} CROSS JOIN recording_artist ra ON ra.artist_id = {Id} CROSS JOIN track t ON t.recording_id = ra.recording_id WHERE {Kind} = {(int)SearchKind.Artist}";
                break;
        }
    }

    private static string Number(double value) => value.ToString("0.0###", CultureInfo.InvariantCulture);
}
