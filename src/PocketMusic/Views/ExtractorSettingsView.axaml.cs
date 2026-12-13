using Avalonia.Controls;
using Avalonia.Data;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.ViewModels;

namespace PocketMusic.Views;

/// <summary>
/// Settings content for yt-dlp, hosted by Sources.
/// </summary>
public partial class ExtractorSettingsView : UserControl
{
    public ExtractorSettingsView()
    {
        InitializeComponent();
        var scroller = (ScrollViewer)Content!;
        Content = null;
        Content = SettingsLayout.PageWithList(Strings.ExtractorTitle, scroller);

        var automatic = SettingsLayout.Toggle(Strings.ExtractorAutomatic, () =>
        {
            if (DataContext is ExtractorSettingsViewModel model)
                model.AutomaticUpdates = !model.AutomaticUpdates;
        });
        automatic.Description = Strings.PrivacyUpdateHint;
        automatic.Bind(SettingsRow.IsOnProperty, CompiledBinding.Create((ExtractorSettingsViewModel model) => model.AutomaticUpdates));
        AutomaticCheck.Content = new SettingsCard(automatic);
    }
}
