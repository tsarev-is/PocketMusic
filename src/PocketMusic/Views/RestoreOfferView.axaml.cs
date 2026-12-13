using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace PocketMusic.Views;

public partial class RestoreOfferView : UserControl
{
    public RestoreOfferView()
    {
        InitializeComponent();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        // When the step appears, focus starts on its heading; reading then goes to the copy found and the buttons.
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
