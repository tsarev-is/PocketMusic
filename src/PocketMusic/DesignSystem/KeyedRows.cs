using System.Collections.ObjectModel;
using System.Collections.Specialized;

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
        Action<T, T>? keep = null) where T : class where TKey : notnull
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

        // Compare only surviving rows. A download can change section as a heading appears or disappears.
        var order = next;
        HashSet<TKey>? kept = null;
        if (shown.Count != next.Count)
        {
            kept = shown.Select(key).ToHashSet();
            order = next.Where(row => kept.Contains(key(row))).ToArray();
        }

        if (shown.Count == order.Count)
        {
            var first = 0;
            var last = order.Count - 1;
            bool Same(int from, int to) => EqualityComparer<TKey>.Default.Equals(key(shown[from]), key(order[to]));
            while (first <= last && Same(first, first)) first++;
            while (last > first && Same(last, last)) last--;
            if (first < last)
            {
                // A single move shifts every row in between by one place.
                var span = Enumerable.Range(first, last - first);
                if (Same(last, first) && span.All(i => Same(i, i + 1)))
                    shown.Move(last, first);
                else if (Same(first, last) && span.All(i => Same(i + 1, i)))
                    shown.Move(first, last);
                else if (shown is ResettableRows<T> batch && last - first > 32)
                {
                    // A long permutation can move nearly every entry. Keep the row objects and notify the list once.
                    var old = shown.ToDictionary(key);
                    batch.Reset(next.Select(row => old.TryGetValue(key(row), out var prior) ? Reuse(prior, row) : row).ToArray());
                    return;
                }
            }
        }

        for (var i = 0; i < next.Count; i++)
        {
            var wanted = key(next[i]);
            if (kept != null && !kept.Contains(wanted))
            {
                shown.Insert(i, next[i]);
                continue;
            }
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

            var row = Reuse(shown[i], next[i]);
            if (!ReferenceEquals(row, shown[i])) shown[i] = row;
        }

        while (shown.Count > next.Count)
        {
            shown.RemoveAt(shown.Count - 1);
        }

        T Reuse(T prior, T fresh)
        {
            if (!looksTheSame(prior, fresh)) return fresh;
            keep?.Invoke(prior, fresh);
            return prior;
        }
    }
}

internal sealed class ResettableRows<T> : ObservableCollection<T>
{
    internal void Reset(IEnumerable<T> rows)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var row in rows) Items.Add(row);
        OnPropertyChanged(new(nameof(Count)));
        OnPropertyChanged(new("Item[]"));
        OnCollectionChanged(new(NotifyCollectionChangedAction.Reset));
    }
}
