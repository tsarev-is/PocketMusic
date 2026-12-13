using PocketMusic.Core.DataSafety.Publishing;

namespace PocketMusic.Core.DataSafety.Reconciliation;

/// <summary>
/// What the disk says about a file a journal row expects.
/// </summary>
public enum FileFact
{
    /// <summary>
    /// There is no such file.
    /// </summary>
    Absent,

    /// <summary>
    /// The file exists and its SHA-256 is the expected one.
    /// </summary>
    Match,

    /// <summary>
    /// The file exists but is incomplete, damaged or somebody else's.
    /// </summary>
    Mismatch,
}

/// <summary>
/// What the reconciliation does with a journal row.
/// </summary>
public enum ReconcileAction
{
    /// <summary>
    /// The row is <see cref="PublishState.Published"/>: only staging, the moved source and the media index are left.
    /// </summary>
    CleanupOnly,

    /// <summary>
    /// The final file is whole: delete <c>.part</c> if any and publish it.
    /// </summary>
    PublishFinal,

    /// <summary>
    /// <c>.part</c> is whole and nothing is at the final path: rename it and publish.
    /// </summary>
    RenamePart,

    /// <summary>
    /// A foreign file occupies the final path and <c>.part</c> is whole: rename <c>.part</c> to a new name and publish.
    /// </summary>
    RenamePartToNewName,

    /// <summary>
    /// A foreign file occupies the final path: leave it alone, reserve a new name and copy from the source again.
    /// </summary>
    RecopyToNewName,

    /// <summary>
    /// Delete <c>.part</c> if any and copy from the source again.
    /// </summary>
    Recopy,

    /// <summary>
    /// Neither a copy nor the source is left: the job ends with «Файл потерян при импорте».
    /// </summary>
    Lost,
}

/// <summary>
/// The recovery table of a publication as a pure function.
/// </summary>
public static class ReconcileDecision
{
    /// <summary>
    /// Decides what to do with an unfinished journal row from the facts on the disk.
    /// </summary>
    /// <param name="state">
    /// State of the row.
    /// </param>
    /// <param name="part">
    /// <c>.part</c>: whole (its hash is the recorded one, or the source's for a row that never reached <c>copied</c>), damaged or absent.
    /// </param>
    /// <param name="final">
    /// The file at the final path: the expected content, other content, or nothing.
    /// </param>
    /// <param name="sourceExists">
    /// Whether the source (staging copy or file on shared storage) is still there.
    /// </param>
    /// <returns>
    /// The action.
    /// </returns>
    public static ReconcileAction Decide(PublishState state, FileFact part, FileFact final, bool sourceExists)
    {
        if (state == PublishState.Published)
        {
            return ReconcileAction.CleanupOnly;
        }

        if (final == FileFact.Match)
        {
            return ReconcileAction.PublishFinal;
        }

        if (final == FileFact.Mismatch)
        {
            if (part == FileFact.Match)
            {
                return ReconcileAction.RenamePartToNewName;
            }

            return sourceExists ? ReconcileAction.RecopyToNewName : ReconcileAction.Lost;
        }

        if (part == FileFact.Match)
        {
            return ReconcileAction.RenamePart;
        }

        return sourceExists ? ReconcileAction.Recopy : ReconcileAction.Lost;
    }
}
