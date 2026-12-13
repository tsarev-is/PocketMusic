using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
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
        Content = SettingsLayout.PageWithContent(Strings.PrivacyLogTitle, list);

        Entries.ItemTemplate = new FuncDataTemplate<OutboundLogRow>((row, _) =>
        {
            if (row is null) return null;
            if (!row.IsHeading)
                return new SettingsRow(row.Text) { Description = row.Detail };

            var heading = SettingsLayout.Heading(row.Text, "Title2", 2);
            AutomationProperties.SetAutomationId(heading, HeadingMarker.Prefix + row.HeadingId);
            return heading;
        });
        Entries.TemplateApplied += (_, args) =>
        {
            if (args.NameScope.Find<ScrollViewer>("PART_ScrollViewer") is { } scroller)
                ScrollIndicator.ShowWhileScrolling(scroller);
        };
        Loaded += (_, _) => (DataContext as OutboundLogViewModel)?.RefreshCommand.Execute(null);
        Unloaded += (_, _) => (DataContext as OutboundLogViewModel)?.RefreshCommand.Cancel();
    }
}
