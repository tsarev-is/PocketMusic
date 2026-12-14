using Avalonia.Controls;
using Avalonia.VisualTree;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.InternetRadio;

/// <summary>
/// The row «Интернет-радио», its sheet «Что уходит наружу» and the row «Радио только по Wi-Fi», the same in «Внешние сервисы» and in «Радио».
/// </summary>
internal static class RadioConsentControls
{
    /// <summary>
    /// The switch. Switching it on opens «Что уходит наружу» and stays off until «Включить».
    /// </summary>
    /// <param name="model">
    /// The consent.
    /// </param>
    /// <returns>
    /// The row.
    /// </returns>
    internal static SettingsRow Switch(RadioConsentViewModel model)
    {
        SettingsRow? row = null;
        row = new SettingsRow(RadioTexts.Operation, Strings.SettingsSwitch, () => _ = PressAsync(), Strings.SettingsOn, Strings.SettingsOff)
        {
            Name = "InternetRadioSwitch",
            Description = RadioTexts.ServiceHint,
        };
        return row;

        async Task PressAsync()
        {
            if (!await model.ToggleAsync() && row!.FindAncestorOfType<SheetHost>() is { } host)
                host.Show(Sheet(host, model), row!.FocusTarget);
        }
    }

    /// <summary>
    /// The row «Радио только по Wi-Fi».
    /// </summary>
    /// <param name="model">
    /// The consent.
    /// </param>
    /// <returns>
    /// The row.
    /// </returns>
    internal static SettingsRow WifiOnly(RadioConsentViewModel model) =>
        new(RadioTexts.WifiOnly, Strings.SettingsSwitch, model.ToggleWifiOnly, Strings.SettingsOn, Strings.SettingsOff)
        {
            Name = "RadioWifiOnlySwitch",
            Description = RadioTexts.WifiOnlyHint,
        };

    /// <summary>
    /// The sheet «Что уходит наружу».
    /// </summary>
    /// <param name="host">
    /// The host of the sheet.
    /// </param>
    /// <param name="model">
    /// The consent.
    /// </param>
    /// <param name="accepted">
    /// Called after «Включить».
    /// </param>
    /// <returns>
    /// The sheet.
    /// </returns>
    internal static BottomSheet Sheet(SheetHost host, RadioConsentViewModel model, Action? accepted = null)
    {
        var body = new StackPanel
        {
            Name = "RadioConsentSheet",
            Spacing = 12,
            Children =
            {
                SettingsLayout.Text(RadioTexts.SheetCatalog), SettingsLayout.Text(RadioTexts.SheetStream), SettingsLayout.Text(RadioTexts.SheetNever),
            },
        };
        var accept = SettingsLayout.Button(RadioTexts.TurnOn, () =>
        {
            host.TryCloseTop();
            _ = AcceptAsync();
        }, "primary");
        accept.Name = "RadioConsentAccept";
        var later = SettingsLayout.Button(RadioTexts.NotNow, () => host.TryCloseTop(), "link");
        later.Name = "RadioConsentNotNow";
        return new BottomSheet(SettingsLayout.Heading(RadioTexts.SheetTitle), body, new StackPanel { Spacing = 4, Children = { accept, later } });

        async Task AcceptAsync()
        {
            await model.AcceptAsync();
            accepted?.Invoke();
        }
    }

    /// <summary>
    /// The two rows, following the model.
    /// </summary>
    /// <param name="model">
    /// The consent.
    /// </param>
    /// <returns>
    /// The section.
    /// </returns>
    internal static Control Section(RadioConsentViewModel model)
    {
        var toggle = Switch(model);
        var wifi = WifiOnly(model);
        var section = new StackPanel { Name = "InternetRadioSection", Children = { toggle, wifi } };
        ViewLifetime.Observe(section, model, _ =>
        {
            toggle.IsOn = model.IsOn;
            wifi.IsOn = model.WifiOnly;
        });
        return section;
    }
}
