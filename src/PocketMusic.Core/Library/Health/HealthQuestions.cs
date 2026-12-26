using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// Something in the library the app does not decide by itself.
/// </summary>
/// <param name="Category">
/// The list where the owner decides.
/// </param>
/// <param name="Key">
/// What it is about: it stays the same until the owner has decided.
/// </param>
/// <param name="Title">
/// The song or the album.
/// </param>
public sealed record HealthQuestion(HealthCategory Category, string Key, string Title);

/// <summary>
/// Collects what waits for a decision of the owner. The work in the background has found it already: nothing is compared or recognized here.
/// </summary>
internal static class HealthQuestions
{
    /// <summary>
    /// Reads them.
    /// </summary>
    /// <param name="c">
    /// A reading connection.
    /// </param>
    /// <returns>
    /// The questions, those about copies first.
    /// </returns>
    public static IReadOnlyList<HealthQuestion> Read(SqliteConnection c)
    {
        var dismissed = c.Query("SELECT subject_key FROM health_dismissal WHERE kind = 'duplicate_pair'", r => r.GetString(0)).ToHashSet(StringComparer.Ordinal);
        var copies = c.Query(
            """
            SELECT o.group_id, t.id, coalesce(t.title_override, rec.title), f.id, f.sha256
            FROM duplicate_offer o JOIN v_track_visible t ON t.id = o.track_id JOIN recording rec ON rec.id = t.recording_id
            JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1 JOIN file f ON f.id = tf.file_id
            ORDER BY o.group_id, t.id
            """, r => (Group: r.GetInt64(0), Copy: DuplicateCopy.OfFile(r.GetInt64(1), r.GetInt64(3), r.GetString(2), r.GetStringOrNull(4))));
        var questions = new List<HealthQuestion>();
        foreach (var group in copies.GroupBy(row => row.Group, row => row.Copy))
        {
            // One of them may be gone since, or the owner said that they are different songs.
            var members = group.ToList();
            if (members.Where((_, i) => members.Skip(i + 1).Any(other => !dismissed.Contains(DuplicateFinder.PairKey(members[i], other))
                && !dismissed.Contains(DuplicateFinder.FilePairKey(members[i], other)))).Any())
            {
                questions.Add(new(HealthCategory.Duplicates, $"copies:{group.Key}", members[0].Title));
            }
        }

        questions.AddRange(c.Query("SELECT coalesce(cohort, id), coalesce(title, '') FROM album_change WHERE state = 'offer' ORDER BY id",
            r => new HealthQuestion(HealthCategory.ScatteredAlbums, "album:" + r.GetString(0), r.GetString(1))));
        if (c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM tidy_name WHERE state = 'offer')") == 1)
        {
            // What still waits for the recognition may be tidied without the owner.
            questions.AddRange(TidyNames.Read(c).Where(name => name.Offered && name.State == TidyState.Offer).OrderBy(name => name.FileId)
                .Select(name => new HealthQuestion(HealthCategory.UntidyNames, $"name:{name.FileId}", name.Title)));
        }

        return questions;
    }
}
