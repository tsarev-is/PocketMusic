using Avalonia.Threading;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Settings;

/// <summary>
/// Shows source controls and their most recent results.
/// </summary>
internal sealed class SourcesSettingsView : SettingsPageView
{
    internal SourcesSettingsView(SettingsViewModel model) : base(model, SettingsParts.None)
    {
        var active = false;
        var features = HostFeatures.Current;
        var request = 0;
        var update = Link(DownloadTexts.ActionLabel(DownloadAction.UpdateExtractor), new SettingsExtractorRef());
        update.IsVisible = false;
        SettingsRow soundCloud = null!;
        SettingsRow youtube = null!;
        youtube = Toggle(DownloadTexts.SourceLabel("YouTube"), async () =>
        {
            await model.ToggleYouTubeAsync();
            await RefreshSource();
        });
        youtube.Name = "YouTubeSource";
        youtube.IsOn = model.YouTubeEnabled;
        soundCloud = Toggle(DownloadTexts.SourceLabel("SoundCloud"), async () =>
        {
            await model.ToggleSoundCloudAsync();
            await RefreshSource();
        });
        soundCloud.Name = "SoundCloudSource";
        soundCloud.IsOn = model.SoundCloudEnabled;
        SettingsRow bandcamp = null!;
        void RefreshBandcamp()
        {
            bandcamp.IsOn = model.BandcampEnabled;
            bandcamp.Description = model.BandcampStatus;
        }
        bandcamp = Toggle(SourceIds.Bandcamp, async () =>
        {
            await model.ToggleBandcampAsync();
            RefreshBandcamp();
        });
        bandcamp.Name = "BandcampSource";
        RefreshBandcamp();
        SettingsRow albumPriority = null!;
        albumPriority = Row(SettingsText.AlbumPriority, Strings.SettingsChoice, () => OpenChoice(albumPriority, SettingsText.AlbumPriority, model.AlbumPriority,
            SettingsText.AlbumPriorityLabel, [AlbumSourcePriority.Official, AlbumSourcePriority.Quality],
            priority =>
            {
                model.SetAlbumPriority(priority);
                return Task.CompletedTask;
            }), SettingsText.AlbumPriorityLabel(model.AlbumPriority));
        albumPriority.Name = "AlbumSourcePriority";
        // Without yt-dlp these two cannot be opened; outside a phone its version is not a matter of the app.
        youtube.IsVisible = soundCloud.IsVisible = features.HasExtractor;
        var extractor = Link(Strings.ExtractorTitle, new SettingsExtractorRef());
        extractor.IsVisible = features.IsPhone;
        Content = SettingsLayout.CardPage(Strings.SettingsSources,
            new SettingsCard(youtube, update, soundCloud, bandcamp, Link(SourceIds.Soulseek, new SettingsSoulseekRef())),
            new SettingsCard(albumPriority, extractor));

        void SourcesChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
        {
            if (!active) return;
            _ = RefreshSource();
            RefreshBandcamp();
        });
        ViewLifetime.While(this, () =>
        {
            active = true;
            model.SourcesChanged += SourcesChanged;
            _ = RefreshSource();
        }, () =>
        {
            active = false;
            request++;
            model.SourcesChanged -= SourcesChanged;
        });
        ViewLifetime.Observe(this, model, property =>
        {
            if (property is null or nameof(SettingsViewModel.BandcampStatus)) RefreshBandcamp();
            if (property is null or nameof(SettingsViewModel.AlbumPriority))
                albumPriority.Value = SettingsText.AlbumPriorityLabel(model.AlbumPriority);
        });

        async Task RefreshSource()
        {
            if (!active) return;
            var current = ++request;
            var health = await model.YouTubeHealthAsync();
            if (current != request) return;
            youtube.IsOn = model.YouTubeEnabled;
            youtube.Description = DownloadTexts.SourceStatus(health);
            update.IsVisible = health.ExtractionErrors && features.IsPhone;
            var state = await model.SoundCloudStateAsync();
            if (current != request) return;
            soundCloud.IsOn = model.SoundCloudEnabled;
            soundCloud.Description = DownloadTexts.SoundCloudStatus(state, model.SoundCloudEnabled);
        }
    }
}
