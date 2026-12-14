using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Discography;

/// <summary>
/// The subscription to an artist on the screens: the button of the artist page, the snackbars of «Подписаться» and «Отписаться», the
/// settings sheet and the offer after a discography.
/// </summary>
internal static class ArtistFollowUi
{
    internal static ArtistFollows? Follows => Ui.Service<ArtistFollows>();

    /// <summary>
    /// Builds the button «Подписаться» / «Вы подписаны» of an artist page: the first subscribes, the second opens the settings.
    /// </summary>
    /// <param name="target">
    /// The artist of the page.
    /// </param>
    /// <param name="discography">
    /// The discography of the page, whose chosen artist of MusicBrainz the subscription takes.
    /// </param>
    /// <param name="section">
    /// The discography section, which asks the owner to choose the artist of MusicBrainz first when the name has several.
    /// </param>
    /// <returns>
    /// The button, or <see langword="null"/> without the subscriptions.
    /// </returns>
    internal static Button? Button(Func<FollowTarget> target, Func<DiscographyViewModel?> discography, Func<DiscographySection?> section) =>
        Button(() => WithChosenArtist(target(), discography()), button => _ = FollowAsync(button, target(), discography(), section()));

    /// <summary>
    /// Builds a subscription button with a screen-specific action for a new follow.
    /// Existing subscriptions open their settings.
    /// </summary>
    /// <param name="target">
    /// Supplies the current artist identity.
    /// </param>
    /// <param name="subscribe">
    /// Starts the follow flow with the pressed button as its anchor.
    /// </param>
    /// <returns>
    /// The button, or <see langword="null"/> when subscriptions are unavailable.
    /// </returns>
    internal static Button? Button(Func<FollowTarget> target, Action<Button> subscribe)
    {
        if (Follows is not { } follows)
            return null;
        var button = Ui.Button(FollowTexts.Follow, () => { }, "secondary");
        button.Name = "ArtistFollowButton";
        FollowedArtist? Current() => follows.Find(target());
        void Update()
        {
            var followed = Current() is not null;
            var text = followed ? FollowTexts.Following : FollowTexts.Follow;
            button.Content = text;
            AutomationProperties.SetName(button, text);
        }
        button.Click += (_, _) =>
        {
            if (Current() is { } followed)
                ShowSettings(button, followed.Id);
            else
                subscribe(button);
        };
        void OnChanged() => Dispatcher.UIThread.Post(Update);
        button.AttachedToVisualTree += (_, _) =>
        {
            follows.Changed += OnChanged;
            if (!follows.Loaded)
                _ = follows.LoadAsync();
            Update();
        };
        button.DetachedFromVisualTree += (_, _) => follows.Changed -= OnChanged;
        Update();
        return button;
    }

    /// <summary>
    /// Subscribes to an artist: first finds its artist of MusicBrainz as the discography does, and lets the owner choose when the name has
    /// several and none is chosen, from the artist page (also before its discography loaded) and from the menu of the artist.
    /// </summary>
    /// <param name="anchor">
    /// The control the snackbar and the sheets belong to.
    /// </param>
    /// <param name="target">
    /// The artist.
    /// </param>
    /// <param name="discography">
    /// The discography of the page, if any.
    /// </param>
    /// <param name="section">
    /// The discography section, if any.
    /// </param>
    /// <param name="onFollowed">
    /// Records a link to the subscription after a direct follow or a choice in the sheet.
    /// </param>
    /// <returns>
    /// A task that completes after the follow or dismissal, or when the page takes over the choice.
    /// </returns>
    internal static async Task FollowAsync(Control? anchor, FollowTarget target, DiscographyViewModel? discography, DiscographySection? section,
        Func<FollowedArtist, Task>? onFollowed = null)
    {
        Task SubscribeAsync(FollowTarget selected) => FollowChosenAsync(anchor, selected, onFollowed: onFollowed);

        target = WithChosenArtist(target, discography);
        if (target.Mbid is null && section?.ChooseArtist(choice => SubscribeAsync(target with { Mbid = choice?.Artist.Id })) == true)
            return;
        if (target.Mbid is null && Ui.Service<DiscographyCatalog>() is { } catalog && Ui.Service<DiscographyStore>() is { } store)
        {
            var artist = new DiscographyArtist(target.Name, target.LocalId, target.SourceId, Source: target.Source ?? "YouTubeMusic");
            var options = await store.OptionsAsync(artist);
            var (mbid, choices) = await catalog.ResolveArtistAsync(artist, options, CancellationToken.None);
            if (mbid is not null)
                target = target with { Mbid = mbid };
            else if (choices.Count > 0)
            {
                if (Host(anchor) is not { } host)
                    return;
                var (selected, choice) = await DiscographySection.ShowArtistChoiceAsync(host, choices);
                if (!selected)
                    return;
                if (choice is not null)
                    await catalog.ChooseArtistAsync(artist, options, choice.Artist.Id);
                target = target with { Mbid = choice?.Artist.Id };
            }
        }

        await SubscribeAsync(target);
    }

