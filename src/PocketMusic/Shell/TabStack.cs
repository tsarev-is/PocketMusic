namespace PocketMusic.Shell;

/// <summary>
/// How a stack changed.
/// </summary>
public enum StackChangeKind
{
    /// <summary>
    /// A page was opened on top.
    /// </summary>
    Push,

    /// <summary>
    /// The top page was closed.
    /// </summary>
    Pop,

    /// <summary>
    /// Every page above the root was closed.
    /// </summary>
    PopToRoot,
}

/// <summary>
/// A change of a stack.
/// </summary>
/// <param name="Kind">
/// How it changed.
/// </param>
/// <param name="From">
/// The top page before.
/// </param>
/// <param name="To">
/// The top page after.
/// </param>
public sealed record StackChange(StackChangeKind Kind, ShellPage From, ShellPage To);

/// <summary>
/// The screens of one tab: the root at the bottom and the pages opened on top of it.
/// </summary>
public sealed class TabStack
{
    private readonly List<ShellPage> _pages;

    /// <summary>
    /// Creates a stack with only the root.
    /// </summary>
    /// <param name="root">
    /// The root of the tab.
    /// </param>
    public TabStack(ShellPage root)
    {
        _pages = [root];
    }

    /// <summary>
    /// Raised after every change.
    /// </summary>
    public event Action<StackChange>? Changed;

    /// <summary>
    /// Gets the root page.
    /// </summary>
    public ShellPage Root => _pages[0];

    /// <summary>
    /// Gets the page on top.
    /// </summary>
    public ShellPage Top => _pages[^1];

    /// <summary>
    /// Gets the pages from the root to the top.
    /// </summary>
    public IReadOnlyList<ShellPage> Pages => _pages;

    /// <summary>
    /// Gets whether a page above the root is open.
    /// </summary>
    public bool CanPop => _pages.Count > 1;

    /// <summary>
    /// Opens a page on top.
    /// </summary>
    /// <param name="page">
    /// The page.
    /// </param>
    public void Push(ShellPage page)
    {
        var from = Top;
        _pages.Add(page);
        Changed?.Invoke(new(StackChangeKind.Push, from, page));
    }

    /// <summary>
    /// Takes the page of a target out from under the others, so that it stands in the stack once when it opens on top again.
    /// </summary>
    /// <typeparam name="T">
    /// The type of the target.
    /// </typeparam>
    public void DropBelowTop<T>()
        where T : NavRef
    {
        if (_pages.Find(page => page != Top && page.Target is T) is { } below)
        {
            below.ReleaseView();
            _pages.Remove(below);
        }
    }

    /// <summary>
    /// Closes the top page.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> on the root.
    /// </returns>
    public bool Pop()
    {
        if (!CanPop)
        {
            return false;
        }

        var from = Top;
        _pages.RemoveAt(_pages.Count - 1);
        from.ReleaseView();
        Changed?.Invoke(new(StackChangeKind.Pop, from, Top));
        return true;
    }

    /// <summary>
    /// Closes every page above the root.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> on the root.
    /// </returns>
    public bool PopToRoot()
    {
        if (!CanPop)
        {
            return false;
        }

        var from = Top;
        foreach (var page in _pages.Skip(1))
        {
            page.ReleaseView();
        }

        _pages.RemoveRange(1, _pages.Count - 1);
        Changed?.Invoke(new(StackChangeKind.PopToRoot, from, Top));
        return true;
    }
}
