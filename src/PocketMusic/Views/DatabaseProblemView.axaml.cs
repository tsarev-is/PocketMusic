using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace PocketMusic.Views;

public partial class DatabaseProblemView : UserControl
{
    public DatabaseProblemView()
    {
        InitializeComponent();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        // When the screen appears, focus starts on its heading; reading then goes to the explanation and the buttons.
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
