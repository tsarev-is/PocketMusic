using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace PocketMusic.Views;

public partial class FolderStepView : UserControl
{
    public FolderStepView()
    {
        InitializeComponent();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        // When the step appears, focus starts on its heading.
        if (change.Property == IsVisibleProperty && change.GetNewValue<bool>())
        {
            Dispatcher.UIThread.Post(() => TitleText.Focus(), DispatcherPriority.Loaded);
        }
    }
}
