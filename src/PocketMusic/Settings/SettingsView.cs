using PocketMusic.Core.Sources;
using PocketMusic.Texts;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Settings;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Recommendations;
using PocketMusic.Resources;
using PocketMusic.Player;
using PocketMusic.Shell;

namespace PocketMusic.Settings;

/// <summary>
/// Presents the settings sections and their sheets.
/// </summary>
public sealed class SettingsView : UserControl
{
    private readonly SettingsViewModel _model;
    private readonly SettingsRow _loudness;
    private readonly SettingsRow _preamp;
    private readonly SettingsRow _collection;
    private readonly SettingsRow _free;
    private readonly SettingsRow _folderAccess;
    private readonly SettingsRow _cache;
    private readonly SettingsRow _covers;
    private readonly ProgressBar _coverProgress = new() { Maximum = 1 };
    private readonly SettingsRow _trash;
    private readonly SettingsRow _hidden;
    private readonly SettingsRow _runBackup;
    private readonly SettingsRow _setPassword;
    private readonly SettingsRow _privateSwitch;
    private readonly SettingsRow _changePassword;
    private readonly SettingsRow _theme;
    private readonly SettingsRow _accent;
    private readonly SettingsRow _language;
    private readonly SettingsRow _autoplay;
    private readonly SettingsRow _crossfade;
    private readonly SettingsRow _smooth;
    private readonly SettingsRow _softFades;
    private readonly SettingsRow? _equalizer;
    private readonly Button _clearCache;
    private readonly Button _access;
    private readonly ProgressBar _backupProgress = new() { Maximum = 1 };
    private readonly StackPanel _openStatus = new();
    private readonly StackPanel _privateStatus = new();
    private readonly Skeleton _usageSkeleton = new() { Height = 14, MinHeight = 14 };
    private readonly Skeleton _freeSkeleton = new() { Height = 14, MinHeight = 14 };
    private readonly Skeleton _cacheSkeleton = new() { Height = 14, MinHeight = 14 };

