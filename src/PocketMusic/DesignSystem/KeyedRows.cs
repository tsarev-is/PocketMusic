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
    internal static void Apply<T>(ObservableCollection<T> shown, IReadOnlyList<T> next, Func<T, string> key) where T : class
    {
        for (var i = 0; i < next.Count; i++)
        {
            if (i < shown.Count && shown[i].Equals(next[i]))
            {
                continue;
            }

            var existing = -1;
            for (var j = i; j < shown.Count && existing < 0; j++)
            {
                if (key(shown[j]) == key(next[i]))
                {
                    existing = j;
                }
            }

            if (existing < 0)
            {
                shown.Insert(i, next[i]);
                continue;
            }

            if (existing > i)
            {
                shown.Move(existing, i);
            }

            if (!shown[i].Equals(next[i]))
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
