using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace PocketMusic.Views;

public partial class AccessGateView : UserControl
{
    public AccessGateView()
    {
        InitializeComponent();

        // The text and the button stay a readable column in a wide window.
        if (!HostFeatures.Current.IsPhone && Content is Control column)
        {
            column.MaxWidth = 560;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        // When the screen appears, focus starts on its heading; reading then goes to the explanation and the button.
        if (change.Property == IsVisibleProperty && change.GetNewValue<bool>())
        {
            Dispatcher.UIThread.Post(() => TitleText.Focus(), DispatcherPriority.Loaded);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (IsVisible)
        {
            Dispatcher.UIThread.Post(() => TitleText.Focus(), DispatcherPriority.Loaded);
        }
    }
}
