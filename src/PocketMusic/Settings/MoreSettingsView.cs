using PocketMusic.Core.Text;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Health;
using PocketMusic.Imports;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Settings;

/// <summary>
/// Links to collection tools, car mode and information about the app.
/// </summary>
internal sealed class MoreSettingsView : SettingsPageView
{
    internal MoreSettingsView(SettingsViewModel model) : base(model, SettingsParts.Usage)
    {
        var hidden = Link(Strings.SettingsHidden, new SettingsHiddenRef(), Icons.VisibilityOff);
        var about = Link(Strings.SettingsAbout, new SettingsAboutRef(), Icons.Info);
        about.Description = Strings.Settings_AboutHint;
        var background = Link(BackgroundTexts.Title, new SettingsBackgroundRef(), Icons.Refresh);
        background.Description = BackgroundTexts.Hint;
        // The jobs of the system and the search through the shared storage are things of a phone.
        background.IsVisible = HostFeatures.Current.IsPhone;
        var findMusic = Link(Strings.SettingsFindMusic, new SettingsFolderSearchRef(), Icons.Folder);
        findMusic.IsVisible = HostFeatures.Current.IsPhone;
        var bottom = new SettingsCard(background, about);
        if (model.CarMode is { } car)
        {
            var row = Link(CarModeTexts.Title, new SettingsCarRef(), Icons.DirectionsCar);
            void RenderCar() => row.Value = SettingsText.Sentence(car.Enabled ? Strings.SettingsOn : Strings.SettingsOff);
            RenderCar();
            ViewLifetime.Observe(this, car, _ => RenderCar());
            AttachedToVisualTree += (_, _) => car.RefreshAccess();
            bottom.Children.Insert(0, row);
        }

        Content = SettingsLayout.CardPage(Strings.Settings_More, WindowCard(),
            new SettingsCard(findMusic,
                Link(HistoryImportTexts.SettingsEntry, new HistoryImportRef(), Icons.UploadFile)),
            new SettingsCard(Link(HealthTexts.Title, new HealthReportRef(), Icons.FactCheck), hidden),
            bottom);
        void RenderUsage() => hidden.Value = model.Usage is not { } usage ? null
            : usage.HiddenCount == 0 ? Strings.SettingsNone : TextFormat.Number(usage.HiddenCount);
        RenderUsage();
        ViewLifetime.Observe(this, model, property =>
        {
            if (property is null or nameof(SettingsViewModel.Usage)) RenderUsage();
        });
    }

    // The window of a computer: what its cross does, and whether the app is there from the start.
    private SettingsCard WindowCard()
    {
        if (Ui.Service<IWindowBehavior>() is not { } window) return new SettingsCard { IsVisible = false };
        SettingsRow closing = null!;
        closing = new SettingsRow(Strings.Window_Closing, Strings.SettingsOpen, () => OpenChoice(closing, Strings.Window_Closing, window.StaysInTray, Label, [true, false], stays =>
        {
            window.StaysInTray = stays;
            closing.Value = Label(stays);
            return Task.CompletedTask;
        })) { Name = "WindowClosing", Icon = Icons.Close, Value = Label(window.StaysInTray), Description = Strings.Window_ClosingHint };
        SettingsRow icon = null!;
        icon = new SettingsRow(Strings.Window_TrayIcon, Strings.SettingsOpen, () => OpenChoice(icon, Strings.Window_TrayIcon, window.HasPlainTrayIcon, Look, [true, false], plain =>
        {
            window.HasPlainTrayIcon = plain;
            icon.Value = Look(plain);
            return Task.CompletedTask;
        })) { Name = "WindowTrayIcon", Icon = Icons.Palette, Value = Look(window.HasPlainTrayIcon) };
        SettingsRow start = null!;
        start = Toggle(Strings.Window_StartsWithSystem, () =>
        {
            window.StartWithSystem(!window.StartsWithSystem);
            start.IsOn = window.StartsWithSystem;
        });
        start.Name = "WindowAutostart";
        start.Icon = Icons.PlayArrow;
        start.Description = Strings.Window_StartsWithSystemHint;
        start.IsOn = window.StartsWithSystem;
        return new SettingsCard(closing, icon, start);

        static string Look(bool plain) => plain ? Strings.Window_TrayIconPlain : Strings.Window_TrayIconColor;
        static string Label(bool stays) => stays ? Strings.Window_ToTray : Strings.Window_Quit;
    }
}
