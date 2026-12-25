using Avalonia.Controls;
using Avalonia.VisualTree;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;

namespace PocketMusic.Settings;

/// <summary>
/// Shares the layout and observation lifetime of the settings pages.
/// </summary>
public abstract class SettingsPageView : UserControl
{
    internal SettingsViewModel Model { get; }
    internal SheetHost? SheetHost => this.FindAncestorOfType<SheetHost>();

    internal SettingsPageView(SettingsViewModel model, SettingsParts parts)
    {
        Model = model;
        ViewLifetime.While(this, () => model.StartObserving(parts), () => model.StopObserving(parts));
    }

    internal static SettingsRow Row(string label, string kind, Action? execute = null, string? value = null) =>
        new(label, kind, execute) { Value = value };

    internal static SettingsRow Toggle(string label, Action execute) => SettingsLayout.Toggle(label, execute);

    internal SettingsRow Link(string label, NavRef target, string? icon = null) =>
        new(label, Strings.SettingsOpen, () => Model.Navigate(target)) { OpensPage = true, Icon = icon };

    internal static SettingsRow LongValue(string label, string value) =>
        new(label, Strings.SettingsInfo) { Value = value, PlaceValueBelowLabel = true };

    internal void OpenChoice<T>(SettingsRow row, string heading, T selected, Func<T, string> label, T[] values,
        Func<T, Task> choose)
    {
        if (SheetHost is not { } host) return;
        var body = new StackPanel();
        foreach (var value in values)
        {
            var option = SettingsLayout.Choice(label(value), Equals(selected, value), "SettingOptions");
            option.Click += async (_, _) =>
            {
                var update = choose(value);
                host.TryCloseTop();
                await update;
            };
            body.Children.Add(option);
        }
        host.Show(new BottomSheet(SettingsLayout.Heading(heading), body) { Kind = SheetKind.Menu }, row.FocusTarget);
    }
}
