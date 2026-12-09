using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Index;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Library.Ui;

/// <summary>
/// The text filter of library lists. It asks the same matcher and the same FTS5 index as the Search tab, so a list filter and
/// a search for the same words find the same tracks, albums, artists, playlists and folders.
/// </summary>
internal static class LibrarySearch
{
    /// <summary>
    /// Builds the condition that keeps the rows of a list that match a query.
    /// </summary>
    /// <param name="section">
    /// The list.
    /// </param>
    /// <param name="plan">
    /// The planned query.
    /// </param>
    /// <param name="parameter">
    /// Registers a value as a parameter and returns its name.
    /// </param>
    /// <param name="idExpression">
    /// SQL expression of the ID of a row (the folder path expression for folders, the shown name for the history).
    /// </param>
    /// <returns>
    /// A SQL condition.
    /// </returns>
    public static string Condition(Section section, QueryPlan plan, Func<object?, string> parameter, string idExpression)
    {
        switch (section)
        {
            case Section.Tracks:
                return $"{idExpression} IN ({SearchMatcher.Candidates(SearchKind.Track, plan, false, parameter)})";
            case Section.Albums:
                return $"{idExpression} IN ({SearchMatcher.Candidates(SearchKind.Album, plan, false, parameter)})";
            case Section.Artists:
                return $"{idExpression} IN ({SearchMatcher.Candidates(SearchKind.Artist, plan, false, parameter)})";
            case Section.Playlists:
                return $"{idExpression} IN ({SearchMatcher.Candidates(SearchKind.Playlist, plan, false, parameter)})";
            case Section.Folders:
                return $"{idExpression} IN (SELECT path FROM search_folder WHERE id IN ({SearchMatcher.Candidates(SearchKind.Folder, plan, false, parameter)}))";
            default:
                return History(plan, parameter, idExpression);
        }
    }

    // The history of plays lists albums, playlists and artists by name; its names are not indexed, so every word is looked up as a
    // substring of the name, of its transliteration key and in the other keyboard layout.
    private static string History(QueryPlan plan, Func<object?, string> parameter, string name)
    {
        var words = TextNormalizer.Words(plan.Normalized).Select(word =>
        {
            var terms = new List<string> { $"{name} LIKE {parameter(Like(word))} ESCAPE '!'" };
            terms.Add($"pm_translit({name}) LIKE {parameter(Like(TranslitKey.Compute(word)))} ESCAPE '!'");
            if (KeyboardLayout.TryConvert(word, out var converted))
            {
                terms.Add($"{name} LIKE {parameter(Like(TextNormalizer.Normalize(converted)))} ESCAPE '!'");
            }

            return "(" + string.Join(" OR ", terms) + ")";
        });
        return "(" + string.Join(" AND ", words) + ")";
    }

    private static string Like(string text) => "%" + SearchMatcher.EscapeLike(text) + "%";
}
