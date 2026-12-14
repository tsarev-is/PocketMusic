using System.Collections.ObjectModel;

namespace PocketMusic.DesignSystem;

/// <summary>
/// Brings a list on the screen up to date without touching the rows that did not change: they keep their controls and the focus.
/// </summary>
internal static class KeyedRows
{
    /// <summary>
    /// Turns the shown rows into the new ones.
    /// </summary>
    /// <param name="shown">
    /// The rows on the screen.
    /// </param>
    /// <param name="next">
    /// The rows that should be there.
    /// </param>
    /// <param name="key">
    /// What identifies a row whatever it shows.
    /// </param>
    /// <typeparam name="T">
    /// The row; equal rows look the same.
    /// </typeparam>
    internal static void Apply<T>(ObservableCollection<T> shown, IReadOnlyList<T> next, Func<T, string> key) where T : class =>
        Apply(shown, next, key, (old, fresh) => old.Equals(fresh));

    /// <summary>
    /// Turns the shown rows into the new ones, for rows that carry more than they show.
    /// </summary>
    /// <param name="shown">
    /// The rows on the screen.
    /// </param>
    /// <param name="next">
    /// The rows that should be there.
    /// </param>
    /// <param name="key">
    /// What identifies a row whatever it shows.
    /// </param>
    /// <param name="looksTheSame">
    /// Whether the control of the shown row can stand for the new one.
    /// </param>
    /// <param name="keep">
    /// Takes over into a row that stays what the new one carries and does not show.
    /// </param>
    /// <typeparam name="T">
    /// The row.
    /// </typeparam>
    /// <typeparam name="TKey">
    /// What identifies it.
    /// </typeparam>
    internal static void Apply<T, TKey>(ObservableCollection<T> shown, IReadOnlyList<T> next, Func<T, TKey> key, Func<T, T, bool> looksTheSame,
        Action<T, T>? keep = null) where T : class
    {
        // What is gone goes first: otherwise every row after it would have to be moved past it.
        var keys = next.Select(key).ToHashSet();
        for (var i = shown.Count - 1; i >= 0; i--)
        {
            if (!keys.Contains(key(shown[i])))
            {
                shown.RemoveAt(i);
            }
        }

        for (var i = 0; i < next.Count; i++)
        {
            var wanted = key(next[i]);
            var existing = i;
            while (existing < shown.Count && !EqualityComparer<TKey>.Default.Equals(key(shown[existing]), wanted))
            {
                existing++;
            }

            if (existing >= shown.Count)
            {
                shown.Insert(i, next[i]);
                continue;
            }

            if (existing > i)
            {
                shown.Move(existing, i);
            }

            if (looksTheSame(shown[i], next[i]))
            {
                keep?.Invoke(shown[i], next[i]);
            }
            else
            {
                shown[i] = next[i];
            }
        }

        while (shown.Count > next.Count)
        {
            shown.RemoveAt(shown.Count - 1);
        }
    }
}
