using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using PocketMusic.Core.Settings;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.NetworkTracks;
using PocketMusic.Podcasts;
using PocketMusic.Resources;
using PocketMusic.Shell;

namespace PocketMusic.Settings;

/// <summary>
/// Shows storage use and the controls for freeing space and managing the collection.
/// </summary>
internal sealed class StorageSettingsView : SettingsPageView
{
    private readonly SettingsRow _folderAccess, _cache, _covers, _trash;
    private readonly Button _clearCache;
    private readonly TextBlock _analysisProgress;
    private readonly ProgressIndicator _coverProgress = new() { Name = "CoverRefreshProgress", ShowsLabel = false };
    private readonly Skeleton _cacheSkeleton = new()
    {
        Width = 72, Height = 14, MinHeight = 14, IsHitTestVisible = false,
    };

    internal StorageSettingsView(SettingsViewModel model)
        : base(model, SettingsParts.Usage | SettingsParts.Cache | SettingsParts.Covers | SettingsParts.Analysis)
    {
        Name = "SettingsStorageGroup";
        _trash = Link(Strings.SettingsTrash, new SettingsTrashRef());
        _cache = Row(Strings.SettingsCache, Strings.SettingsInfo);
        _cache.PlaceValueBelowLabel = true;
        _clearCache = SettingsLayout.TextAction(Strings.SettingsClear, async () => await model.ClearCacheAsync());
        _cache.SetAction(_clearCache);
        _cacheSkeleton.Role(BackgroundProperty, "Surface3");
        AutomationProperties.SetName(_cacheSkeleton, Strings.SettingsLoading);
        _cache.AddValuePlaceholder(_cacheSkeleton, 1);
        var networkCache = NetworkTrackSettingsRows.Cache(model.Store, model.ApplyNetworkCacheAsync, model.ReadyTracks);
        networkCache.IsVisible = HostFeatures.Current.PlaysNetworkTracks;

        _covers = new SettingsRow(Strings.CoverStorageTitle, activate: async () => await OpenCoversAsync())
        {
            Name = "CoverStorageRow", PlaceValueBelowLabel = true,
        };
        _covers.FocusTarget.Name = "RefreshCovers";
        _analysisProgress = SettingsLayout.Text(string.Empty);
        _analysisProgress.Margin = new Thickness(SettingsCard.Inset, 0, SettingsCard.Inset, 8);
        _coverProgress.Margin = new Thickness(SettingsCard.Inset, 0, SettingsCard.Inset, 8);

        _folderAccess = new SettingsRow(Strings.ScopedAccessTitle, Strings.SettingsInfo, OpenFolderAccess)
        {
            Value = Strings.ScopedAccessValue, PlaceValueBelowLabel = true, OpensPage = true,
        };
        var children = new List<Control>
        {
            new StorageSummary(model),
            new SettingsCard(_trash, _cache, networkCache),
        };
        if (model.Podcasts is { } podcasts)
            children.AddRange([SettingsLayout.SectionHeading(Strings.Podcasts_Title), new SettingsCard(PodcastStorage.Section(podcasts))]);
        children.AddRange([
            SettingsLayout.SectionHeading(Strings.Settings_CoversAndAnalysis),
            new SettingsCard(_covers, _coverProgress, _analysisProgress),
            HostFeatures.Current.IsPhone ? new SettingsCard(LongValue(Strings.SettingsCollectionFolder, SettingsText.CollectionFolder), _folderAccess) : MusicFolder(),
        ]);
        Content = SettingsLayout.CardPage(SettingsText.MusicHere, children.ToArray());
        Render();
        ViewLifetime.Observe(this, model, _ => Render());
    }

    private async Task OpenCoversAsync()
    {
        if (!Model.CoverRefreshEnabled)
            Model.Navigate(new SettingsExternalServicesRef());
        else
            await Model.RefreshCoversAsync();
    }

    private void Render()
    {
        _trash.Value = Model.Usage is { } usage ? TrashSummary(usage) : null;
        _cache.Value = Model.CacheBytes is { } bytes ? SettingsText.Size(bytes) : null;
        _clearCache.IsEnabled = Model.CanClearCache;
        _cacheSkeleton.IsVisible = Model.IsCacheLoading;

        _covers.IsVisible = Model.HasCoverSettings;
        _covers.Value = Model.CoverCounts is { } covers
            ? string.Format(Strings.CoverStorageCounts, TextFormat.Number(covers.Missing), TextFormat.Number(covers.Small)) : null;
        _covers.Description = Model.CoverProgress is { } progress
            ? string.Format(Strings.CoverStorageProgress, TextFormat.Number(progress.Done), TextFormat.Number(progress.Total))
            : !Model.CoverRefreshEnabled ? Strings.CoverStorageDisabled : !Model.HasAccess ? Strings.SettingsNoAccess : null;
        _covers.SetRowActionLabel(Model.CoverRefreshEnabled ? Strings.CoverStorageRefresh : Strings.PrivacyServicesTitle);
        _covers.FocusTarget.IsEnabled = !Model.CoverRefreshEnabled || Model.CanRefreshCovers;
        _coverProgress.IsVisible = Model.RefreshingCovers;
        if (Model.RefreshingCovers)
            _coverProgress.ReportFraction(Strings.CoverStorageTitle, Model.CoverProgress is { Total: > 0 } value ? (double)value.Done / value.Total : null);

        _analysisProgress.Text = Model.AnalysisProgress;
        _analysisProgress.IsVisible = Model.AnalysisProgress is not null;
        AutomationProperties.SetName(_analysisProgress, Model.AnalysisProgress ?? string.Empty);
    }

    // Outside a phone the owner chooses the folder, and can choose another one at any time.
    private SettingsCard MusicFolder()
    {
        var folder = new SettingsRow(Strings.SettingsMusicFolder, Strings.SettingsMusicFolderChoose, Model.RequestAccess)
        {
            Name = "MusicFolderRow", Description = Strings.SettingsMusicFolderHint, PlaceValueBelowLabel = true, OpensPage = true,
        };
        void Show() => folder.Value = Model.HasAccess ? Model.MusicFolder : Model.MusicFolderIsAway ? Strings.LibraryGateTitleAway : Strings.SettingsNoAccess;
        Show();
        ViewLifetime.Observe(folder, Model, _ => Show());
        return new SettingsCard(folder);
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

    private void OpenFolderAccess()
    {
        if (SheetHost is not { } host) return;
        var audio = Model.HasAudioPermission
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
}
