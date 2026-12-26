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
public sealed record HealthQuestion(HealthCategory Category, string Key, string Title)
{
    /// <summary>
    /// The categories that may ask, in the order they are shown.
    /// </summary>
    public static IReadOnlyList<HealthCategory> Order { get; } = [HealthCategory.Duplicates, HealthCategory.ScatteredAlbums, HealthCategory.UntidyNames];
}

/// <summary>
/// Collects what waits for a decision of the owner. The work in the background has found it already.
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
        // Compared anew, but only what was offered: a name, an album or an answer may have changed since, and the list would show nothing to decide.
        var questions = DuplicateFinder.FindOffered(c).Select(group => group.Copies.MinBy(copy => copy.TrackId)!).OrderBy(copy => copy.TrackId)
            .Select(copy => new HealthQuestion(HealthCategory.Duplicates, $"copies:{copy.TrackId}", copy.Title)).ToList();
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
