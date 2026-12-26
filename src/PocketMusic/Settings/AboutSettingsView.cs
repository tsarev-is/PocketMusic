using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Settings;
using PocketMusic.Core.Sharing;
using PocketMusic.Core.Text;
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
    internal AboutSettingsView(SettingsViewModel model, ISourceLinkLauncher? browser = null, ISystemFacts? system = null) : base(model, SettingsParts.None)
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
        var help = new SettingsCard(diagnostics);
        if (browser is not null)
        {
            SettingsRow report = null!;
            report = new SettingsRow(Strings.Report_Title, Strings.SettingsAction, () => OpenReport(report, browser, system))
                { Name = "ReportBug", Description = Strings.Report_Hint, OpensPage = true };
            help.Children.Insert(0, report);
        }

        help.Children.Insert(0, Link(Strings.SettingsLicenses, new SettingsLicensesRef()));
        Content = SettingsLayout.CardPage(Strings.SettingsAbout, version,
            SettingsLayout.SectionHeading(Strings.SettingsPrivacy),
            new SettingsCard(Link(Strings.PrivacyServicesTitle, new SettingsExternalServicesRef()),
                Link(Strings.PrivacyLogTitle, new SettingsOutboundLogRef())),
            help);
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

    // Everybody can read an issue: this is said before the browser opens it with the version and the system filled in.
    private void OpenReport(SettingsRow source, ISourceLinkLauncher browser, ISystemFacts? system)
    {
        if (SheetHost is not { } host) return;
        var russian = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == UiLanguage.Russian;
        var address = BugReport.Address(russian, Strings.Report_System, Model.Version, HostFeatures.Current.IsPhone, system?.Describe() ?? "");
        var warning = SettingsLayout.Text(Strings.Report_Public, "Subhead");
        warning.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        var result = SettingsLayout.Text("", "Subhead");
        result.Name = "ReportResult";
        result.IsVisible = false;
        AutomationProperties.SetLiveSetting(result, AutomationLiveSetting.Polite);
        void Tell(string text)
        {
            result.Text = text;
            result.IsVisible = true;
        }

        var open = SettingsLayout.Button(Strings.Report_Open, () =>
        {
            if (browser.Open(address)) host.TryCloseTop();
            else Tell(Strings.Report_NoBrowser);
        }, "primary");
        open.Name = "ReportOpen";
        // A browser that was asked may still not come up: the link can be taken elsewhere.
        var copy = SettingsLayout.Button(Strings.Report_CopyLink, async () => Tell(await CopyAsync(address.AbsoluteUri) ? Strings.Share_LinkCopied : Strings.Transfer_CopyFailed), "secondary");
        copy.Name = "ReportCopy";
        host.Show(new BottomSheet(SettingsLayout.Heading(Strings.Report_Title),
            new StackPanel { Spacing = 12, Children = { SettingsLayout.Text(Strings.Report_Intro), warning, result } }, SettingsLayout.Answers(open, copy)), source.FocusTarget);
    }

    private async Task<bool> CopyAsync(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return false;
        try
        {
            await clipboard.SetTextAsync(text);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Another program may hold the clipboard.
            return false;
        }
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
