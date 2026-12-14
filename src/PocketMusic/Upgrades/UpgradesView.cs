using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Upgrades;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Upgrades;

/// <summary>
/// The section «Улучшения»: while no route of YouTube Music has passed the pilot there is no switch «Улучшать качество»; the row of the pilot
/// leaves once its report is closed, and «Отметки Soulseek» stay.
/// </summary>
public sealed partial class UpgradesViewModel(UpgradePilot pilot, SoulseekMarks marks, INavigator navigator, ILogger<UpgradesViewModel> logger,
    AlbumQualityViewModel? albums = null) : ObservableObject
{
    /// <summary>
    /// «Искать альбомы в лучшем качестве».
    /// </summary>
    internal AlbumQualityViewModel? Albums => albums;

    /// <summary>
    /// The pilot, once it is read.
    /// </summary>
    [ObservableProperty]
    public partial PilotStatus? Status { get; private set; }

    /// <summary>
    /// Whether the searches of the marks are allowed.
    /// </summary>
    [ObservableProperty]
    public partial bool MarksEnabled { get; private set; }

    /// <summary>
    /// Whether the app switched them off for their low yield.
    /// </summary>
    [ObservableProperty]
    public partial bool MarksLowYield { get; private set; }

    internal void Open(NavRef target) => navigator.Open(target);

    internal void StartObserving()
    {
        pilot.Changed += OnChanged;
        marks.Changed += OnChanged;
        _ = RefreshAsync();
    }

    internal void StopObserving()
    {
        pilot.Changed -= OnChanged;
        marks.Changed -= OnChanged;
    }

    internal async Task RefreshAsync()
    {
        try
        {
            var status = await pilot.ReadStatusAsync().ConfigureAwait(false);
            await marks.Ready.ConfigureAwait(false);
            UiThread.Run(() =>
            {
                MarksEnabled = marks.Enabled;
                MarksLowYield = marks.StoppedForYield;
                Status = status;
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The section of the upgrades could not be read.");
        }
    }

    private void OnChanged() => _ = RefreshAsync();
}

/// <summary>
/// The page «Улучшения».
/// </summary>
public sealed class UpgradesView : UserControl
{
    /// <summary>
    /// Initializes a new instance of the <see cref="UpgradesView"/> class.
    /// </summary>
    /// <param name="model">
    /// The view model.
    /// </param>
    public UpgradesView(UpgradesViewModel model)
    {
        var pilot = new SettingsRow(UpgradeTexts.Pilot, Strings.SettingsOpen, () => model.Open(new UpgradePilotRef()))
        {
            Name = "UpgradePilotRow", Description = UpgradeTexts.PilotHint, PlaceValueBelowLabel = true, IsVisible = false,
        };
        var marks = new SettingsRow(UpgradeTexts.Marks, Strings.SettingsOpen, () => model.Open(new SoulseekMarksRef()))
        {
            Name = "SoulseekMarksRow", Description = UpgradeTexts.MarksHint, PlaceValueBelowLabel = true,
        };
        var card = new SettingsCard(pilot, marks);
        if (model.Albums is { } albums)
            card.Children.Insert(0, AlbumQualityControls.Switch(albums));
        Content = SettingsLayout.CardPage(UpgradeTexts.Title, card);
        ViewLifetime.Observe(this, model, _ =>
        {
            pilot.IsVisible = model.Status is { Stage: not PilotStage.Closed };
            pilot.Value = model.Status is { } status ? UpgradeTexts.Stage(status) : null;
            marks.Value = UpgradeTexts.MarksValue(model.MarksEnabled, model.MarksLowYield);
        });
        ViewLifetime.While(this, model.StartObserving, model.StopObserving);
    }
}
