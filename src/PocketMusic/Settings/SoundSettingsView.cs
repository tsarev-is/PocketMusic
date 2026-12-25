using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Settings;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Settings;

/// <summary>
/// Shows playback settings and the equalizer for the current output.
/// </summary>
internal sealed class SoundSettingsView : SettingsPageView
{
    internal SoundSettingsView(SettingsViewModel model) : base(model, SettingsParts.None)
    {
        SettingsRow loudness = null!;
        loudness = Row(Strings.SettingsLoudness, Strings.SettingsChoice, () =>
            OpenChoice(loudness, Strings.SettingsLoudness, model.Loudness, LoudnessLabel,
                [LoudnessMode.Off, LoudnessMode.Auto], mode => model.SetAsync(SettingsKeys.LoudnessMode, mode)));
        loudness.Description = Strings.SettingsLoudnessHint;
        SettingsRow preamp = null!;
        preamp = Row(Strings.SettingsPreamp, Strings.SettingsChoice,
            () => SheetHost?.Show(SettingsSheets.Preamp(model), preamp.FocusTarget));
        SettingsRow crossfade = null!;
        crossfade = Row(CrossfadeTexts.Title, Strings.SettingsChoice,
            () => SheetHost?.Show(SettingsSheets.Crossfade(model), crossfade.FocusTarget));
        crossfade.Name = "CrossfadeRow";
        crossfade.Description = CrossfadeTexts.Hint;
        var smooth = Toggle(CrossfadeTexts.Smooth, async () => await model.SetAsync(SettingsKeys.Smooth, !model.Smooth));
        smooth.Name = "SmoothRow";
        smooth.Description = CrossfadeTexts.SmoothHint;
        // Where a track fades out is known from the analysis of the sound.
        smooth.IsVisible = HostFeatures.Current.AnalyzesMusic;
        var softFades = Toggle(CrossfadeTexts.SoftFades, async () => await model.SetAsync(SettingsKeys.SoftFades, !model.SoftFades));
        softFades.Name = "SoftFadesRow";

        var children = new List<Control>();
        if (model.Equalizer is { } equalizer)
            children.Add(EqualizerCard(equalizer));
        children.AddRange([
            SettingsLayout.SectionHeading(Strings.Settings_Volume), new SettingsCard(loudness, preamp),
            SettingsLayout.SectionHeading(Strings.Settings_Transitions), new SettingsCard(crossfade, smooth, softFades),
        ]);
        Content = SettingsLayout.CardPage(Strings.Settings_Sound, children.ToArray());

        void Render()
        {
            loudness.Value = LoudnessLabel(model.Loudness);
            preamp.IsVisible = model.Loudness == LoudnessMode.Auto;
            preamp.Value = SettingsText.Preamp(model.Preamp);
            crossfade.Value = CrossfadeTexts.Value(model.Crossfade);
            smooth.IsOn = model.Smooth;
            softFades.IsOn = model.SoftFades;
        }

        Render();
        ViewLifetime.Observe(this, model, _ => Render());
    }

    private SettingsCard EqualizerCard(EqualizerViewModel model)
    {
        var row = Link(EqualizerTexts.Title, new SettingsEqualizerRef());
        row.Name = "EqualizerRow";
        var chart = new Grid { Height = 48, ColumnSpacing = 6, Name = "EqualizerPreview", IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(chart, AccessibilityView.Raw);
        var axis = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Center };
        axis.Role(Border.BackgroundProperty, "Line.Divider");
        Grid.SetColumnSpan(axis, EqualizerCurve.BandCount);
        chart.Children.Add(axis);
        var bars = new Border[EqualizerCurve.BandCount];
        for (var index = 0; index < bars.Length; index++)
        {
            chart.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            var cell = new Grid { RowDefinitions = new("*,*") };
            var bar = new Border { CornerRadius = new CornerRadius(2) };
            bar.Role(Border.BackgroundProperty, "Accent");
            bars[index] = bar;
            cell.Children.Add(bar);
            Grid.SetColumn(cell, index);
            chart.Children.Add(cell);
        }

        var output = SettingsLayout.Text(string.Empty, "Subhead");
        output.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        AutomationProperties.SetAccessibilityView(output, AccessibilityView.Raw);
        row.SetPreview(new StackPanel { Spacing = 4, Children = { chart, output } });

        void Render()
        {
            row.Value = model.Summary;
            row.Description = model.IsAvailable ? null : EqualizerTexts.Unavailable;
            output.Text = Loc.Format(Strings.Settings_CurrentOutput, EqualizerTexts.Profile(model.Output));
            AutomationProperties.SetHelpText(row.FocusTarget, output.Text);
            chart.Opacity = model.CanEdit ? 1 : .45;
            var gains = model.OutputCurve.Bands;
            for (var index = 0; index < bars.Length; index++)
            {
                var gain = gains[index];
                var bar = bars[index];
                bar.Height = Math.Max(1, (double)(Math.Abs(gain) / EqualizerCurve.Limit) * 24);
                bar.Opacity = gain < 0 ? .55 : 1;
                bar.VerticalAlignment = gain < 0 ? VerticalAlignment.Top : VerticalAlignment.Bottom;
                Grid.SetRow(bar, gain < 0 ? 1 : 0);
            }
        }

        Render();
        ViewLifetime.While(this, model.StartObserving, model.StopObserving);
        ViewLifetime.Observe(this, model, _ => Render());
        return new SettingsCard(row);
    }

    private static string LoudnessLabel(LoudnessMode mode) =>
        mode == LoudnessMode.Auto ? Strings.SettingsLoudnessAuto : Strings.SettingsLoudnessOff;
}