    /// <summary>
    /// Gives a subscription made without the artist of MusicBrainz the artist the owner chose later in the discography.
    /// </summary>
    /// <param name="artist">
    /// The artist of the discography.
    /// </param>
    /// <param name="mbid">
    /// The chosen artist of MusicBrainz.
    /// </param>
    /// <returns>
    /// A task that completes when the subscription is updated.
    /// </returns>
    internal static async Task AdoptArtistAsync(DiscographyArtist artist, string mbid)
    {
        if (Follows is not { } follows)
            return;
        if (!follows.Loaded)
            await follows.LoadAsync();
        var target = new FollowTarget(artist.Name, artist.LocalId, null, artist.NetworkId is null ? null : artist.Source, artist.NetworkId);
        if (follows.Find(target) is { Mbid: null } followed)
            await follows.ChooseArtistAsync(followed.Id, mbid);
    }

    /// <summary>
    /// Ends a subscription, with «Отменить» in the snackbar.
    /// </summary>
    /// <param name="artistId">
    /// The artist.
    /// </param>
    /// <returns>
    /// A task that completes when the subscription is ended.
    /// </returns>
    internal static async Task UnfollowAsync(long artistId)
    {
        if (Follows is not { } follows || await follows.UnfollowAsync(artistId) is not { } previous)
            return;
        // An undoable operation: five seconds and the priority of «Отменить» over the other messages.
        Ui.Service<SnackbarQueue>()?.Show(new SnackbarMessage(FollowTexts.Unfollowed, new UnfollowUndo(follows, previous), FollowTexts.Undo));
    }

    private sealed class UnfollowUndo(ArtistFollows follows, FollowedArtist previous) : IUndoableOperation
    {
        public void Undo() => _ = follows.RestoreAsync(previous);
    }