    /// <summary>
    /// Creates the settings hub for the supplied view model.
    /// </summary>
    /// <param name="model">
    /// The settings.
    /// </param>
    /// <param name="focusStorage">
    /// Whether the page opens at «Хранилище» («Освободить место» of a download that waits for space).
    /// </param>
    public SettingsView(SettingsViewModel model, bool focusStorage = false)
    {
        _model = model;
        _loudness = Row(Strings.SettingsLoudness, Strings.SettingsChoice, OpenLoudness);
        _loudness.Description = Strings.SettingsLoudnessHint;
        _preamp = Row(Strings.SettingsPreamp, Strings.SettingsChoice, OpenPreamp);
        _autoplay = Toggle(Texts.EditionTexts.AutoplayDefault, async () => await _model.SetAsync(SettingsKeys.Autoplay, !_model.Autoplay));
        _autoplay.Name = "AutoplayDefault";
        _autoplay.Description = Texts.EditionTexts.AutoplayDefaultHint;
        _crossfade = Row(CrossfadeTexts.Title, Strings.SettingsChoice, OpenCrossfade);
        _crossfade.Name = "CrossfadeRow";
        _crossfade.Description = CrossfadeTexts.Hint;
        _smooth = Toggle(CrossfadeTexts.Smooth, async () => await _model.SetAsync(SettingsKeys.Smooth, !_model.Smooth));
        _smooth.Name = "SmoothRow";
        _smooth.Description = CrossfadeTexts.SmoothHint;
        _softFades = Toggle(CrossfadeTexts.SoftFades, async () => await _model.SetAsync(SettingsKeys.SoftFades, !_model.SoftFades));
        _softFades.Name = "SoftFadesRow";
        var playback = Group(Strings.SettingsPlayback, _loudness, _preamp, _autoplay, _crossfade, _smooth, _softFades);
        if (model.Equalizer is { } equalizer)
        {
            _equalizer = Link(EqualizerTexts.Title, new SettingsEqualizerRef());
            _equalizer.Name = "EqualizerRow";
            playback.Children.Add(_equalizer);
            void EqualizerChanged(object? sender, PropertyChangedEventArgs args) => UpdateEqualizer();
            AttachedToVisualTree += (_, _) =>
            {
                equalizer.PropertyChanged += EqualizerChanged;
                equalizer.StartObserving();
                UpdateEqualizer();
            };
            DetachedFromVisualTree += (_, _) =>
            {
                equalizer.PropertyChanged -= EqualizerChanged;
                equalizer.StopObserving();
            };
            UpdateEqualizer();
        }

        _collection = Row(Strings.SettingsCollection, Strings.SettingsInfo);
        _access = SettingsLayout.Button(Strings.SettingsGiveAccess, _model.RequestAccess);
        _collection.SetAction(_access);
        _free = Row(Strings.SettingsFree, Strings.SettingsInfo);
        _cache = Row(Strings.SettingsCache, Strings.SettingsInfo);
        _clearCache = SettingsLayout.TextAction(Strings.SettingsClear, async () => await _model.ClearCacheAsync());
        _cache.SetAction(_clearCache);
        _covers = new SettingsRow(Strings.CoverStorageTitle, activate: async () => await _model.RefreshCoversAsync());
        _covers.Name = "CoverStorageRow";
        _covers.PlaceValueBelowLabel = true;
        _covers.SetRowActionLabel(Strings.CoverStorageRefresh);
        _covers.FocusTarget.Name = "RefreshCovers";
        _coverProgress.Name = "CoverRefreshProgress";
        AutomationProperties.SetName(_coverProgress, Strings.CoverStorageRefresh);
        _trash = Link(Strings.SettingsTrash, new SettingsTrashRef());
        _hidden = Link(Strings.SettingsHidden, new SettingsHiddenRef());
        _folderAccess = Row(Strings.ScopedAccessTitle, Strings.SettingsInfo, OpenFolderAccess, Strings.ScopedAccessValue);
        _folderAccess.PlaceValueBelowLabel = true;
        var networkCache = NetworkTracks.NetworkTrackSettingsRows.Cache(model.Store, model.ApplyNetworkCacheAsync);
        var storage = Group(Strings.SettingsStorage,
            LongValue(Strings.SettingsCollectionFolder, SettingsText.CollectionFolder), _folderAccess,
            WithPlaceholder(_collection, _usageSkeleton, reservedLines: 2), WithPlaceholder(_free, _freeSkeleton),
            WithPlaceholder(_cache, _cacheSkeleton), networkCache, Row(Strings.SettingsFindMusic, Strings.SettingsOpen, _model.FindMusic), _trash, _hidden,
            Link(PocketMusic.Texts.HealthTexts.Title, new PocketMusic.Health.HealthReportRef()),
            Link(PocketMusic.Texts.UpgradeTexts.Title, new PocketMusic.Upgrades.UpgradesRef()),
            Link(PocketMusic.Texts.HistoryImportTexts.SettingsEntry, new PocketMusic.Imports.HistoryImportRef()), _covers, _coverProgress);
        var charging = Toggle(Strings.AnalysisCharging, () => model.AnalysisOnlyCharging = !model.AnalysisOnlyCharging);
        charging.IsOn = model.AnalysisOnlyCharging;
        var progress = SettingsLayout.Text(model.AnalysisProgress ?? string.Empty);
        progress.IsVisible = model.AnalysisProgress != null;
        if (model.Podcasts is { } podcasts)
            storage.Children.Add(Podcasts.PodcastStorage.Section(podcasts));
        storage.Children.Add(charging);
        storage.Children.Add(progress);
        void AnalysisChanged(object? sender, PropertyChangedEventArgs args)
        {
            charging.IsOn = model.AnalysisOnlyCharging;
            progress.Text = model.AnalysisProgress;
            AutomationProperties.SetName(progress, model.AnalysisProgress ?? string.Empty);
            progress.IsVisible = model.AnalysisProgress != null;
        }
        AttachedToVisualTree += (_, _) => { model.PropertyChanged += AnalysisChanged; AnalysisChanged(null, new(null)); };
        DetachedFromVisualTree += (_, _) => model.PropertyChanged -= AnalysisChanged;
        storage.Name = "SettingsStorageGroup";

        _runBackup = Row(Strings.SettingsRunBackup, Strings.SettingsAction, async () => await _model.MakeBackupAsync());
        _setPassword = Row(Strings.SettingsBackupToggle, Strings.SettingsAction, () => OpenPassword(false),
            $"{Strings.SettingsDisabledBackup} · {Strings.SettingsSetPassword}");
        _setPassword.PlaceValueBelowLabel = true;
        _privateSwitch = Toggle(Strings.SettingsBackupToggle, async () => await _model.SetPrivateAsync());
        _changePassword = Row(Strings.SettingsChangePassword, Strings.SettingsAction, () => OpenPassword(false));
        var backups = Group(Strings.SettingsBackups,
            LongValue(Strings.SettingsBackupFolder, SettingsText.BackupFolder),
            _openStatus, _privateStatus, _runBackup, _backupProgress, _setPassword, _privateSwitch, _changePassword,
            Row(Strings.SettingsRestore, Strings.SettingsAction, async () => await _model.OpenRestoreAsync()));

        _theme = Row(Strings.SettingsTheme, Strings.SettingsChoice, OpenTheme);
        _accent = Toggle(Strings.SettingsCoverAccent, async () => await _model.SetAsync(SettingsKeys.CoverAccent, !_model.CoverAccent));
        _language = Row(Strings.Settings_Language, Strings.SettingsOpen, _model.OpenLanguage, _model.LanguageValue);
        _language.IsVisible = _model.HasLanguage;
        var appearance = Group(Strings.SettingsAppearance, _theme, _accent, _language);

        var about = Group(Strings.SettingsAbout,
            Row(Strings.SettingsVersion, Strings.SettingsInfo, value: _model.Version),
            Link(Strings.SettingsLicenses, new SettingsLicensesRef()),
            Row(DiagnosticsTexts.Title, Strings.SettingsAction, OpenExport));
        if (model.Updates is { } updates)
            about.Children.InsertRange(2, UpdateRows(updates));

        var update = Link(DownloadTexts.ActionLabel(Core.Acquisition.DownloadAction.UpdateExtractor), new SettingsExtractorRef());
        update.IsVisible = false;
        SettingsRow soundCloud = null!;
        SettingsRow soundCloudWifi = null!;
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
        soundCloudWifi = Toggle(DownloadTexts.WifiOnly, async () =>
        {
            await model.ToggleSoundCloudWifiOnlyAsync();
            await RefreshSource();
        });
        soundCloudWifi.Name = "SoundCloudWifiOnly";
        soundCloudWifi.Description = Strings.Settings_SoundCloudWifiHint;
        soundCloudWifi.IsOn = model.SoundCloudWifiOnly;
        soundCloudWifi.IsVisible = model.SoundCloudEnabled;
        SettingsRow bandcamp = null!;
        SettingsRow bandcampWifi = null!;
        void RefreshBandcamp()
        {
            bandcamp.IsOn = model.BandcampEnabled;
            bandcamp.Description = model.BandcampStatus;
            bandcampWifi.IsOn = model.BandcampWifiOnly;
            bandcampWifi.IsEnabled = model.BandcampEnabled;
        }
        bandcamp = Toggle(SourceIds.Bandcamp, async () =>
        {
            await model.ToggleBandcampAsync();
            RefreshBandcamp();
        });
        bandcamp.Name = "BandcampSource";
        bandcampWifi = Toggle(Strings.Settings_BandcampWifiOnly, async () =>
        {
            await model.ToggleBandcampWifiAsync();
            RefreshBandcamp();
        });
        bandcampWifi.Name = "BandcampWifiOnly";
        RefreshBandcamp();
        SettingsRow albumPriority = null!;
        albumPriority = Row(SettingsText.AlbumPriority, Strings.SettingsChoice, () => OpenChoice(albumPriority, SettingsText.AlbumPriority, model.AlbumPriority,
            SettingsText.AlbumPriorityLabel, [Core.Acquisition.Discography.AlbumSourcePriority.Official, Core.Acquisition.Discography.AlbumSourcePriority.Quality],
            priority =>
            {
                model.SetAlbumPriority(priority);
                albumPriority.Value = SettingsText.AlbumPriorityLabel(model.AlbumPriority);
                return Task.CompletedTask;
            }), SettingsText.AlbumPriorityLabel(model.AlbumPriority));
        albumPriority.Name = "AlbumSourcePriority";
        var sources = Group(Strings.SettingsSources, youtube, soundCloud, soundCloudWifi, bandcamp, bandcampWifi, Link(SourceIds.Soulseek, new SettingsSoulseekRef()),
            albumPriority, update, Link(Strings.ExtractorTitle, new SettingsExtractorRef()));
        async Task RefreshSource()
        {
            var health = await model.YouTubeHealthAsync();
            youtube.IsOn = model.YouTubeEnabled;
            youtube.Description = DownloadTexts.SourceStatus(health);
            update.IsVisible = health.ExtractionErrors;
            var state = await model.SoundCloudStateAsync();
            soundCloud.IsOn = model.SoundCloudEnabled;
            soundCloud.Description = DownloadTexts.SoundCloudStatus(state, model.SoundCloudEnabled);
            soundCloudWifi.IsOn = model.SoundCloudWifiOnly;
            soundCloudWifi.IsVisible = model.SoundCloudEnabled;
        }
        var privacy = Group(Strings.SettingsPrivacy,
            Link(Strings.PrivacyServicesTitle, new SettingsExternalServicesRef()),
            Link(Strings.PrivacyLogTitle, new SettingsOutboundLogRef()));

        var groups = new List<Control> { playback };
        if (model.CarMode is { } car)
            groups.Add(CarGroup(car));
        if (model.Recommendations is { } recommendations)
            groups.Add(new RecommendationSettingsGroup(recommendations));
        groups.AddRange([storage, backups, appearance, sources, privacy, about]);
        Content = SettingsLayout.Page(Strings.SettingsTitle, groups.ToArray());
        UpdatePreferences();
        UpdateStorage();
        UpdateBackup();
        void SourcesChanged(object? sender, EventArgs e) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _ = RefreshSource();
            RefreshBandcamp();
        });
        AttachedToVisualTree += (_, _) =>
        {
            _model.PropertyChanged += ModelChanged;
            _model.SourcesChanged += SourcesChanged;
            _model.PropertyChanged += BandcampChanged;
            _model.StartObserving();
            _ = RefreshSource();
            RefreshBandcamp();
            UpdatePreferences();
            UpdateStorage();
            UpdateBackup();
            if (focusStorage)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() => storage.BringIntoView(), Avalonia.Threading.DispatcherPriority.Loaded);
            }
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _model.PropertyChanged -= ModelChanged;
            _model.SourcesChanged -= SourcesChanged;
            _model.PropertyChanged -= BandcampChanged;
            _model.StopObserving();
        };

        void BandcampChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(SettingsViewModel.BandcampStatus))
                RefreshBandcamp();
        }
    }

    private static SettingsRow[] UpdateRows(AppUpdateViewModel updates)
    {
        var update = Row(Strings.Updates_Title, Strings.SettingsAction, async () => await updates.RunAsync());
        update.Name = "AppUpdateRow";
        update.PlaceValueBelowLabel = true;
        var automatic = Toggle(Strings.Updates_Automatic, () => updates.Automatic = !updates.Automatic);
        automatic.Name = "AppUpdateAutomatic";
        automatic.Description = Strings.Updates_AutomaticHint;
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

    private static StackPanel CarGroup(CarModeController controller)
    {
        var toggle = Toggle(CarModeTexts.Automatic, () => _ = controller.ToggleAsync());
        var denied = Row(CarModeTexts.Denied, Strings.SettingsAction, controller.OpenSettings);
        denied.SetRowActionLabel(CarModeTexts.OpenSettings);
        var start = Row(CarModeTexts.Start, Strings.SettingsAction, controller.OpenManually);
        var cars = new StackPanel();
        var group = Group(CarModeTexts.Title, toggle, denied, start, SettingsLayout.Heading(CarModeTexts.Cars, "Headline", 3), cars);
        void Render(object? sender, PropertyChangedEventArgs args)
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
        }
        group.AttachedToVisualTree += (_, _) =>
        {
            controller.PropertyChanged += Render;
            // The permission may have been revoked since the screen was last shown.
            controller.RefreshAccess();
            Render(null, new(null));
        };
        group.DetachedFromVisualTree += (_, _) => controller.PropertyChanged -= Render;
        return group;
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SettingsViewModel.Status):
            case nameof(SettingsViewModel.IsMakingBackup):
            case nameof(SettingsViewModel.BackupProgress):
                UpdateBackup();
                break;
            case nameof(SettingsViewModel.Usage):
            case nameof(SettingsViewModel.HasAccess):
            case nameof(SettingsViewModel.CacheBytes):
            case nameof(SettingsViewModel.IsUsageLoading):
            case nameof(SettingsViewModel.IsCacheLoading):
            case nameof(SettingsViewModel.CoverCounts):
            case nameof(SettingsViewModel.CoverRefreshEnabled):
            case nameof(SettingsViewModel.CoverProgress):
            case nameof(SettingsViewModel.RefreshingCovers):
                UpdateStorage();
                break;
            case nameof(SettingsViewModel.Loudness):
                UpdateLoudness();
                break;
            case nameof(SettingsViewModel.Preamp):
                _preamp.Value = SettingsText.Preamp(_model.Preamp);
                break;
            case nameof(SettingsViewModel.Theme):
                _theme.Value = ThemeLabel(_model.Theme);
                break;
            case nameof(SettingsViewModel.CoverAccent):
                _accent.IsOn = _model.CoverAccent;
                break;
            case nameof(SettingsViewModel.Autoplay):
                _autoplay.IsOn = _model.Autoplay;
                break;
            case nameof(SettingsViewModel.Crossfade):
                _crossfade.Value = CrossfadeTexts.Value(_model.Crossfade);
                break;
            case nameof(SettingsViewModel.Smooth):
                _smooth.IsOn = _model.Smooth;
                break;
            case nameof(SettingsViewModel.SoftFades):
                _softFades.IsOn = _model.SoftFades;
                break;
        }
    }

    private void UpdatePreferences()
    {
        UpdateLoudness();
        _preamp.Value = SettingsText.Preamp(_model.Preamp);
        _theme.Value = ThemeLabel(_model.Theme);
        _accent.IsOn = _model.CoverAccent;
        _language.Value = _model.LanguageValue;
        _autoplay.IsOn = _model.Autoplay;
        _crossfade.Value = CrossfadeTexts.Value(_model.Crossfade);
        _smooth.IsOn = _model.Smooth;
        _softFades.IsOn = _model.SoftFades;
    }

    private void UpdateEqualizer()
    {
        if (_equalizer is null || _model.Equalizer is not { } equalizer)
            return;
        _equalizer.Value = equalizer.Summary;
        _equalizer.Description = equalizer.IsAvailable ? null : EqualizerTexts.Unavailable;
    }

    private void UpdateLoudness()
    {
        _loudness.Value = LoudnessLabel(_model.Loudness);
        _preamp.IsVisible = _model.Loudness == LoudnessMode.Auto;
    }

    private static string TrashSummary(StorageUsage usage)
    {
        if (usage.TrashCount == 0 && usage.TrashCopyCount == 0) return Strings.SettingsEmpty;
        var parts = new List<string>(3);
        if (usage.TrashCount > 0) parts.Add(Nouns.Track.Count(usage.TrashCount));
        if (usage.TrashCopyCount > 0) parts.Add(Nouns.Copy.Count(usage.TrashCopyCount));
        parts.Add(SettingsText.Size(usage.TrashBytes));
        return string.Join(" · ", parts);
    }

    private void UpdateStorage()
    {
        var access = _model.HasAccess;
        var usage = _model.Usage;
        _collection.Value = !access ? Strings.SettingsNoAccess : usage is { HasAccess: true }
            ? SettingsText.Usage(usage.CollectionBytes, usage.TrackCount) : null;
        _access.IsVisible = !access;
        _free.Value = access && usage is { HasAccess: true } ? SettingsText.Size(usage.FreeBytes) : access ? null : Strings.SettingsFreeSpaceUnavailable;
        _trash.Value = usage is null ? null : TrashSummary(usage);
        _hidden.Value = usage is null ? null : usage.HiddenCount == 0 ? Strings.SettingsNone : TextFormat.Number(usage.HiddenCount);
        _cache.Value = _model.CacheBytes is { } bytes ? SettingsText.Size(bytes) : null;
        _clearCache.IsEnabled = _model.CanClearCache;
        _usageSkeleton.IsVisible = _freeSkeleton.IsVisible = access && _model.IsUsageLoading;
        _cacheSkeleton.IsVisible = _model.IsCacheLoading;
        _covers.IsVisible = _model.HasCoverSettings;
        _covers.Value = _model.CoverCounts is { } covers
            ? string.Format(Strings.CoverStorageCounts, TextFormat.Number(covers.Missing), TextFormat.Number(covers.Small)) : null;
        _covers.Description = _model.CoverProgress is { } progress
            ? string.Format(Strings.CoverStorageProgress, TextFormat.Number(progress.Done), TextFormat.Number(progress.Total))
            : !_model.CoverRefreshEnabled ? Strings.CoverStorageDisabled : !access ? Strings.SettingsNoAccess : null;
        _covers.FocusTarget.IsEnabled = _model.CanRefreshCovers;
        _coverProgress.IsVisible = _model.RefreshingCovers;
        _coverProgress.IsIndeterminate = _model.CoverProgress is null;
        _coverProgress.Value = _model.CoverProgress is { Total: > 0 } value ? (double)value.Done / value.Total : 0;
    }

    private void UpdateBackup()
    {
        _setPassword.IsVisible = !_model.HasPassword;
        _privateSwitch.IsVisible = _changePassword.IsVisible = _model.HasPassword;
        _privateSwitch.IsOn = _model.PrivateEnabled;

        var running = _model.IsMakingBackup;
        _runBackup.IsEnabled = !running;
        _runBackup.Value = running ? Strings.SettingsRunningBackup : null;
        _backupProgress.IsVisible = running;
        _backupProgress.IsIndeterminate = _model.BackupProgress is null;
        _backupProgress.Value = _model.BackupProgress ?? 0;
        UpdateStatus(_openStatus, Strings.SettingsOpenBackup, SnapshotPart.Open);
        UpdateStatus(_privateStatus, Strings.SettingsPrivateStatus, SnapshotPart.Private);
    }

    private void UpdateStatus(Panel panel, string title, SnapshotPart part)
    {
        var (value, reason, action) = _model.StatusLine(part);
        var current = (value, reason, action);
        if (Equals(panel.Tag, current)) return;
        panel.Tag = current;
        var row = Row(title, Strings.SettingsInfo);
        row.Description = reason is null ? value : $"{value} · {reason}";
        if (action is not null)
        {
            row.SetAction(SettingsLayout.TextAction(action, async () =>
            {
                if (action == Strings.SettingsGiveAccess) _model.RequestAccess();
                else if (action == Strings.SettingsRetry) await _model.MakeBackupAsync();
                else OpenPassword(action == Strings.SettingsEnterPassword);
            }));
        }
        panel.Children.Clear();
        panel.Children.Add(row);
    }

    private void OpenFolderAccess()
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host) return;
        var audio = _model.HasAudioPermission
            ? Strings.ScopedAudioGranted
            : Strings.ScopedAudioDenied;
        var body = new StackPanel
        {
            Children =
            {
                SettingsLayout.Text(Strings.ScopedRevokeFolder),
                SettingsLayout.Text(audio),
            },
        };
        host.Show(new BottomSheet(SettingsLayout.Heading(Strings.ScopedAccessTitle), body), _folderAccess.FocusTarget);
    }

    private void OpenLoudness() => OpenChoice(_loudness, Strings.SettingsLoudness, _model.Loudness, LoudnessLabel,
        [LoudnessMode.Off, LoudnessMode.Auto], mode => _model.SetAsync(SettingsKeys.LoudnessMode, mode));

    private void OpenCrossfade() => OpenChoice(_crossfade, CrossfadeTexts.Title, _model.Crossfade, CrossfadeTexts.Value,
        [.. Enumerable.Range(0, TransitionPlanner.MaximumSeconds + 1)], seconds => _model.SetAsync(SettingsKeys.Crossfade, seconds),
        CrossfadeTexts.Hint);

    private void OpenTheme() => OpenChoice(_theme, Strings.SettingsTheme, _model.Theme, ThemeLabel,
        [ThemeChoice.System, ThemeChoice.Dark, ThemeChoice.Light], theme => _model.SetAsync(SettingsKeys.Theme, theme));

    private void OpenChoice<T>(SettingsRow row, string heading, T selected, Func<T, string> label, T[] values,
        Func<T, Task> choose, string? hint = null)
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host) return;
        var body = new StackPanel();
        if (hint is not null)
        {
            var text = SettingsLayout.Text(hint, "Subhead");
            text.Name = "ChoiceHint";
            text.Margin = new Thickness(0, 0, 0, 8);
            body.Children.Add(text);
        }
        foreach (var value in values)
        {
            var option = new RadioButton
            {
                Content = SettingsLayout.Text(label(value)),
                IsChecked = Equals(selected, value),
                GroupName = "SettingOptions",
                MinHeight = 48,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            option.Classes.Add("choice");
            AutomationProperties.SetName(option, label(value));
            option.Click += async (_, _) =>
            {
                var update = choose(value);
                host.TryCloseTop();
                await update;
            };
            body.Children.Add(option);
        }
        host.Show(new BottomSheet(SettingsLayout.Heading(heading), body), row.FocusTarget);
    }

    private void OpenPreamp()
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host) return;
        host.Show(SettingsSheets.Preamp(_model), _preamp.FocusTarget);
    }

    private void OpenPassword(bool unlock)
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host) return;
        SettingsSheets.OpenPassword(host, _model.PasswordSheet(unlock));
    }

    private void OpenExport()
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host) return;
        var toggle = Toggle(Strings.SettingsScrub, async () => await _model.SetAsync(SettingsKeys.ScrubExport, !_model.Scrub));
        toggle.IsOn = _model.Scrub;
        PropertyChangedEventHandler update = (_, change) =>
        {
            if (change.PropertyName == nameof(SettingsViewModel.Scrub)) toggle.IsOn = _model.Scrub;
        };
        _model.PropertyChanged += update;
        var share = SettingsLayout.Button(DiagnosticsTexts.Share, async () =>
        {
            host.TryCloseTop();
            await _model.ExportAsync();
        }, "primary");
        var list = new StackPanel { Name = "DiagnosticsExits" };
        void Fill()
        {
            list.Children.Clear();
            list.Children.Add(SettingsLayout.Heading(DiagnosticsTexts.ExitsHeading, "Headline", 2));
            foreach (var line in _model.RecentExits().DefaultIfEmpty(DiagnosticsTexts.NoExits))
            {
                var text = SettingsLayout.Text(line, "Subhead");
                AutomationProperties.SetName(text, line);
                list.Children.Add(text);
            }
        }
        Fill();
        // The exits of this start may still be read while the sheet is open: it refreshes when they are recorded.
        Action refresh = () => Avalonia.Threading.Dispatcher.UIThread.Post(Fill);
        _model.ExitsChanged += refresh;
        var body = new StackPanel { Children = { list, toggle } };
        var sheet = new BottomSheet(SettingsLayout.Heading(DiagnosticsTexts.Title), body, share);
        host.Closed += Closed;
        host.Show(sheet);

        void Closed(BottomSheet closed)
        {
            if (closed != sheet) return;
            _model.PropertyChanged -= update;
            _model.ExitsChanged -= refresh;
            host.Closed -= Closed;
        }
    }

    private SettingsRow Link(string label, NavRef target) => Row(label, Strings.SettingsOpen, () => _model.Navigate(target));

    private static SettingsRow LongValue(string label, string value) =>
        new(label, Strings.SettingsInfo) { Value = value, PlaceValueBelowLabel = true };

    private static SettingsRow Row(string label, string kind, Action? execute = null, string? value = null) =>
        new(label, kind, execute) { Value = value };

    internal static SettingsRow Toggle(string label, Action execute) =>
        new(label, Strings.SettingsSwitch, execute, Strings.SettingsOn, Strings.SettingsOff);

    private static StackPanel Group(string title, params Control[] children)
    {
        var panel = new StackPanel { Children = { SettingsLayout.Heading(title, "Title2", 2) } };
        panel.Children.AddRange(children);
        return panel;
    }

    private static SettingsRow WithPlaceholder(SettingsRow row, Skeleton placeholder, int reservedLines = 1)
    {
        placeholder.Width = 72;
        placeholder.VerticalAlignment = VerticalAlignment.Center;
        placeholder.IsHitTestVisible = false;
        AutomationProperties.SetName(placeholder, Strings.SettingsLoading);
        row.AddValuePlaceholder(placeholder, reservedLines);
        return row;
    }

    private static string LoudnessLabel(LoudnessMode mode) => mode == LoudnessMode.Auto ? Strings.SettingsLoudnessAuto : Strings.SettingsLoudnessOff;

    private static string ThemeLabel(ThemeChoice value) => value switch
    {
        ThemeChoice.Dark => Strings.SettingsDark,
        ThemeChoice.Light => Strings.SettingsLight,
        _ => Strings.SettingsSystem,
    };
}

