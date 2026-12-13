using System.Globalization;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Recaps;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library;

/// <summary>
/// Gives the names the app made itself the interface language: the playlists of mixes and recaps and the artist of files
/// without one. They were stored in the language of the day they were made; names the owner gave are never touched.
/// </summary>
public static class LocalizedNames
{
    /// <summary>
    /// Renames the playlists of editions and recaps and the unknown artist to their names in the given language.
    /// </summary>
    /// <remarks>
    /// The writer of the library is a long-lived worker that keeps the culture it started with, so the language is passed in and
    /// set on the thread only for the rename.
    /// </remarks>
    /// <param name="connection">
    /// An open connection inside the writer of the library.
    /// </param>
    /// <param name="language">
    /// The interface language to rename to.
    /// </param>
    /// <returns>
    /// How many rows were renamed.
    /// </returns>
    public static int Refresh(SqliteConnection connection, CultureInfo language)
    {
        var (culture, uiCulture) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = language;
        try
        {
            return Rename(connection);
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (culture, uiCulture);
        }
    }

    private static int Rename(SqliteConnection connection)
    {
        var names = new List<(long Id, string Name)>();
        names.AddRange(connection.Query(
            """
            SELECT p.id, gi.generator, gi.slot, gi.subtitle FROM generated_issue gi
            JOIN playlist p ON p.id = gi.playlist_id AND p.kind = 'generated' AND p.source = gi.generator
            """,
            r => (Id: r.GetInt64(0), List: EditionCatalog.Find(r.GetString(1)), Slot: r.GetInt32(2), Subtitle: r.GetStringOrNull(3)))
            .Where(row => row.List is not null)
            .Select(row => (row.Id, new Edition(0, row.List!, row.Slot, default, []) { Subtitle = row.Subtitle }.Title)));
        names.AddRange(connection.Query(
            """
            SELECT p.id, r.kind, r.period_start, r.period_end FROM recap r
            JOIN playlist p ON p.id = r.playlist_id AND p.kind = 'generated' AND p.source = 'recap.' || r.kind
            """,
            r => (Id: r.GetInt64(0), Kind: r.GetString(1), Start: r.GetString(2), End: r.GetString(3)))
            .Where(row => row.Kind is "month" or "year")
            .Select(row => (row.Id, RecapNames.Title(new RecapPeriod(row.Kind == "month" ? RecapKind.Month : RecapKind.Year,
                EditionSchedule.ParseDay(row.Start), EditionSchedule.ParseDay(row.End))))));

        var renamed = 0;
        foreach (var (id, name) in names)
        {
            renamed += connection.Execute(
                "UPDATE playlist SET name = @name, name_norm = @norm WHERE id = @id AND name <> @name",
                ("@name", name), ("@norm", NameNormalizer.Normalize(name)), ("@id", id));
        }

        var unknown = TrackDescriptor.UnknownArtistName;
        renamed += connection.Execute(
            "UPDATE artist SET name = @name, name_norm = @norm, sort_name = @sort WHERE kind = 'unknown' AND name <> @name",
            ("@name", unknown), ("@norm", NameNormalizer.Normalize(unknown)), ("@sort", SortName.Compute(unknown)));
        return renamed;
    }
}
