using System.ComponentModel;
using Avalonia.Controls;
using PocketMusic.Core.Text;

namespace PocketMusic.Shell;

/// <summary>
/// A model that holds resources only while a view observes it.
/// </summary>
internal interface IObservedRow
{
    void Attach();
    void Detach();
}

/// <summary>
/// Listens to view models only while a view is in the tree: the view models are singletons that outlive their views.
/// </summary>
internal static class ViewLifetime
{
    /// <summary>
    /// Runs <paramref name="changed"/> on every property change of <paramref name="source"/> while <paramref name="view"/> is attached,
    /// and once with <see langword="null"/> on every attach.
    /// </summary>
    /// <param name="view">
    /// The view.
    /// </param>
    /// <param name="source">
    /// The view model.
    /// </param>
    /// <param name="changed">
    /// The update, given the property name.
    /// </param>
    public static void Observe(Control view, INotifyPropertyChanged source, Action<string?> changed)
    {
        void OnChanged(object? sender, PropertyChangedEventArgs e) => changed(e.PropertyName);
        view.AttachedToVisualTree += (_, _) =>
        {
            source.PropertyChanged -= OnChanged;
            source.PropertyChanged += OnChanged;
            changed(null);
        };
        view.DetachedFromVisualTree += (_, _) => source.PropertyChanged -= OnChanged;
        if (source is IObservedRow row) While(view, row.Attach, row.Detach);
    }

    internal static void ObserveLanguage(Control view, Action render) =>
        While(view, () => UiLanguage.Changed += render, () => UiLanguage.Changed -= render);

    /// <summary>
    /// Subscribes to an event while <paramref name="view"/> is attached.
    /// </summary>
    /// <param name="view">
    /// The view.
    /// </param>
    /// <param name="subscribe">
    /// Adds the handler.
    /// </param>
    /// <param name="unsubscribe">
    /// Removes the handler.
    /// </param>
    public static void While(Control view, Action subscribe, Action unsubscribe)
    {
        var attached = false;
        view.AttachedToVisualTree += (_, _) =>
        {
            if (!attached)
            {
                attached = true;
                subscribe();
            }
        };
        view.DetachedFromVisualTree += (_, _) =>
        {
            if (attached)
            {
                attached = false;
                unsubscribe();
            }
        };
    }
}
