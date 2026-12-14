using Avalonia.Controls;
using Avalonia.Threading;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Shell;

namespace PocketMusic.Recommendations;

/// <summary>
/// Tells which recommended rows of a page stood on the screen for a second. Looks only while a row is still waiting for its second and
/// nothing covers the page.
/// </summary>
internal sealed class RowWatcher
{
    private readonly Control _view;
    private readonly object _page;
    private readonly Func<ShellViewModel?> _shellOf;
    private readonly Func<IReadOnlyCollection<long>> _onScreen;
    private readonly Action<IReadOnlyCollection<long>> _shown;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly VisibleRows _rows;
    private ShellViewModel? _shell;
    private SheetHost? _sheets;
    private TabStack? _stack;
    private bool _attached;

    /// <summary>
    /// Follows a page while it is attached.
    /// </summary>
    /// <param name="view">
    /// The page.
    /// </param>
    /// <param name="page">
    /// Its view model, as the shell knows the page.
    /// </param>
    /// <param name="shell">
    /// Finds the shell, or <see langword="null"/> outside it.
    /// </param>
    /// <param name="clock">
    /// The clock.
    /// </param>
    /// <param name="onScreen">
    /// The rows between the edges of the list now.
    /// </param>
    /// <param name="shown">
    /// Takes the rows that have been there for a second.
    /// </param>
    internal RowWatcher(Control view, object page, Func<ShellViewModel?> shell, TimeProvider clock, Func<IReadOnlyCollection<long>> onScreen,
        Action<IReadOnlyCollection<long>> shown)
    {
        (_view, _page, _shellOf, _onScreen, _shown) = (view, page, shell, onScreen, shown);
        _rows = new VisibleRows(clock);
        _timer.Tick += (_, _) => Observe();
        ViewLifetime.While(view, Attach, Detach);
    }

    /// <summary>
    /// A new edition can show the same track again.
    /// </summary>
    internal void Reset()
    {
        _rows.Reset();
        Watch();
    }

    /// <summary>
    /// Looks again after rows were added or the list moved.
    /// </summary>
    internal void Watch()
    {
        if (OnScreen)
        {
            _timer.Start();
        }
        else
        {
            _timer.Stop();
            _rows.Interrupt();
        }
    }

    /// <summary>
    /// Looks which rows stand on the screen now: one tick of the timer.
    /// </summary>
    internal void Observe()
    {
        var shown = _rows.Observe(OnScreen ? _onScreen() : []);
        if (shown.Count > 0)
        {
            _shown(shown);
        }

        if (!_rows.IsWaiting || !OnScreen)
        {
            _timer.Stop();
        }
    }

    private bool OnScreen => _attached && _view.IsEffectivelyVisible && (_shell is not { } shell ||
        !shell.IsInBackground && !shell.IsContentCovered && !shell.IsNowPlayingOpen && !shell.IsCarModeOpen &&
        shell.Surface?.HasSheet != true && shell.SelectedTab.Stack.Top.ViewModel == _page);

    private void Attach()
    {
        _attached = true;
        _shell = _shellOf();
        _sheets = (_shell?.Surface as ShellView)?.Sheets;
        if (_shell is not null)
        {
            _stack = _shell.Tabs.FirstOrDefault(tab => tab.Stack.Top.ViewModel == _page)?.Stack;
            if (_stack != null) _stack.Changed += OnStackChanged;
            _shell.PropertyChanged += OnShell;
        }

        if (_sheets is not null)
        {
            _sheets.Closed += OnSheetClosed;
        }
    }

    private void Detach()
    {
        _attached = false;
        if (_stack != null) _stack.Changed -= OnStackChanged;
        _stack = null;
        if (_shell is not null)
        {
            _shell.PropertyChanged -= OnShell;
        }

        if (_sheets is not null)
        {
            _sheets.Closed -= OnSheetClosed;
        }

        Watch();
    }

    // A quick return may reuse the page before the outgoing transition detaches it.
    private void OnStackChanged(StackChange change)
    {
        if (change.From.ViewModel == _page)
        {
            _timer.Stop();
            _rows.Interrupt();
        }
        else if (change.To.ViewModel == _page)
        {
            Watch();
        }
    }

    private void OnShell(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.SelectedTab) or nameof(ShellViewModel.IsNowPlayingOpen) or nameof(ShellViewModel.IsInBackground)
            or nameof(ShellViewModel.IsContentCovered) or nameof(ShellViewModel.IsCarModeOpen))
        {
            Watch();
        }
    }

    // Nothing tells that a sheet opens, and a short one may come and go between two looks of the timer.
    private void OnSheetClosed(BottomSheet sheet)
    {
        _rows.Interrupt();
        Watch();
    }
}
