using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.ViewModels;

namespace PocketMusic.Views;

/// <summary>
/// Shows the outbound journal.
/// </summary>
public partial class OutboundLogView : UserControl
{
    /// <summary>
    /// Initializes the privacy view.
    /// </summary>
    public OutboundLogView()
    {
        InitializeComponent();
        var list = (Control)Content!;
        Content = null;
        Content = SettingsLayout.PageWithContent(Strings.PrivacyLogTitle, WideLayout.Center(list), isColumn: true);

        Entries.ItemTemplate = new FuncDataTemplate<OutboundLogRow>((row, _) =>
        {
            if (row is null) return null;
            if (!row.IsHeading)
                return new SettingsRow(row.Text) { Description = row.Detail };

            var heading = SettingsLayout.Heading(row.Text, "Title2", 2);
            AutomationProperties.SetAutomationId(heading, HeadingMarker.Prefix + row.HeadingId);
            return heading;
        });
        Loaded += (_, _) => (DataContext as OutboundLogViewModel)?.RefreshCommand.Execute(null);
        Unloaded += (_, _) => (DataContext as OutboundLogViewModel)?.RefreshCommand.Cancel();
    }
}
