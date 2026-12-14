using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Views;

public partial class FolderStepView : UserControl
{
    public FolderStepView()
    {
        InitializeComponent();
        ReportSearch();
        SearchProgress.PropertyChanged += (_, change) =>
        {
            if (change.Property == IsVisibleProperty && change.GetNewValue<bool>()) ReportSearch();
        };
    }

    private void ReportSearch() => SearchProgress.ReportFraction(ImportTexts.Searching, null);

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        ErrorSlot.Content = DataContext is FolderStepViewModel step
            ? new ErrorState(ImportTexts.SearchFailed, Strings.Stats_TryAgain, "", step.RetryCommand) { Name = "SearchError" } : null;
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
