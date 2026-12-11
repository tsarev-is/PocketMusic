using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// What the owner hid from the report.
/// </summary>
public enum DismissalKind
{
    /// <summary>
    /// «Это разные треки»: a pair of files is never offered as duplicates again.
    /// </summary>
    DuplicatePair,

    /// <summary>
    /// «Не показывать для этого файла» in «Подозрение на апскейл».
    /// </summary>
    Upscale,

    /// <summary>
    /// «Не показывать» in «Неподдерживаемые форматы».
    /// </summary>
    Unsupported,
}

/// <summary>
/// «Не показывать» and «Это разные треки», kept in <c>health_dismissal</c>. Hiding changes neither the files nor their quality marks.
/// </summary>
public sealed class HealthDismissals(LibraryDbWriter writer, TimeProvider time, HealthSignals signals)
{
    /// <summary>
    /// Hides subjects from the report.
    /// </summary>
    /// <param name="kind">
    /// What is hidden.
    /// </param>
    /// <param name="keys">
    /// The SHA-256 of a file, the path of an unsupported file, or the key of a pair (<see cref="DuplicateFinder.PairKey"/>).
    /// </param>
    /// <returns>
    /// The undo of «Скрыто из отчёта · Отменить» and «Группа скрыта · Отменить».
    /// </returns>
    public async Task<LibraryUndo> HideAsync(DismissalKind kind, IReadOnlyList<string> keys)
    {
        var name = Name(kind);
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var added = await writer.ExecuteAsync(c => keys.Distinct(StringComparer.Ordinal).Where(key => c.Execute(
            "INSERT OR IGNORE INTO health_dismissal (kind, subject_key, created_at) VALUES (@k, @s, @now)",
            ("@k", name), ("@s", key), ("@now", now)) > 0).ToList()).ConfigureAwait(false);
        signals.Raise();
        return new LibraryUndo(async () =>
        {
            await writer.ExecuteAsync(c =>
            {
                foreach (var key in added)
                {
                    // A file hidden before its hash was known: the trigger of the hash pass moved the key to the hash.
                    c.Execute(
                        """
                        DELETE FROM health_dismissal WHERE kind = @k AND (subject_key = @s
                            OR @s LIKE 'file:%' AND subject_key = (SELECT sha256 FROM file WHERE 'file:' || id = @s))
                        """, ("@k", name), ("@s", key));
                }
            }).ConfigureAwait(false);
            signals.Raise();
        });
    }

    /// <summary>
    /// «Это разные треки» for a group: every pair of its copies is hidden.
    /// </summary>
    /// <param name="group">
    /// The group.
    /// </param>
    /// <returns>
    /// The undo.
    /// </returns>
    public Task<LibraryUndo> SeparateAsync(DuplicateGroup group)
    {
        var keys = new List<string>();
        for (var i = 0; i < group.Copies.Count; i++)
        {
            for (var j = i + 1; j < group.Copies.Count; j++)
            {
                keys.Add(DuplicateFinder.PairKey(group.Copies[i], group.Copies[j]));
                keys.Add(DuplicateFinder.FilePairKey(group.Copies[i], group.Copies[j]));
            }
        }

        return HideAsync(DismissalKind.DuplicatePair, keys);
    }

    private static string Name(DismissalKind kind) => kind switch
    {
        DismissalKind.DuplicatePair => "duplicate_pair",
        DismissalKind.Upscale => "upscale",
        _ => "unsupported",
    };
}
