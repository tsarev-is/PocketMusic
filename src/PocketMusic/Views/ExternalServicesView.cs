using PocketMusic.Resources;
using Avalonia.Automation;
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
        var lrclib = Toggle(model.Lrclib, model.LrclibHint, () => model.LrclibEnabled = !model.LrclibEnabled);
        lrclib.Name = "LrclibSwitch";
        var automatic = Toggle(model.Automatic, model.AutomaticHint, () => model.AutomaticEnabled = !model.AutomaticEnabled);
        var acoustId = Toggle(Strings.AcoustIdTitle, Strings.AcoustIdData, () => model.AcoustIdEnabled = !model.AcoustIdEnabled);
        var hint = SettingsLayout.Text(string.Empty, "Subhead");
        hint.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        var edit = new Button { Command = model.EditKeyCommand };
        edit.Classes.Add("text");
        var input = new TextBox { PasswordChar = '●', PlaceholderText = Strings.AcoustIdInput };
        AutomationProperties.SetName(input, Strings.AcoustIdInput);
        input.TextChanged += (_, _) => model.KeyInput = input.Text ?? string.Empty;
        var save = new Button { Content = Strings.SettingsSave, Command = model.SaveKeyCommand };
        save.Classes.Add("primary");
        AutomationProperties.SetName(save, Strings.SettingsSave);
        var key = new StackPanel { Spacing = 8, IsVisible = model.HasAccount, Children = { hint, edit, input, save } };
        Content = SettingsLayout.Page(model.Title, musicBrainz, coverArt, lrclib, automatic, acoustId, key);
        void Refresh(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => ReadStates();
        void ReadStates()
        {
            hint.Text = model.KeyHint;
            AutomationProperties.SetName(hint, model.KeyHint);
            edit.Content = model.KeyAction;
            AutomationProperties.SetName(edit, model.KeyAction);
            edit.IsVisible = model.CanEditKey && !model.EditingKey;
            if (input.Text != model.KeyInput) input.Text = model.KeyInput;
            var focus = model.EditingKey && !input.IsVisible;
            input.IsVisible = save.IsVisible = model.EditingKey;
            if (focus) input.Focus();
            acoustId.IsOn = model.AcoustIdEnabled;
            musicBrainz.IsOn = model.MusicBrainzEnabled;
            coverArt.IsOn = model.CoverArtEnabled;
            lrclib.IsOn = model.LrclibEnabled;
            automatic.IsOn = model.AutomaticEnabled;
        }

        ReadStates();
        IDisposable? watch = null;
        AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += Refresh;
            watch?.Dispose();
            watch = model.WatchServices(() => Avalonia.Threading.Dispatcher.UIThread.Post(ReadStates));
            model.StartObserving();
            ReadStates();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= Refresh;
            watch?.Dispose();
            watch = null;
            model.StopObserving();
            input.Text = string.Empty;
        };
    }

    private static SettingsRow Toggle(string label, string description, Action action)
    {
        var row = SettingsView.Toggle(label, action);
        row.Description = description;
        return row;
    }
}
