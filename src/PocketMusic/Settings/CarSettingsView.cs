using Avalonia.Controls;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Settings;

/// <summary>
/// Shows automatic and manual car mode and the cars the app knows.
/// </summary>
internal sealed class CarSettingsView : SettingsPageView
{
    internal CarSettingsView(SettingsViewModel model) : base(model, SettingsParts.None)
    {
        if (model.CarMode is not { } controller)
        {
            Content = SettingsLayout.CardPage(CarModeTexts.Title);
            return;
        }
        var toggle = Toggle(CarModeTexts.Automatic, () => _ = controller.ToggleAsync());
        var denied = Row(CarModeTexts.Denied, Strings.SettingsAction, controller.OpenSettings);
        denied.SetRowActionLabel(CarModeTexts.OpenSettings);
        var start = new SettingsRow(CarModeTexts.Start, Strings.SettingsAction, controller.OpenManually) { IsAction = true };
        var cars = new StackPanel();
        var heading = SettingsLayout.SectionHeading(CarModeTexts.Cars);
        var known = new SettingsCard(cars);
        Content = SettingsLayout.CardPage(CarModeTexts.Title, new SettingsCard(toggle, denied, start),
            heading, known);
        void Render()
        {
            toggle.IsOn = controller.Enabled;
            denied.IsVisible = controller.Denied;
            cars.Children.Clear();
            foreach (var device in controller.Cars)
            {
                var remove = Row(device.Name, Strings.SettingsAction, () => _ = controller.RemoveAsync(device.Id));
                remove.SetRowActionLabel(CarModeTexts.Remove);
                cars.Children.Add(remove);
            }
            if (controller.Connected is { IsCar: not true } current)
                cars.Children.Add(Row(CarModeTexts.Mark, Strings.SettingsAction, () => _ = controller.AnswerAsync(current, true), current.Name));
            heading.IsVisible = known.IsVisible = cars.Children.Count > 0;
        }
        Render();
        ViewLifetime.Observe(this, controller, _ => Render());
        AttachedToVisualTree += (_, _) => controller.RefreshAccess();
    }
}
