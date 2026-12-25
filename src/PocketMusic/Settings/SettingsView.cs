using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Settings;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Settings;

/// <summary>
/// Shows the settings overview and the preferences used most often.
/// </summary>
public sealed class SettingsView : SettingsPageView
{
    /// <summary>
    /// Creates the settings overview.
    /// </summary>
    /// <param name="model">
    /// The settings.
    /// </param>
    public SettingsView(SettingsViewModel model) : base(model, SettingsParts.Usage | SettingsParts.Backups)
    {
        SettingsRow wifi = null!;
        wifi = Toggle(DownloadTexts.WifiOnly, async () =>
        {
            await model.ToggleWifiOnlyAsync();
            wifi.IsOn = model.WifiOnly;
        });
        wifi.Name = "SourcesWifiOnly";
        wifi.Icon = Icons.Wifi;
        wifi.Description = Strings.Settings_WifiOnlyHint;
        var autoplay = Toggle(Strings.Settings_Autoplay, async () => await model.SetAsync(SettingsKeys.Autoplay, !model.Autoplay));
        autoplay.Name = "AutoplayDefault";
        autoplay.Icon = Icons.AllInclusive;
        autoplay.Description = EditionTexts.AutoplayDefaultHint;

        var sound = Link(Strings.Settings_Sound, new SettingsPlaybackRef(), Icons.GraphicEq);
        sound.Description = model.Equalizer is null ? Strings.Settings_SoundHintNoEqualizer : Strings.Settings_SoundHint;
        var sources = Link(Strings.SettingsSources, new SettingsSourcesRef(), Icons.Cloud);
        sources.Description = Strings.Settings_SourcesHint;
        var recommendations = Link(RecommendationTexts.Title, new SettingsRecommendationsRef(), Icons.AutoAwesome);
        recommendations.IsVisible = model.Recommendations is not null;
        if (model.Recommendations is { } taste)
        {
            void RenderNovelty() => recommendations.Description = RecommendationTexts.Novelty(taste.Novelty);
            void NoveltyChanged(string key)
            {
                if (key == RecommendationSettings.Novelty.Name) UiThread.Run(RenderNovelty);
            }
            RenderNovelty();
            ViewLifetime.While(this, () => { taste.Actions.Settings.Changed += NoveltyChanged; RenderNovelty(); },
                () => taste.Actions.Settings.Changed -= NoveltyChanged);
        }

        SettingsRow appearance = null!;
        appearance = new SettingsRow(Strings.SettingsAppearance, Strings.SettingsOpen, () =>
            SheetHost?.Show(SettingsSheets.Appearance(model), appearance.FocusTarget)) { OpensPage = true, Icon = Icons.Palette };
        var backups = Link(Strings.SettingsBackups, new SettingsBackupsRef(), Icons.Restore);
        var sync = Link(HostFeatures.Current.IsPhone ? Strings.Sync_WithComputer : Strings.Sync_WithPhone, new Sync.DeviceSyncRef(), Icons.SwapHoriz);
        sync.Name = "DeviceSyncLink";
        sync.Description = Strings.Sync_Hint;
        var setup = Link(Strings.Setup_Title, new QuickSetupRef(), Icons.CheckCircle);
        setup.Name = "QuickSetupLink";
        setup.Description = Strings.Setup_LinkHint;
        // These two are about the mobile network and the permissions of a phone.
        wifi.IsVisible = setup.IsVisible = HostFeatures.Current.IsPhone;
        var more = Link(Strings.Settings_More, new SettingsMoreRef(), Icons.Tune);

        Content = SettingsLayout.CardPage(Strings.SettingsTitle,
            new StorageSummary(model, () => model.Navigate(new SettingsStorageRef())),
            new SettingsCard(wifi, autoplay), new SettingsCard(sound, sources, recommendations),
            new SettingsCard(appearance, sync, backups, setup, more));

        void Render()
        {
            wifi.IsOn = model.WifiOnly;
            autoplay.IsOn = model.Autoplay;
            appearance.Value = SettingsSheets.ThemeLabel(model.Theme);
            backups.Description = model.BackupSummary();
        }

        void SourceChanged(object? sender, EventArgs e) => UiThread.Run(() => wifi.IsOn = model.WifiOnly);

        Render();
        ViewLifetime.Observe(this, model, _ => Render());
        ViewLifetime.While(this, () => model.SourcesChanged += SourceChanged, () => model.SourcesChanged -= SourceChanged);
    }
}
