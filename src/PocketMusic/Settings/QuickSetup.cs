using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.Upgrades;
using PocketMusic.ViewModels;

namespace PocketMusic.Settings;

/// <summary>
/// The page «Быстрая настройка».
/// </summary>
public sealed record QuickSetupRef : NavRef;

/// <summary>
/// «Быстрая настройка»: the few settings worth a choice at the start. It opens by itself once after the first run; who had the app before gets a
/// card on «Главная», until the page was opened or the card was put away.
/// </summary>
/// <param name="settings">
/// Keeps that it was offered.
/// </param>
/// <param name="navigator">
/// Opens the page.
/// </param>
public sealed class QuickSetupViewModel(IAppSettings settings, INavigator navigator)
{
    /// <summary>
    /// The setting that keeps that the owner saw the page or put the card away.
    /// </summary>
    public const string SeenKey = "setup.quick.seen";

    /// <summary>
    /// Raised when the card is no longer needed.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Whether nobody answered yet. The page is about what matters on a phone and is offered only there.
    /// </summary>
    public bool IsOffered => HostFeatures.Current.IsPhone && settings.Get(SeenKey) is null;

    /// <summary>
    /// Opens the page.
    /// </summary>
    public void Open() => navigator.Open(new QuickSetupRef());

    /// <summary>
    /// The page was opened, or the card was put away: it is not offered again.
    /// </summary>
    public void Seen()
    {
        if (!IsOffered)
            return;
        settings.Set(SeenKey, "1");
        Changed?.Invoke();
    }
}

/// <summary>
/// What the page works with.
/// </summary>
internal sealed record QuickSetupPage(QuickSetupViewModel Setup, SoulseekSettingsViewModel Soulseek, SettingsViewModel Settings, BackgroundSettingsViewModel Background);

/// <summary>
/// The card of «Быстрая настройка» on «Главная».
/// </summary>
internal sealed class QuickSetupCard : Border
{
    internal QuickSetupCard(QuickSetupViewModel model)
    {
        Name = "QuickSetupCard";
        Margin = new Thickness(16, 0);
        Padding = new Thickness(16, 12);
        CornerRadius = new CornerRadius(10);
        this.Role(BackgroundProperty, "Surface.Card");
        var title = Ui.Text(Strings.Setup_Title, "Headline", 2);
        AutomationProperties.SetHeadingLevel(title, 2);
        var detail = Ui.Text(Strings.Setup_CardText, "Subhead", 3);
        detail.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        var open = Ui.Button(Strings.Setup_Open, model.Open, "primary");
        open.Name = "QuickSetupOpen";
        var later = Ui.Button(Strings.Setup_NotNow, model.Seen, "secondary");
        later.Name = "QuickSetupNotNow";
        var answers = SettingsLayout.Answers(open, later);
        answers.Margin = new Thickness(0, 8, 0, 0);
        Child = new StackPanel { Spacing = 4, Children = { title, detail, answers } };
        Render();
        ViewLifetime.While(this, () =>
        {
            model.Changed += Render;
            Render();
        }, () => model.Changed -= Render);

        void Render() => IsVisible = model.IsOffered;
    }
}

/// <summary>
/// The page «Быстрая настройка»: each choice works at once and stands in «Настройки» too, so that leaving at any moment keeps the defaults of the rest.
/// </summary>
internal sealed class QuickSetupView : SettingsPageView
{
    internal QuickSetupView(QuickSetupPage page) : base(page.Settings, SettingsParts.None)
    {
        Name = "QuickSetup";
        var (soulseek, settings, background) = (page.Soulseek, page.Settings, page.Background);
        var skip = SettingsLayout.TextAction(Strings.Setup_Skip, Close);
        skip.Name = "QuickSetupSkip";
        skip.HorizontalAlignment = HorizontalAlignment.Left;
        var done = SettingsLayout.Button(Strings.Setup_Done, Close, "primary");
        done.Name = "QuickSetupDone";
        done.HorizontalAlignment = HorizontalAlignment.Stretch;
        done.Margin = new Thickness(0, 12, 0, 0);

        var connected = SettingsLayout.Text("");
        connected.Name = "QuickSetupConnected";
        connected.Margin = new Thickness(SettingsCard.Inset, 12);
        var account = new SettingsCard(connected, SoulseekSettingsView.ShareRow(soulseek));

        // Only for who switched Soulseek off before: without it there is nobody to sign in.
        var off = new SettingsCard(SettingsLayout.Toggle("Soulseek", () => _ = soulseek.EnableAsync())) { Name = "QuickSetupSoulseekOff" };

        List<Control> quality = [];
        if (background.Albums is { } albums)
            quality.AddRange([SettingsLayout.SectionHeading(Strings.Setup_Quality),
                new SettingsCard(AlbumQualityControls.Switch(albums), AlbumQualityControls.WhenFound(albums), AlbumQualityControls.Goal(albums))]);

        SettingsRow wifi = null!, battery = null!;
        wifi = SettingsLayout.Toggle(DownloadTexts.WifiOnly, async () =>
        {
            await settings.ToggleWifiOnlyAsync();
            Render();
        });
        wifi.Name = "QuickSetupWifiOnly";
        wifi.Description = Strings.Settings_WifiOnlyHint;
        battery = SettingsLayout.Toggle(BackgroundTexts.Battery, () =>
        {
            background.Switches.OnBattery = !background.Switches.OnBattery;
            Render();
        });
        battery.Name = "QuickSetupBattery";
        battery.Description = BackgroundTexts.BatteryHint;

        Content = SettingsLayout.CardPage(Strings.Setup_Title,
        [
            SettingsLayout.Text(Strings.Setup_Text), skip,
            SettingsLayout.SectionHeading("Soulseek"), SettingsLayout.Text(Strings.Setup_Soulseek), off, new SoulseekSignInForm(soulseek, takesFocus: false), account,
            .. quality,
            SettingsLayout.SectionHeading(Strings.Setup_Phone), new SettingsCard(wifi, battery), done,
        ]);
        Render();
        ViewLifetime.While(this, () =>
        {
            soulseek.Session.Changed += SessionChanged;
            settings.SourcesChanged += SessionChanged;
            page.Setup.Seen();
            _ = RenderWhenReadAsync();
        }, () =>
        {
            soulseek.Session.Changed -= SessionChanged;
            settings.SourcesChanged -= SessionChanged;
        });

        async Task RenderWhenReadAsync()
        {
            await soulseek.Session.Ready;
            Render();
        }

        void SessionChanged(object? sender, EventArgs args) => UiThread.Run(Render);

        void Render()
        {
            var preferences = soulseek.Session.Preferences;
            off.IsVisible = !preferences.Enabled;
            account.IsVisible = preferences.Enabled && soulseek.Session.SignedIn;
            connected.Text = soulseek.Session.Status == SoulseekAccountStatus.Connected ? Loc.Format(Strings.Settings_SoulseekConnected, preferences.Name)
                : Loc.Format(Strings.Setup_SignedIn, preferences.Name);
            wifi.IsOn = settings.WifiOnly;
            battery.IsOn = background.Switches.OnBattery;
        }

        void Close() => Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<ShellView>(this)?.HandleBack();
    }
}
