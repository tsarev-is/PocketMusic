using Avalonia.Controls;
using PocketMusic.Core.Background;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Downloads;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.Upgrades;

namespace PocketMusic.Settings;

/// <summary>
/// The switches of the work the app does by itself. A press switches as everywhere; a finger that rests on a row for five seconds starts the process
/// at once, which shows what it does without waiting for the night.
/// </summary>
internal sealed class BackgroundSettingsView : UserControl
{
    /// <summary>
    /// How long the finger rests on a row to start its process.
    /// </summary>
    internal static readonly TimeSpan HoldToStart = TimeSpan.FromSeconds(5);

    private readonly BackgroundSettingsViewModel _model;
    private readonly List<(SettingsRow Row, Func<bool> IsOn)> _rows = [];
    private readonly SettingsRow? _marks;

    internal BackgroundSettingsView(BackgroundSettingsViewModel model)
    {
        _model = model;
        Name = "BackgroundSettingsPage";
        var switches = model.Switches;
        // It holds for every process below and starts none of them.
        var power = new SettingsCard(Switch("Battery", BackgroundTexts.Battery, BackgroundTexts.BatteryHint, () => switches.OnBattery, on => switches.OnBattery = on));
        var mixes = new SettingsCard(
            Toggle(BackgroundProcess.Editions, BackgroundTexts.EditionsHint, () => switches.Editions, on => switches.Editions = on),
            Toggle(BackgroundProcess.NewMusic, BackgroundTexts.NewMusicHint, () => model.NewMusic, on => model.NewMusic = on),
            Toggle(BackgroundProcess.Releases, BackgroundTexts.ReleasesHint, () => model.Releases, on => model.Releases = on));

        var collection = new SettingsCard();
        if (model.Albums is { } albums)
        {
            collection.Children.Add(Startable(BackgroundProcess.AlbumQuality, AlbumQualityControls.Switch(albums)));
            collection.Children.Add(AlbumQualityControls.Goal(albums));
            collection.Children.Add(AlbumQualityControls.WhenFound(albums));
        }
        if (model.Wishlist is { } wishlist)
        {
            var row = WishlistRecheckControls.Switch(wishlist, BackgroundTexts.Wishlist, "BackgroundWishlist");
            row.Description = BackgroundTexts.WishlistHint;
            ViewLifetime.Observe(row, wishlist, _ => row.IsOn = wishlist.IsOn);
            collection.Children.Add(Startable(BackgroundProcess.Wishlist, row));
        }
        if (model.Podcasts is { } podcasts)
            collection.Children.Add(Startable(BackgroundProcess.Podcasts, podcasts.NightSwitch()));
        collection.Children.Add(Toggle(BackgroundProcess.Analysis, BackgroundTexts.AnalysisHint, () => switches.Analysis, on => switches.Analysis = on));
        collection.Children.Add(Toggle(BackgroundProcess.Tidy, BackgroundTexts.TidyHint, () => switches.Tidy, on => switches.Tidy = on));
        if (model.Marks is not null)
            collection.Children.Add(_marks = new SettingsRow(UpgradeTexts.Marks, Strings.SettingsOpen, model.OpenMarks)
            {
                Name = "SoulseekMarksRow", Description = UpgradeTexts.MarksHint, PlaceValueBelowLabel = true, OpensPage = true,
            });

        var updates = new SettingsCard();
        if (model.Updates is { } app)
            updates.Children.Add(Toggle(BackgroundProcess.AppUpdate, Strings.Updates_AutomaticHint, () => app.Automatic, on => app.Automatic = on));
        if (model.HasExtractor)
            updates.Children.Add(Toggle(BackgroundProcess.Extractor, BackgroundTexts.ExtractorHint, () => model.Extractor, on => model.Extractor = on));

        List<Control> cards = [power, SettingsLayout.SectionHeading(BackgroundTexts.SectionMixes), mixes, SettingsLayout.SectionHeading(BackgroundTexts.SectionCollection), collection];
        if (updates.Children.Count > 0)
            cards.AddRange([SettingsLayout.SectionHeading(BackgroundTexts.SectionUpdates), updates]);
        Content = SettingsLayout.CardPage(BackgroundTexts.Title, [.. cards]);

        Render();
        ViewLifetime.While(this, () =>
        {
            model.Changed += Render;
            model.StartObserving();
            Render();
        }, () =>
        {
            model.Changed -= Render;
            model.StopObserving();
        });
    }

    private void Render()
    {
        foreach (var (row, isOn) in _rows)
            row.IsOn = isOn();
        if (_marks is not null && _model.Marks is { Ready.IsCompletedSuccessfully: true } marks)
            _marks.Value = UpgradeTexts.MarksValue(marks.Enabled, marks.StoppedForYield);
    }

    private SettingsRow Toggle(BackgroundProcess process, string hint, Func<bool> isOn, Action<bool> set) =>
        Startable(process, Switch(process.ToString(), BackgroundSettingsViewModel.Name(process), hint, isOn, set));

    private SettingsRow Switch(string name, string title, string hint, Func<bool> isOn, Action<bool> set)
    {
        var row = SettingsLayout.Toggle(title, () =>
        {
            set(!isOn());
            Render();
        });
        row.Name = "Background" + name;
        row.Description = hint;
        _rows.Add((row, isOn));
        return row;
    }

    private SettingsRow Startable(BackgroundProcess process, SettingsRow row)
    {
        row.OnHold(() => _model.Start(process, row.IsOn), HoldToStart);
        return row;
    }
}
