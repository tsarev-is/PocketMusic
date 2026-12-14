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

        var kept = shown.Select(key).ToHashSet();
        // Compare only surviving rows. A download can change section as a heading appears or disappears.
        var order = shown.Count == next.Count ? next : next.Where(row => kept.Contains(key(row))).ToArray();
        if (shown.Count == order.Count)
        {
            var first = 0;
            var last = order.Count - 1;
            bool Same(int from, int to) => EqualityComparer<TKey>.Default.Equals(key(shown[from]), key(order[to]));
            while (first <= last && Same(first, first)) first++;
            while (last > first && Same(last, last)) last--;
            if (last > first + 1 && Same(first, last) && Enumerable.Range(first, last - first).All(i => Same(i + 1, i)))
            {
                shown.Move(first, last);
            }
            else if (shown is ResettableRows<T> batch && last - first > 32 &&
                !(Same(last, first) && Enumerable.Range(first, last - first).All(i => Same(i, i + 1))) &&
                Enumerable.Range(first, last - first + 1).Where(i => !Same(i, i)).Skip(32).Any())
            {
                // A shuffle can move nearly every entry. Keep the row objects and notify the list once.
                var old = shown.ToDictionary(key);
                var rows = new List<T>(next.Count);
                foreach (var fresh in next)
                {
                    if (old.TryGetValue(key(fresh), out var row) && looksTheSame(row, fresh))
                    {
                        keep?.Invoke(row, fresh);
                        rows.Add(row);
                    }
                    else rows.Add(fresh);
                }
                batch.Reset(rows);
                return;
            }
        }

        for (var i = 0; i < next.Count; i++)
        {
            var wanted = key(next[i]);
            if (!kept.Contains(wanted))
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