internal static class SettingsLayout
{
    internal static TextBlock Text(string text, string style = "Body")
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        label.Classes.Add("Text" + style);
        return label;
    }

    internal static TextBlock Heading(string text, string style = "Title1", int level = 1)
    {
        var label = Text(text, style);
        AutomationProperties.SetHeadingLevel(label, level);
        return label;
    }

    internal static Button Button(string label, Action action, string style = "text")
    {
        var button = Ui.Button(label, action, style);
        AutomationProperties.SetName(button, label);
        if (style != "primary")
            button.Content = Text(label);
        return button;
    }

    internal static Button TextAction(string label, Action action)
    {
        var button = Ui.Button(label, action);
        button.Role(Avalonia.Controls.Button.ForegroundProperty, "Accent");
        AutomationProperties.SetName(button, label);
        return button;
    }

    internal static Control Page(string title, params Control[] children)
    {
        var list = new StackPanel { Margin = new Thickness(16, 8, 16, 24), Spacing = 16 };
        list.Children.AddRange(children);
        return PageWithList(title, new ScrollViewer { Content = list });
    }

    internal static Control PageWithList(string title, ScrollViewer scroller, bool statusAtBottom = false)
    {
        ScrollIndicator.ShowWhileScrolling(scroller);
        return PageWithContent(title, scroller, statusAtBottom);
    }

    internal static Control PageWithContent(string title, Control content, bool statusAtBottom = false, TextBlock? subtitle = null)
    {
        var back = new Button { IsVisible = false };
        back.Classes.Add("icon");
        back.Name = "SettingsBackButton";
        back.Content = new PmIcon { Text = Icons.ArrowBack };
        AutomationProperties.SetName(back, Strings.SettingsBack);
        back.AttachedToVisualTree += (_, _) => back.IsVisible = back.FindAncestorOfType<ShellView>() is not null;
        back.Click += (_, _) => back.FindAncestorOfType<ShellView>()?.HandleBack();
        var header = new RootHeader(title, "SettingsPageTitle", back: back, subtitle: subtitle);
        header.Title.Margin = new Thickness(0, 0, 12, 0);
        header.Title.TextWrapping = TextWrapping.Wrap;
        header.Title.TextTrimming = TextTrimming.None;
        header.Title.MaxLines = 0;
        DockPanel.SetDock(header, Dock.Top);
        var page = new DockPanel { Children = { header } };
        if (statusAtBottom)
        {
            // Use the report's bottom margin for the scan strip so a background scan cannot move the rows.
            header.Children.Remove(header.StatusSlot);
            header.StatusSlot.VerticalAlignment = VerticalAlignment.Top;
            var footer = new Border { MinHeight = 32, Child = header.StatusSlot };
            DockPanel.SetDock(footer, Dock.Bottom);
            page.Children.Add(footer);
        }
        page.Children.Add(content);
        return page;
    }
}
