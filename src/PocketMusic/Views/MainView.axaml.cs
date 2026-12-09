using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PocketMusic.ViewModels;

namespace PocketMusic.Views;

public partial class MainView : UserControl
{
    private AccessGateViewModel? _gate;
    private SafetyOverlaysViewModel? _safety;
    private TopLevel? _topLevel;

    public MainView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_gate is not null)
        {
            _gate.PropertyChanged -= OnGateChanged;
        }

        _gate = (DataContext as MainViewModel)?.AccessGate;
        if (_gate is not null)
        {
            _gate.PropertyChanged += OnGateChanged;
        }

        if (_safety is not null)
        {
            _safety.DatabaseProblem.PropertyChanged -= OnGateChanged;
            _safety.RestoreOffer.PropertyChanged -= OnGateChanged;
            _safety.Restore.PropertyChanged -= OnGateChanged;
        }

        _safety = (DataContext as MainViewModel)?.Safety;
        if (_safety is not null)
        {
            _safety.DatabaseProblem.PropertyChanged += OnGateChanged;
            _safety.RestoreOffer.PropertyChanged += OnGateChanged;
            _safety.Restore.PropertyChanged += OnGateChanged;
        }

        UpdateCovered();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // The system back gesture reaches the top level first: a restore layer that is open closes, one layer per gesture.
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is not null)
        {
            _topLevel.BackRequested += OnBackRequested;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_topLevel is not null)
        {
            _topLevel.BackRequested -= OnBackRequested;
            _topLevel = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// Closes exactly one layer of the restore screen (its password sheet first).
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the back gesture was used.
    /// </returns>
    public bool HandleBack()
    {
        return _safety?.HandleBack() ?? false;
    }

    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (HandleBack())
        {
            e.Handled = true;
        }
    }

    private void OnGateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AccessGateViewModel.IsVisible) or nameof(RestoreViewModel.IsOpen))
        {
            UpdateCovered();
        }
    }

    /// <summary>
    /// While the access screen or a data safety screen is shown, the content under it is out of reach for touch, keyboard and the screen reader.
    /// </summary>
    /// <remarks>
    /// Hidden, not only disabled: a raw accessibility view on a container still exposes its children to TalkBack.
    /// </remarks>
    private void UpdateCovered()
    {
        var covered = _gate?.IsVisible == true || _safety?.IsAnyVisible == true;
        foreach (Control control in new Control[] { ScanStatus, Below })
        {
            control.IsVisible = !covered;
        }
    }
}