    /// <summary>
    /// Opens the settings of a subscription: the mode, the line of the automatic downloads and the release types; each change is
    /// applied at once.
    /// </summary>
    /// <param name="anchor">
    /// A control of the screen, to find the sheets.
    /// </param>
    /// <param name="artistId">
    /// The artist.
    /// </param>
    internal static void ShowSettings(Control? anchor, long artistId)
    {
        if (Follows is not { } follows || Host(anchor) is not { } host || follows.Find(artistId) is not { } artist)
            return;
        var body = new StackPanel { Name = "FollowSettings", Spacing = 4 };
        body.Children.Add(Ui.Text(artist.Name, "Headline", 2));
        body.Children.Add(SettingsLayout.Heading(FollowTexts.ModeHeading, "Headline", 2));
        var radar = Choice(FollowTexts.RadarOnly, "FollowModeRadar", artist.Mode == FollowMode.RadarOnly);
        var auto = Choice(FollowTexts.AutoDownload, "FollowModeAuto", artist.Mode == FollowMode.AutoDownload);
        var since = Ui.Text("", "Subhead", 3);
        since.Name = "FollowSince";
        body.Children.Add(radar);
        body.Children.Add(auto);
        body.Children.Add(since);
        body.Children.Add(SettingsLayout.Heading(FollowTexts.TypesHeading, "Headline", 2));
        body.Children.Add(Ui.Text(FollowTexts.TypesHint, "Subhead", 2));
        var types = new Dictionary<ReleaseTypes, SettingsRow>();
        foreach (var type in FollowedArtist.Choosable)
        {
            var row = SettingsLayout.Toggle(FollowTexts.Type(type), () => _ = ToggleTypeAsync(type));
            row.Name = "FollowType." + type;
            types[type] = row;
            body.Children.Add(row);
        }

        void Show(FollowedArtist current)
        {
            artist = current;
            radar.IsChecked = current.Mode == FollowMode.RadarOnly;
            auto.IsChecked = current.Mode == FollowMode.AutoDownload;
            since.IsVisible = current.Mode == FollowMode.AutoDownload;
            since.Text = current.Mode == FollowMode.AutoDownload ? FollowTexts.Since(current) : "";
            AutomationProperties.SetName(since, since.Text);
            foreach (var (type, row) in types)
                row.IsOn = current.Types.HasFlag(type);
        }

        async Task SetModeAsync(FollowMode mode)
        {
            if (await follows.SetModeAsync(artist.Id, mode) is { } current)
                Show(current);
        }

        async Task ToggleTypeAsync(ReleaseTypes type)
        {
            // One bit in the database: two taps in a row each change their own type.
            if (await follows.ToggleTypeAsync(artist.Id, type) is { } current)
                Show(current);
        }

        radar.Click += (_, _) => _ = SetModeAsync(FollowMode.RadarOnly);
        auto.Click += (_, _) => _ = SetModeAsync(FollowMode.AutoDownload);
        Show(artist);
        var footer = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                Ui.Button(FollowTexts.Done, () => host.TryCloseTop(), "primary"),
                Ui.Button(FollowTexts.Unfollow, () => { host.TryCloseTop(); _ = UnfollowAsync(artist.Id); }),
            },
        };
        host.Show(new BottomSheet(PlayerSheets.Header(FollowTexts.SettingsTitle), body, footer) { Name = "FollowSettingsSheet" });
    }

    /// <summary>
    /// Offers the subscription after a discography was downloaded: «Подписаться на исполнителя?» with the switch of the automatic
    /// downloads, off.
    /// </summary>
    /// <param name="anchor">
    /// A control of the screen, to find the sheets.
    /// </param>
    /// <param name="target">
    /// The artist of the discography.
    /// </param>
    internal static void ShowOffer(Control? anchor, FollowTarget target)
    {
        if (Follows is null || Host(anchor) is not { } host)
            return;
        SettingsRow? automatic = null;
        automatic = SettingsLayout.Toggle(FollowTexts.OfferToggle, () => automatic!.IsOn = !automatic.IsOn);
        automatic.Name = "FollowOfferAutomatic";
        automatic.IsOn = false;
        var body = new StackPanel
        {
            Name = "FollowOffer",
            Spacing = 8,
            Children = { Ui.Text(target.Name, "Headline", 2), Ui.Text(FollowTexts.OfferText, "Subhead", 3), automatic },
        };
        var footer = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                Ui.Button(FollowTexts.Follow, () =>
                {
                    host.TryCloseTop();
                    _ = FollowChosenAsync(anchor, target, automatic.IsOn ? FollowMode.AutoDownload : FollowMode.RadarOnly);
                }, "primary"),
                Ui.Button(FollowTexts.Later, () => host.TryCloseTop(), "link"),
            },
        };
        host.Show(new BottomSheet(PlayerSheets.Header(FollowTexts.OfferTitle), body, footer) { Name = "FollowOfferSheet" });
    }

    private static async Task FollowChosenAsync(Control? anchor, FollowTarget target, FollowMode mode = FollowMode.RadarOnly,
        Func<FollowedArtist, Task>? onFollowed = null)
    {
        if (Follows is not { } follows)
            return;
        var followed = await follows.FollowAsync(target, mode);
        if (onFollowed is not null)
            await onFollowed(followed);
        Ui.Service<SnackbarQueue>()?.Show(new SnackbarMessage(FollowTexts.Followed(followed.Name), ActionLabel: FollowTexts.Configure,
            Action: () => ShowSettings(anchor, followed.Id)));
    }

    private static FollowTarget WithChosenArtist(FollowTarget target, DiscographyViewModel? discography) =>
        target.Mbid is null && (discography?.Catalog?.ArtistMbid ?? discography?.Options.ArtistMbid) is { } mbid ? target with { Mbid = mbid } : target;

    private static RadioButton Choice(string text, string name, bool selected)
    {
        var radio = new RadioButton
        {
            Content = SettingsLayout.Text(text), GroupName = "FollowMode", IsChecked = selected, MinHeight = 48, Name = name,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        radio.Classes.Add("choice");
        AutomationProperties.SetName(radio, text);
        return radio;
    }

    internal static SheetHost? Host(Control? anchor) => anchor as SheetHost ?? anchor?.FindAncestorOfType<SheetHost>() ??
        (Ui.Service<ShellViewModel>()?.Surface as ShellView)?.Sheets;
}
