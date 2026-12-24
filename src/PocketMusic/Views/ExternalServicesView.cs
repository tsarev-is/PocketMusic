using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Resources;
using PocketMusic.ViewModels;

namespace PocketMusic.Views;

/// <summary>
/// Shows switches for external services.
/// </summary>
public sealed class ExternalServicesView : UserControl
{
    /// <summary>
    /// Initializes the privacy view.
    /// </summary>
    public ExternalServicesView(ExternalServicesViewModel model)
    {
        var musicBrainz = Toggle(model.MusicBrainz, model.MusicBrainzHint, () => model.MusicBrainzEnabled = !model.MusicBrainzEnabled);
        var coverArt = Toggle(model.CoverArt, model.CoverArtHint, () => model.CoverArtEnabled = !model.CoverArtEnabled);
        var lrclib = Toggle(model.Lrclib, model.LrclibHint, () => model.LrclibEnabled = !model.LrclibEnabled);
        lrclib.Name = "LrclibSwitch";
        var automatic = Toggle(model.Automatic, model.AutomaticHint, () => model.AutomaticEnabled = !model.AutomaticEnabled);
        var coverSources = Toggle(Strings.CoverSourcesTitle, Strings.CoverSourcesHint, async () => await model.ToggleCoverSourcesAsync());
        coverSources.Name = "CoverFromSourcesSwitch";
        var acoustId = Toggle(Strings.AcoustIdTitle, Strings.AcoustIdData, () => model.AcoustIdEnabled = !model.AcoustIdEnabled);
        var newReleases = Toggle(Texts.FollowTexts.PrivacyNewReleases, Texts.FollowTexts.PrivacyNewReleasesHint,
            () => model.NewReleasesEnabled = !model.NewReleasesEnabled);
        newReleases.Name = "NewReleasesSwitch";
        var candidates = Toggle(Texts.EditionTexts.Candidates, Texts.EditionTexts.CandidatesHint,
            () => model.DiscoveryCandidatesEnabled = !model.DiscoveryCandidatesEnabled);
        candidates.Name = "DiscoveryCandidatesSwitch";
        // The same choice as «Новое из сети» in «Рекомендациях», under the name the journal of requests gives its operation.
        Control streams = model.Settings is { } settings ? NetworkTracks.NetworkTrackSettingsRows.Mode(settings, work => work(), Texts.NetworkTrackTexts.Operation)
            : new StackPanel { IsVisible = false };
        var subscriptionDownloads = Toggle(Texts.FollowTexts.PrivacySubscriptionDownloads, Texts.FollowTexts.PrivacySubscriptionDownloadsHint,
            () => model.SubscriptionDownloadsEnabled = !model.SubscriptionDownloadsEnabled);
        subscriptionDownloads.Name = "SubscriptionDownloadsSwitch";
        var hint = SettingsLayout.Text(string.Empty, "Subhead");
        hint.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        var edit = new Button { Command = model.EditKeyCommand };
        edit.Classes.Add("link");
        var input = new TextBox { PasswordChar = '●', PlaceholderText = Strings.AcoustIdInput };
        AutomationProperties.SetName(input, Strings.AcoustIdInput);
        input.TextChanged += (_, _) => model.KeyInput = input.Text ?? string.Empty;
        var save = new Button { Content = Strings.SettingsSave, Command = model.SaveKeyCommand };
        save.Classes.Add("primary");
        input.FocusOnOpen();
        input.OnSubmit(() =>
        {
            if (save.IsEffectivelyEnabled) model.SaveKeyCommand.Execute(null);
        });
        AutomationProperties.SetName(save, Strings.SettingsSave);
        var key = new StackPanel { Spacing = 8, Margin = new Avalonia.Thickness(SettingsCard.Inset, 0, SettingsCard.Inset, 12), IsVisible = model.HasAccount, Children = { hint, edit, input, save } };
        // The nightly recheck of the wishlist: the same switch as in «Желаемое», and its limit.
        var recheck = new StackPanel { Name = "RecheckSection", IsVisible = model.Recheck is not null && HostFeatures.Current.IsPhone };
        if (model.Recheck is { } wishlist)
        {
            var toggle = Downloads.WishlistRecheckControls.Switch(wishlist, Texts.RecheckTexts.Operation, "WishlistRecheckSwitch");
            toggle.Description = Texts.RecheckTexts.ServiceHint;
            var limit = Downloads.WishlistRecheckControls.Limit(wishlist);
            recheck.Children.Add(toggle);
            recheck.Children.Add(limit);
            ViewLifetime.Observe(recheck, wishlist, _ =>
            {
                toggle.IsOn = wishlist.IsOn;
                limit.Value = Texts.RecheckTexts.LimitOf(wishlist.Limit);
            });
        }

        // «Интернет-радио»: the catalog of stations and their streams, and «Радио только по Wi-Fi».
        var listening = new SettingsCard { IsVisible = model.Radio is not null || model.Podcasts is not null };
        if (model.Radio is { } consent)
            listening.Children.Add(InternetRadio.RadioConsentControls.Section(consent));
        if (model.Podcasts is { } podcasts)
            listening.Children.Add(podcasts.Section());
        Content = SettingsLayout.CardPage(model.Title, new SettingsCard(musicBrainz, coverArt, coverSources, lrclib, acoustId, key),
            new SettingsCard(newReleases, candidates, streams, subscriptionDownloads, recheck), listening, new SettingsCard(automatic));
        void Refresh(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => ReadStates();
        void ReadStates()
        {
            hint.Text = model.KeyHint;
            AutomationProperties.SetName(hint, model.KeyHint);
            edit.Content = model.KeyAction;
            AutomationProperties.SetName(edit, model.KeyAction);
            edit.IsVisible = model.CanEditKey && !model.EditingKey;
            if (input.Text != model.KeyInput) input.Text = model.KeyInput;
            input.IsVisible = save.IsVisible = model.EditingKey;
            acoustId.IsOn = model.AcoustIdEnabled;
            musicBrainz.IsOn = model.MusicBrainzEnabled;
            coverArt.IsOn = model.CoverArtEnabled;
            coverSources.IsOn = model.CoverSourcesEnabled;
            coverSources.IsEnabled = model.CanChangeCoverSources;
            lrclib.IsOn = model.LrclibEnabled;
            automatic.IsOn = model.AutomaticEnabled;
            newReleases.IsOn = model.NewReleasesEnabled;
            candidates.IsOn = model.DiscoveryCandidatesEnabled;
            subscriptionDownloads.IsOn = model.SubscriptionDownloadsEnabled;
        }

        ReadStates();
        IDisposable? watch = null;
        AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += Refresh;
            model.CoverSourcesChanged += OnCoverSourcesChanged;
            watch?.Dispose();
            watch = model.WatchServices(() => Avalonia.Threading.Dispatcher.UIThread.Post(ReadStates));
            model.StartObserving();
            ReadStates();
            _ = model.CoverPermissionsReady.ContinueWith(_ => Dispatcher.UIThread.Post(ReadStates),
                CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= Refresh;
            model.CoverSourcesChanged -= OnCoverSourcesChanged;
            watch?.Dispose();
            watch = null;
            model.StopObserving();
            input.Text = string.Empty;
        };

        void OnCoverSourcesChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(ReadStates);
    }

    private static SettingsRow Toggle(string label, string description, Action action)
    {
        var row = SettingsLayout.Toggle(label, action);
        row.Description = description;
        return row;
    }
}
