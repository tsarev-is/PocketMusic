using System.Collections;
using System.Collections.Specialized;
using Avalonia.Controls;
using PocketMusic.Core.Library.Ui;

namespace PocketMusic.Library;

// ListBox asks for the indices in its viewport. Neither placeholders nor track models are allocated for the rest.
internal sealed record ListSlot(LibraryListSource? Source, ListSpec? Spec, int Index, Control? Content = null, int Columns = 1, int Length = 1)
{
    // Avalonia falls back to the item string for an unnamed list container.
    public override string ToString() => string.Empty;
}
internal sealed class PagedItems : IList, INotifyCollectionChanged
{
    private List<(int Start, int Count, Func<int, ListSlot> Slot)> blocks = [];
    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    // What has to change inside the kept controls once this list is the shown one, and not while it is being read: the finger may hold them.
    private readonly List<Action> updates = [];

    public void WhenShown(Action update) => updates.Add(update);

    public void Shown()
    {
        foreach (var update in updates) update();
        updates.Clear();
    }

    // Keep the ListBox and its scrolling surface attached. Only realized slots need new templates, and of them only those that changed:
    // a slot made anew shows its covers a moment later.
    public void RefreshFrom(PagedItems next, int firstRealized, int lastRealized, IReadOnlySet<int> unchanged)
    {
        var old = new PagedItems { blocks = blocks, Count = Count };
        blocks = next.blocks;
        Count = next.Count;
        int common = Math.Min(old.Count, Count);
        // The same controls at the end (the shelf under the tracks of an album) stay in their containers: rows come and go before them.
        int tail = 0;
        while (tail < common && ((ListSlot)old[old.Count - 1 - tail]!).Content is { } last &&
            ReferenceEquals(last, ((ListSlot)this[Count - 1 - tail]!).Content)) tail++;
        common -= tail;
        if (Count > old.Count)
            CollectionChanged?.Invoke(this, new(NotifyCollectionChangedAction.Add, Slice(next, common, Count - old.Count), common));
        if (old.Count > Count)
            CollectionChanged?.Invoke(this, new(NotifyCollectionChangedAction.Remove, Slice(old, common, old.Count - Count), common));
        int end = Math.Min(common, lastRealized + 1);
        if (firstRealized < 0) return;
        for (var start = firstRealized; start < end; start++)
        {
            if (unchanged.Contains(start)) continue;
            var length = 1;
            while (start + length < end && !unchanged.Contains(start + length)) length++;
            CollectionChanged?.Invoke(this, new(NotifyCollectionChangedAction.Replace, Slice(next, start, length), Slice(old, start, length), start));
            start += length;
        }
    }

    /// <summary>
    /// Puts other rows between a control and the last controls of the page, all of which stay in their places.
    /// </summary>
    /// <param name="control">
    /// The control the rows follow.
    /// </param>
    /// <param name="rows">
    /// The rows, none to take away those that are shown.
    /// </param>
    public void ReplaceRowsAfter(Control control, PagedItems rows)
    {
        var at = blocks.FindIndex(block => ReferenceEquals(block.Slot(0).Content, control));
        if (at < 0) return;
        // The rows of a list and the buttons over them end at the first control that follows the last such row.
        var last = blocks.FindLastIndex(block => block.Slot(0).Source is not null);
        var next = new PagedItems();
        foreach (var block in blocks.Take(at + 1).Concat(rows.blocks).Concat(blocks.Skip(Math.Max(at, last) + 1)))
            next.Add(block.Count, block.Slot);
        RefreshFrom(next, -1, -1, new HashSet<int>());
    }

    public async Task<int> IndexOfRowAsync(ListSpec spec, long id, bool byEntry)
    {
        foreach (var block in blocks)
        {
            var first = block.Slot(0);
            if (first.Spec != spec || first.Source == null) continue;
            var index = byEntry ? await first.Source.IndexOfEntryAsync(id) : await first.Source.IndexOfAsync(id);
            if (index >= 0) return block.Start + index / first.Columns;
        }
        return -1;
    }

    private static IList Slice(PagedItems items, int start, int length)
    {
        var slice = new PagedItems();
        slice.Add(length, index => (ListSlot)items[start + index]!);
        return slice;
    }

    public int Count { get; private set; }

    public void Add(Control control) => Add(1, _ => new(null, null, 0, control));
    public void Add(LibraryListSource source, ListSpec spec, int count, int columns = 1)
        => Add((count + columns - 1) / columns, i => new(source, spec, i * columns, null, columns, Math.Min(columns, count - i * columns)));

    private void Add(int count, Func<int, ListSlot> slot)
    {
        if (count == 0) return;
        blocks.Add((Count, count, slot));
        Count += count;
    }

    public object? this[int index]
    {
        get
        {
            foreach (var b in blocks)
                if (index >= b.Start && index < b.Start + b.Count) return b.Slot(index - b.Start);
            throw new ArgumentOutOfRangeException(nameof(index));
        }
        set => throw new NotSupportedException();
    }

    public int IndexOf(object? value)
    {
        if (value is not ListSlot slot) return -1;
        foreach (var b in blocks)
        {
            var first = b.Slot(0);
            if (first.Source == slot.Source && first.Content == slot.Content) return b.Start + slot.Index / slot.Columns;
        }
        return -1;
    }

    public IEnumerator GetEnumerator()
    {
        for (var i = 0; i < Count; i++) yield return this[i];
    }

    public bool Contains(object? value) => IndexOf(value) >= 0;
    public void CopyTo(Array array, int index) { foreach (var item in this) array.SetValue(item, index++); }
    public bool IsReadOnly => true;
    public bool IsFixedSize => true;
    public bool IsSynchronized => false;
    public object SyncRoot => this;
    int IList.Add(object? value) => throw new NotSupportedException();
    public void Clear() => throw new NotSupportedException();
    public void Insert(int index, object? value) => throw new NotSupportedException();
    public void Remove(object? value) => throw new NotSupportedException();
    public void RemoveAt(int index) => throw new NotSupportedException();
}
