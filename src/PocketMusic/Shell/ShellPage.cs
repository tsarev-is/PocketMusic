using Avalonia;
using Avalonia.Controls;

namespace PocketMusic.Shell;

/// <summary>
/// A screen in the stack of a tab: its view model, a way to make its view, and the scroll anchor kept while the view is detached.
/// </summary>
public sealed class ShellPage
{
    private readonly Func<object, Control> _createView;

    /// <summary>
    /// Creates a page.
    /// </summary>
    /// <param name="viewModel">
    /// The view model of the screen.
    /// </param>
    /// <param name="createView">
    /// Creates the view for the view model.
    /// </param>
    /// <param name="target">
    /// What the page shows, or <see langword="null"/> for a tab root.
    /// </param>
    /// <param name="availableWithoutCollection">
    /// Whether this page handles an unavailable collection itself.
    /// </param>
    public ShellPage(object viewModel, Func<object, Control> createView, NavRef? target = null, bool availableWithoutCollection = false)
    {
        ViewModel = viewModel;
        _createView = createView;
        Target = target;
        AvailableWithoutCollection = availableWithoutCollection;
    }

    /// <summary>
    /// Gets the view model of the screen.
    /// </summary>
    public object ViewModel { get; }

    /// <summary>
    /// Gets what the page shows, or <see langword="null"/> for a tab root.
    /// </summary>
    public NavRef? Target { get; }

    public bool AvailableWithoutCollection { get; }

    /// <summary>
    /// Gets the live view while the page is the top of its stack.
    /// </summary>
    public Control? View { get; private set; }

    /// <summary>
    /// Gets or sets the scroll position kept while the view is detached.
    /// </summary>
    public Vector? ScrollAnchor { get; set; }

    /// <summary>
    /// Returns the live view, making it on first use.
    /// </summary>
    /// <returns>
    /// The view.
    /// </returns>
    public Control GetOrCreateView()
    {
        if (View is null)
        {
            View = _createView(ViewModel);
            View.DataContext ??= ViewModel;
        }

        return View;
    }

    /// <summary>
    /// Releases the view and dismisses its model when the page leaves the stack.
    /// </summary>
    public void ReleaseView()
    {
        if (ViewModel is IDismissOnReturn page)
            page.Dismiss();
        View = null;
    }

    /// <summary>
    /// Forgets the view without dismissing the model, so the next show builds it again (after a language change).
    /// </summary>
    public void DropView()
    {
        View = null;
    }
}
