using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using PocketMusic.Core.Upgrades;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Downloads;

/// <summary>
/// The rows and the sheets of the nightly recheck, the same in «Желаемое» and in «Внешние сервисы».
/// </summary>
internal static class WishlistRecheckControls
{
    /// <summary>
    /// The switch. The first time it opens «Что уходит наружу» and stays off until «Включить».
    /// </summary>
    internal static SettingsRow Switch(WishlistRecheckViewModel model, string label, string name)
    {
        SettingsRow? row = null;
        row = new SettingsRow(label, Strings.SettingsSwitch, () => _ = PressAsync(), Strings.SettingsOn, Strings.SettingsOff) { Name = name };
        return row;

        async Task PressAsync()
        {
            if (!await model.ToggleAsync() && row!.FindAncestorOfType<SheetHost>() is { } host)
                host.Show(Sheet(host, model), row!.FocusTarget);
        }
    }

    /// <summary>
    /// The sheet «Что уходит наружу» with the sources and the sign-in of Soulseek as they are now.
    /// </summary>
    internal static BottomSheet Sheet(SheetHost host, WishlistRecheckViewModel model)
    {
        var services = new StackPanel { Name = "RecheckServices", Spacing = 4 };
        services.Children.Add(SettingsLayout.Text(RecheckTexts.Where, "Headline"));
        foreach (var line in model.ServiceLines)
            services.Children.Add(SettingsLayout.Text(line));
        var body = new StackPanel
        {
            Name = "RecheckSheet",
            Spacing = 12,
            Children =
            {
                SettingsLayout.Text(RecheckTexts.Sends), services, SettingsLayout.Text(RecheckTexts.When), SettingsLayout.Text(RecheckTexts.Downloads),
                SettingsLayout.Text(RecheckTexts.Never),
            },
        };
        var accept = SettingsLayout.Button(RecheckTexts.TurnOn, () =>
        {
            host.TryCloseTop();
            _ = model.AcceptAsync();
        }, "primary");
        accept.Name = "RecheckAccept";
        var later = SettingsLayout.Button(RecheckTexts.NotNow, () => host.TryCloseTop(), "link");
        later.Name = "RecheckNotNow";
        return new BottomSheet(SettingsLayout.Heading(RecheckTexts.SheetTitle), body, new StackPanel { Spacing = 4, Children = { accept, later } });
    }

    /// <summary>
    /// The row «Дневной лимит» with its two presets.
    /// </summary>
    internal static SettingsRow Limit(WishlistRecheckViewModel model)
    {
        SettingsRow? row = null;
        row = new SettingsRow(RecheckTexts.Limit, Strings.SettingsChoice, Open) { Name = "RecheckLimit", PlaceValueBelowLabel = true };
        return row;

        void Open()
        {
            if (row!.FindAncestorOfType<SheetHost>() is not { } host)
                return;
            var body = new StackPanel { Name = "RecheckLimits" };
            foreach (var preset in DailyLimitPreset.All)
            {
                var label = RecheckTexts.LimitOf(preset);
                var option = new RadioButton
                {
                    Content = SettingsLayout.Text(label), IsChecked = model.Limit == preset, GroupName = "RecheckLimit", MinHeight = 48,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                };
                option.Classes.Add("choice");
                AutomationProperties.SetName(option, label);
                option.Click += (_, _) =>
                {
                    model.SetLimit(preset);
                    host.TryCloseTop();
                };
                body.Children.Add(option);
            }

            host.Show(new BottomSheet(SettingsLayout.Heading(RecheckTexts.Limit), body), row!.FocusTarget);
        }
    }

    /// <summary>
    /// The header of «Желаемое»: the switch and the last pass under it.
    /// </summary>
    internal static Control Header(WishlistRecheckViewModel model)
    {
        var toggle = Switch(model, RecheckTexts.Switch, "RecheckSwitch");
        var summary = Ui.Text("", "Subhead", 8);
        summary.Name = "RecheckSummary";
        summary.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        var header = new StackPanel { Name = "RecheckHeader", Margin = new Thickness(16, 0), Children = { toggle, summary } };
        void Render()
        {
            toggle.IsOn = model.IsOn;
            var text = model.Summary;
            summary.Text = text ?? "";
            summary.IsVisible = text is not null;
        }
        ViewLifetime.Observe(header, model, _ => Render());
        ViewLifetime.ObserveLanguage(header, Render);
        return header;
    }
}
