using Avalonia.Controls;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;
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
        var automatic = Toggle(model.Automatic, model.AutomaticHint, () => model.AutomaticEnabled = !model.AutomaticEnabled);
        Content = SettingsLayout.Page(model.Title, musicBrainz, coverArt, automatic);

        void Refresh(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => ReadStates();
        void ReadStates()
        {
            musicBrainz.IsOn = model.MusicBrainzEnabled;
            coverArt.IsOn = model.CoverArtEnabled;
            automatic.IsOn = model.AutomaticEnabled;
        }

        ReadStates();
        AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += Refresh;
            ReadStates();
        };
        DetachedFromVisualTree += (_, _) => model.PropertyChanged -= Refresh;
    }

    private static SettingsRow Toggle(string label, string description, Action action)
    {
        var row = SettingsView.Toggle(label, action);
        row.Description = description;
        return row;
    }
}
