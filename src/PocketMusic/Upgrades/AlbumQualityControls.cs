using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Upgrades;

/// <summary>
/// The switch of «Искать альбомы в лучшем качестве», its sheet, and the row that asks about it in «Загрузки».
/// </summary>
internal static class AlbumQualityControls
{
    /// <summary>
    /// The switch in «Фоновые процессы».
    /// </summary>
    internal static SettingsRow Switch(AlbumQualityViewModel model)
    {
        SettingsRow? row = null;
        row = SettingsLayout.Toggle(AlbumQualityTexts.Switch, () => _ = PressAsync());
        row.Name = "AlbumQualitySwitch";
        row.Description = AlbumQualityTexts.SwitchHint;
        ViewLifetime.Observe(row, model, _ => row.IsOn = model.IsOn);
        return row;

        async Task PressAsync()
        {
            if (!await model.ToggleAsync() && row!.FindAncestorOfType<SheetHost>() is { } host)
                host.Show(Sheet(host, model), row!.FocusTarget);
        }
    }

    /// <summary>
    /// The row in «Загрузки», until the owner answers.
    /// </summary>
    internal static Control Prompt(AlbumQualityViewModel model)
    {
        var text = new SettingsRow(AlbumQualityTexts.Switch) { Description = AlbumQualityTexts.Prompt };
        var prompt = new StackPanel { Name = "AlbumQualityPrompt", Margin = new Thickness(16, 0, 16, 8) };
        var turnOn = SettingsLayout.Button(Strings.Recheck_TurnOn, () =>
        {
            if (prompt.FindAncestorOfType<SheetHost>() is { } host)
                host.Show(Sheet(host, model));
        }, "secondary");
        turnOn.Name = "AlbumQualityTurnOn";
        var later = SettingsLayout.Button(Strings.Recheck_NotNow, model.ClosePrompt);
        later.Name = "AlbumQualityLater";
        prompt.Children.Add(text);
        prompt.Children.Add(new WrapPanel { ItemSpacing = 8, Children = { turnOn, later } });
        ViewLifetime.Observe(prompt, model, _ => prompt.IsVisible = model.IsPromptVisible);
        return prompt;
    }

    private static BottomSheet Sheet(SheetHost host, AlbumQualityViewModel model)
    {
        var services = new StackPanel { Spacing = 4, Children = { SettingsLayout.Text(Strings.Recheck_Where, "Headline") } };
        foreach (var line in model.ServiceLines)
            services.Children.Add(SettingsLayout.Text(line));
        var body = new StackPanel
        {
            Name = "AlbumQualitySheet",
            Spacing = 12,
            Children =
            {
                SettingsLayout.Text(AlbumQualityTexts.Sends), services, SettingsLayout.Text(AlbumQualityTexts.When), SettingsLayout.Text(AlbumQualityTexts.Result),
                SettingsLayout.Text(AlbumQualityTexts.Never),
            },
        };
        var accept = SettingsLayout.Button(Strings.Recheck_TurnOn, () =>
        {
            host.TryCloseTop();
            _ = model.AcceptAsync();
        }, "primary");
        accept.Name = "AlbumQualityAccept";
        var cancel = SettingsLayout.Button(Strings.Recheck_NotNow, () => host.TryCloseTop(), "link");
        cancel.Name = "AlbumQualityNotNow";
        return new BottomSheet(SettingsLayout.Heading(Strings.Recheck_SheetTitle), body, new StackPanel { Spacing = 4, Children = { accept, cancel } });
    }
}
