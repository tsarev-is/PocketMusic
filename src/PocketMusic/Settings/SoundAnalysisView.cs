using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Settings;

/// <summary>
/// The page «Анализ звучания»: what it is for, the state of the model with its one button, and the progress.
/// </summary>
internal sealed class SoundAnalysisView : UserControl
{
    private readonly SoundAnalysisViewModel _model;
    private readonly SettingsRow _status = new(SoundTexts.Model) { Name = "SoundModelStatus", PlaceValueBelowLabel = true };
    private readonly ProgressBar _received = new() { Name = "SoundModelProgress", Maximum = 1 };
    private readonly TextBlock _progress = SettingsLayout.Text(string.Empty);
    private readonly ContentControl _action = new() { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };

    internal SoundAnalysisView(SoundAnalysisViewModel model)
    {
        _model = model;
        Name = "SoundAnalysis";
        _progress.Name = "SoundProgress";
        AutomationProperties.SetName(_received, SoundTexts.Operation);
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        Content = SettingsLayout.CardPage(SoundTexts.Title, SettingsLayout.Text(SoundTexts.About),
            new StackPanel { Spacing = 8, Children = { new SettingsCard(_status), _received, _action, _progress } }, SettingsLayout.Text(SoundTexts.Sources, "Subhead"));
        Refresh();
        ViewLifetime.Observe(this, model, _ => Refresh());
        ViewLifetime.While(this, model.StartObserving, model.StopObserving);
    }

    private void Refresh()
    {
        _status.Value = _model.Status;
        _received.IsVisible = _model.IsDownloading;
        _received.Value = _model.Received;
        _progress.Text = _model.Progress;
        _progress.IsVisible = _model.Progress is not null;
        var label = _model.Action;
        if (_action.Content is Button { Tag: string shown } && shown == label) return;

        // The button keeps the focus and the pressed look while only the numbers change; another label is another button.
        var style = _model.State is SoundModelState.Installed or SoundModelState.Downloading ? "secondary" : "primary";
        var button = SettingsLayout.Button(label, async () => await _model.RunAsync(), style);
        button.Name = "SoundModelAction";
        button.Tag = label;
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        _action.Content = button;
    }
}
