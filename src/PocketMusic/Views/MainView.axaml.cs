using System.ComponentModel;
using Avalonia.Controls;
using PocketMusic.ViewModels;

namespace PocketMusic.Views;

public partial class MainView : UserControl
{
    private AccessGateViewModel? _gate;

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

        UpdateCovered();
    }

    private void OnGateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AccessGateViewModel.IsVisible))
        {
            UpdateCovered();
        }
    }

    /// <summary>
    /// While the access screen is shown, the content under it is out of reach for touch, keyboard and the screen reader.
    /// </summary>
    /// <remarks>
    /// Hidden, not only disabled: a raw accessibility view on a container still exposes its children to TalkBack.
    /// </remarks>
    private void UpdateCovered()
    {
        var covered = _gate?.IsVisible == true;
        foreach (Control control in new Control[] { ScanStatus, Below })
        {
            control.IsVisible = !covered;
        }
    }
}
