using Avalonia.Controls;

namespace PocketMusic.Shell;

/// <summary>
/// Page factories registered by the changes that own the screens (library, settings): the shell knows none of them.
/// </summary>
public sealed class PageRegistry
{
    private readonly Dictionary<Type, Func<NavRef, ShellPage>> _factories = [];

    /// <summary>
    /// Registers the screen of a target type.
    /// </summary>
    /// <typeparam name="T">
    /// Target type.
    /// </typeparam>
    /// <param name="viewModel">
    /// Creates the view model of the screen.
    /// </param>
    /// <param name="view">
    /// Creates the view of the screen for its view model.
    /// </param>
    /// <param name="availableWithoutCollection">
    /// Keeps the page available while the collection permission gate is active.
    /// </param>
    public void Register<T>(Func<T, object> viewModel, Func<object, Control> view, bool availableWithoutCollection = false)
        where T : NavRef
    {
        _factories[typeof(T)] = target => new ShellPage(viewModel((T)target), view, target, availableWithoutCollection);
    }

    /// <summary>
    /// Tells whether a screen for the target is registered.
    /// </summary>
    /// <param name="target">
    /// The screen to open.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when registered.
    /// </returns>
    public bool CanCreate(NavRef target)
    {
        return _factories.ContainsKey(target.GetType());
    }

    /// <summary>
    /// Creates the page of a target.
    /// </summary>
    /// <param name="target">
    /// The screen to open.
    /// </param>
    /// <returns>
    /// The page, or <see langword="null"/> when no screen is registered.
    /// </returns>
    public ShellPage? Create(NavRef target)
    {
        return _factories.TryGetValue(target.GetType(), out var create) ? create(target) : null;
    }
}
