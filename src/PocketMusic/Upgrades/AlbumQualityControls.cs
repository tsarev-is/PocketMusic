using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using PocketMusic.Core.Search.Matching;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Upgrades;

/// <summary>
/// The switch of «Искать музыку в лучшем качестве», its choices and its sheet, and the row that asks about it in «Загрузки».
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
    /// «Достаточное качество» under the switch.
    /// </summary>
    internal static SettingsRow Goal(AlbumQualityViewModel model)
    {
        SettingsRow? row = null;
        row = new SettingsRow(AlbumQualityTexts.Goal, Strings.SettingsChoice, () => Choose(row!, AlbumQualityTexts.Goal,
            [QualityGoal.Standard, QualityGoal.High, QualityGoal.Lossless], model.Goal, AlbumQualityTexts.GoalChoice, model.SetGoal))
        {
            Name = "QualityGoalRow",
            Description = AlbumQualityTexts.GoalHint,
        };
        ViewLifetime.Observe(row, model, _ => row.Value = AlbumQualityTexts.GoalName(model.Goal));
        return row;
    }

    /// <summary>
    /// «Когда найдена копия лучше» under «Достаточное качество»: «Предлагать» or «Заменять автоматически», which asks first. Only while the check
    /// is on.
    /// </summary>
    internal static SettingsRow WhenFound(AlbumQualityViewModel model)
    {
        SettingsRow? row = null;
        row = new SettingsRow(AlbumQualityTexts.WhenFound, Strings.SettingsChoice, () => Choose(row!, AlbumQualityTexts.WhenFound, [false, true],
            model.ReplacesAutomatically, AlbumQualityTexts.WhenFoundName, automatic =>
            {
                if (!automatic)
                    _ = model.SetReplacesAsync(false);
                else if (!model.ReplacesAutomatically && row!.FindAncestorOfType<SheetHost>() is { } host)
                    host.Show(ReplaceSheet(host, model), row!.FocusTarget);
            }))
        {
            Name = "QualityWhenFoundRow",
            Description = AlbumQualityTexts.WhenFoundHint,
        };
        ViewLifetime.Observe(row, model, _ =>
        {
            row.Value = AlbumQualityTexts.WhenFoundName(model.ReplacesAutomatically);
            row.IsEnabled = model.IsOn;
        });
        return row;
    }

    // What «Заменять автоматически» does, before it is on: it downloads by itself.
    private static BottomSheet ReplaceSheet(SheetHost host, AlbumQualityViewModel model)
    {
        var body = new StackPanel
        {
            Name = "QualityReplaceSheet",
            Spacing = 12,
            Children =
            {
                SettingsLayout.Text(AlbumQualityTexts.ReplaceDownloads), SettingsLayout.Text(AlbumQualityTexts.ReplaceWhen),
                SettingsLayout.Text(AlbumQualityTexts.ReplaceKept),
            },
        };
        var accept = SettingsLayout.Button(Strings.Recheck_TurnOn, () =>
        {
            host.TryCloseTop();
            _ = model.SetReplacesAsync(true);
        }, "primary");
        accept.Name = "QualityReplaceAccept";
        var cancel = SettingsLayout.Button(Strings.Recheck_NotNow, () => host.TryCloseTop(), "link");
        cancel.Name = "QualityReplaceNotNow";
        return new BottomSheet(SettingsLayout.Heading(AlbumQualityTexts.ReplaceTitle), body, new StackPanel { Spacing = 4, Children = { accept, cancel } });
    }

    // The sheet of a choice: a press closes the sheet and saves the choice, which may open a sheet of its own.
    private static void Choose<T>(SettingsRow row, string heading, T[] values, T selected, Func<T, string> label, Action<T> choose)
    {
        if (row.FindAncestorOfType<SheetHost>() is not { } host)
            return;
        var body = new StackPanel();
        foreach (var value in values)
        {
            var option = SettingsLayout.Choice(label(value), Equals(selected, value), "SettingOptions");
            option.Click += (_, _) =>
            {
                host.TryCloseTop();
                choose(value);
            };
            body.Children.Add(option);
        }

        host.Show(new BottomSheet(SettingsLayout.Heading(heading), body), row.FocusTarget);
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
