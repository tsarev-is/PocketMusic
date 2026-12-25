using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Settings;
using PocketMusic.Core.Sharing;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Settings;

/// <summary>
/// Shows version, updates, the site, privacy controls, licenses and diagnostics.
/// </summary>
internal sealed class AboutSettingsView : SettingsPageView
{
    internal AboutSettingsView(SettingsViewModel model, ISourceLinkLauncher? browser = null) : base(model, SettingsParts.None)
    {
        var version = new SettingsCard(Row(Strings.SettingsVersion, Strings.SettingsInfo, value: model.Version));
        if (model.Updates is { } updates)
            version.Children.AddRange(UpdateRows(updates));
        // The site of the app opens in the browser: what the app does, its download and the questions about it.
        if (browser is not null)
            version.Children.Add(new SettingsRow(Strings.SettingsSite, Strings.SettingsOpen, () => browser.Open(new Uri(ShareLinks.Site)))
            {
                Value = ShareLinks.Site["https://".Length..].TrimEnd('/'),
                PlaceValueBelowLabel = true,
                OpensPage = true,
            });
        SettingsRow diagnostics = null!;
        diagnostics = new SettingsRow(DiagnosticsTexts.Title, Strings.SettingsAction, () => OpenExport(diagnostics))
            { OpensPage = true };
        Content = SettingsLayout.CardPage(Strings.SettingsAbout, version,
            SettingsLayout.SectionHeading(Strings.SettingsPrivacy),
            new SettingsCard(Link(Strings.PrivacyServicesTitle, new SettingsExternalServicesRef()),
                Link(Strings.PrivacyLogTitle, new SettingsOutboundLogRef())),
            new SettingsCard(Link(Strings.SettingsLicenses, new SettingsLicensesRef()), diagnostics));
    }

    private static SettingsRow[] UpdateRows(AppUpdateViewModel updates)
    {
        var update = Row(Strings.Updates_Title, Strings.SettingsAction, async () => await updates.RunAsync());
        update.Name = "AppUpdateRow";
        update.PlaceValueBelowLabel = true;
        var automatic = Toggle(Strings.Updates_Automatic, () => updates.Automatic = !updates.Automatic);
        automatic.Name = "AppUpdateAutomatic";
        automatic.Description = HostFeatures.Current.IsPhone ? Strings.Updates_AutomaticHint : Strings.Updates_AutomaticHintComputer;
        void Render()
        {
            update.Value = updates.Status;
            update.SetRowActionLabel(updates.Action ?? string.Empty);
            update.IsEnabled = updates.Action is not null;
            automatic.IsOn = updates.Automatic;
        }
        Render();
        update.AttachedToVisualTree += (_, _) =>
        {
            updates.Changed += Render;
            updates.StartObserving();
            Render();
        };
        update.DetachedFromVisualTree += (_, _) =>
        {
            updates.Changed -= Render;
            updates.StopObserving();
        };
        return [update, automatic];
    }

    private void OpenExport(SettingsRow source)
    {
        if (SheetHost is not { } host) return;
        var toggle = Toggle(Strings.SettingsScrub, async () => await Model.SetAsync(SettingsKeys.ScrubExport, !Model.Scrub));
        toggle.IsOn = Model.Scrub;
        var share = SettingsLayout.Button(DiagnosticsTexts.Share, async () =>
        {
            host.TryCloseTop();
            await Model.ExportAsync();
        }, "primary");
        var list = new StackPanel { Name = "DiagnosticsExits" };
        void Fill()
        {
            list.Children.Clear();
            list.Children.Add(SettingsLayout.Heading(DiagnosticsTexts.ExitsHeading, "Headline", 2));
            foreach (var line in Model.RecentExits().DefaultIfEmpty(DiagnosticsTexts.NoExits))
            {
                var text = SettingsLayout.Text(line, "Subhead");
                AutomationProperties.SetName(text, line);
                list.Children.Add(text);
            }
        }

        var body = new StackPanel { Children = { list, toggle } };
        var sheet = new BottomSheet(SettingsLayout.Heading(DiagnosticsTexts.Title), body, share);
        void Refresh() => Dispatcher.UIThread.Post(Fill);
        ViewLifetime.While(sheet, () => { Model.ExitsChanged += Refresh; Fill(); }, () => Model.ExitsChanged -= Refresh);
        ViewLifetime.Observe(sheet, Model, property =>
        {
            if (property is null or nameof(SettingsViewModel.Scrub)) toggle.IsOn = Model.Scrub;
        });
        host.Show(sheet, source.FocusTarget);
    }
}
