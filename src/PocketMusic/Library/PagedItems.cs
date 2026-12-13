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

    // Keep the ListBox and its scrolling surface attached. Only realized slots need new templates.
    public void RefreshFrom(PagedItems next, int firstRealized, int lastRealized)
    {
        var old = new PagedItems { blocks = blocks, Count = Count };
        blocks = next.blocks;
        Count = next.Count;
        int common = Math.Min(old.Count, Count);
        if (Count > common)
            CollectionChanged?.Invoke(this, new(NotifyCollectionChangedAction.Add, Slice(next, common, Count - common), common));
        if (old.Count > common)
            CollectionChanged?.Invoke(this, new(NotifyCollectionChangedAction.Remove, Slice(old, common, old.Count - common), common));
        int end = Math.Min(common, lastRealized + 1);
        if (firstRealized >= 0 && end > firstRealized)
            CollectionChanged?.Invoke(this, new(NotifyCollectionChangedAction.Replace,
                Slice(next, firstRealized, end - firstRealized), Slice(old, firstRealized, end - firstRealized), firstRealized));
    }

    public async Task<int> IndexOfRowAsync(ListSpec spec, long id)
    {
        foreach (var block in blocks)
        {
            var first = block.Slot(0);
            if (first.Spec != spec || first.Source == null) continue;
            var index = await first.Source.IndexOfAsync(id);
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
