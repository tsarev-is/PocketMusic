namespace PocketMusic.Imports;

/// <summary>
/// The platform document picker for one export file.
/// </summary>
public interface IHistoryFilePicker
{
    /// <summary>
    /// Asks the owner for one file and stages a private copy while the document grant is active.
    /// </summary>
    /// <returns>
    /// The file, or null when the owner cancels.
    /// </returns>
    Task<HistoryFileChoice?> PickAsync();
}

/// <summary>
/// A file the picker returned. <see cref="Path"/> stays readable for the column step.
/// </summary>
/// <param name="DisplayName">
/// The name shown to the owner and used as a playlist title.
/// </param>
/// <param name="Path">
/// A path the import can open more than once.
/// </param>
/// <param name="DeleteAfterRead">
/// Whether the importer owns the temporary file.
/// </param>
public sealed record HistoryFileChoice(string DisplayName, string Path, bool DeleteAfterRead = false);
