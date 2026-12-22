using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Reactive;
using PocketMusic.Core.Playback;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Texts;

namespace PocketMusic.Settings;

/// <summary>
/// The page «Эквалайзер» of the settings «Звук».
/// </summary>
public sealed class EqualizerView : UserControl
{
    /// <summary>
    /// Creates the page.
    /// </summary>
    /// <param name="model">
    /// The equalizer.
    /// </param>
    public EqualizerView(EqualizerViewModel model)
    {
        Panel = new EqualizerPanel(model);
        Content = SettingsLayout.Page(EqualizerTexts.Title, Panel);
    }

    /// <summary>
    /// The controls of the page.
    /// </summary>
    internal EqualizerPanel Panel { get; }

    /// <summary>
    /// The sheet «Эквалайзер» of «Сейчас играет», opened at the segment of the current output.
    /// </summary>
    /// <param name="model">
    /// The equalizer.
    /// </param>
    /// <returns>
    /// The sheet.
    /// </returns>
    public static BottomSheet Sheet(EqualizerViewModel model)
    {
        model.SelectOutput();
        var panel = new EqualizerPanel(model);
        var sheet = new BottomSheet(SettingsLayout.Heading(EqualizerTexts.Title), panel);
        // A drag on a slider moves the band, not the sheet.
        foreach (var slider in panel.Sliders)
            slider.AddHandler(InputElement.PointerPressedEvent, (_, _) => sheet.CancelDismissGesture(), RoutingStrategies.Tunnel);
        return sheet;
    }
}

/// <summary>
/// The switch, the presets, the segments of the outputs, the ten bands and «Сбросить»; shared by the page and the sheet.
/// </summary>
internal sealed class EqualizerPanel : StackPanel
{
    private const double SliderHeight = 176;
    private readonly EqualizerViewModel _model;
    private readonly TextBlock _unavailable;
    private readonly SettingsRow _switch;
    private readonly SettingsRow _shared;
    private readonly Dictionary<EqualizerPreset, Chip> _presets = [];
    private readonly ChipStrip _presetStrip;
    private readonly Dictionary<EqualizerProfile, (Button Button, TextBlock Now)> _segments = [];
    private readonly AdaptiveGridPanel _segmentPanel;
    private readonly Band[] _bands;
    private readonly ScrollViewer _bandStrip;
    private readonly Button _reset;
    private bool _rendering;

    internal EqualizerPanel(EqualizerViewModel model)
    {
        _model = model;
        Spacing = 12;
        Name = "EqualizerPanel";

        _unavailable = SettingsLayout.Text(EqualizerTexts.Unavailable);
        _unavailable.Name = "EqualizerUnavailable";
        _unavailable.Role(TextBlock.ForegroundProperty, "State.Error");
        AutomationProperties.SetName(_unavailable, EqualizerTexts.Unavailable);

        _switch = SettingsLayout.Toggle(EqualizerTexts.Title, () => _ = _model.SetEnabledAsync(!_model.IsEnabled));
        _switch.Name = "EqualizerSwitch";
        _switch.Description = EqualizerTexts.Hint;

        foreach (var preset in EqualizerCurve.Named.Append(EqualizerPreset.Custom))
            _presets[preset] = PresetChip(preset);
        _presetStrip = new ChipStrip(_presets.Values) { Name = "EqualizerPresets" };
        AutomationProperties.SetName(_presetStrip, EqualizerTexts.Presets);

        _shared = SettingsLayout.Toggle(EqualizerTexts.Shared, () => _ = _model.SetSharedAsync(!_model.IsShared));
        _shared.Name = "EqualizerShared";
        _shared.Description = EqualizerTexts.SharedHint;

        _segmentPanel = new AdaptiveGridPanel { Name = "EqualizerSegments", ColumnSpacing = 8, RowSpacing = 8 };
        AutomationProperties.SetName(_segmentPanel, EqualizerTexts.Outputs);
        foreach (var profile in Enum.GetValues<EqualizerProfile>())
        {
            var segment = Segment(profile);
            _segments[profile] = segment;
            _segmentPanel.Children.Add(segment.Button);
        }

        _bands = Enumerable.Range(0, EqualizerCurve.BandCount).Select(i => new Band(this, i)).ToArray();
        var columns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        columns.Children.AddRange(_bands.Select(band => band.Column));
        _bandStrip = new ScrollViewer
        {
            Name = "EqualizerBands",
            Content = columns,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        // The Fluent slider reads these brushes from its nearest resource scope.
        this.GetResourceObservable("Accent").Subscribe(new AnonymousObserver<object?>(accent =>
        {
            if (accent is not Avalonia.Media.IBrush brush) return;
            foreach (var key in new[] { "SliderThumbBackground", "SliderTrackValueFill" })
            {
                _bandStrip.Resources[key] = brush;
                _bandStrip.Resources[key + "PointerOver"] = brush;
                _bandStrip.Resources[key + "Pressed"] = brush;
            }
        }));

        _reset = SettingsLayout.Button(EqualizerTexts.Reset, () => _ = _model.ResetAsync());
        _reset.Name = "EqualizerReset";
        _reset.HorizontalAlignment = HorizontalAlignment.Left;

        Children.AddRange([_unavailable, _switch, _presetStrip, _shared, _segmentPanel, _bandStrip, _reset]);
        AttachedToVisualTree += (_, _) =>
        {
            _model.PropertyChanged += OnModelChanged;
            _model.StartObserving();
            Render();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _model.PropertyChanged -= OnModelChanged;
            _model.StopObserving();
        };
        Render();
    }

    /// <summary>
    /// The sliders of the bands, from 31 Hz up.
    /// </summary>
    internal IEnumerable<Slider> Sliders => _bands.Select(band => band.Slider);

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e) => Render();

    private Chip PresetChip(EqualizerPreset preset)
    {
        var chip = new Chip(EqualizerTexts.Preset(preset)) { Name = "EqualizerPreset" + preset };
        chip.SelectionChanged += selected =>
        {
            chip.SetSelected(true);
            _ = _model.ChoosePresetAsync(preset);
        };
        return chip;
    }

    private (Button Button, TextBlock Now) Segment(EqualizerProfile profile)
    {
        var button = Ui.Segment(EqualizerTexts.Profile(profile), "EqualizerSegment" + profile, () => _model.Select(profile));
        var label = Ui.Text(EqualizerTexts.Profile(profile));
        label.HorizontalAlignment = HorizontalAlignment.Center;
        var now = Ui.Text(EqualizerTexts.Now, "Caption");
        now.HorizontalAlignment = HorizontalAlignment.Center;
        // The text takes the color of the button, also on the accent of the selected segment.
        label.Bind(TextBlock.ForegroundProperty, button.GetObservable(Button.ForegroundProperty));
        now.Bind(TextBlock.ForegroundProperty, button.GetObservable(Button.ForegroundProperty));
        button.Content = new StackPanel { Children = { label, now } };
        return (button, now);
    }

    private void Render()
    {
        _rendering = true;
        try
        {
            var available = _model.IsAvailable;
            var editable = _model.CanEdit;
            var curve = _model.Curve;
            _unavailable.IsVisible = !available;
            _switch.IsOn = _model.IsEnabled && available;
            _switch.IsEnabled = available;
            _shared.IsOn = _model.IsShared;
            _shared.IsEnabled = editable;
            _presetStrip.IsEnabled = editable;
            foreach (var (preset, chip) in _presets)
            {
                chip.SetSelected(preset == curve.Preset);
                chip.IsVisible = preset != EqualizerPreset.Custom || curve.Preset == EqualizerPreset.Custom;
            }
            _segmentPanel.IsVisible = !_model.IsShared;
            _segmentPanel.IsEnabled = editable;
            foreach (var (profile, (button, now)) in _segments)
            {
                var current = profile == _model.Output;
                now.IsVisible = current;
                var name = EqualizerTexts.Profile(profile);
                AutomationProperties.SetName(button, current ? $"{name}, {EqualizerTexts.Now}" : name);
                Ui.SelectSegment(button, profile == _model.Selected);
            }
            _bandStrip.IsEnabled = editable;
            for (var i = 0; i < _bands.Length; i++)
                _bands[i].Show(curve.Bands[i]);
            _reset.IsEnabled = editable && !curve.Equals(EqualizerCurve.Flat);
        }
        finally
        {
            _rendering = false;
        }
    }

    private sealed class Band
    {
        private readonly int _hertz;
        private readonly TextBlock _value;
        private readonly Button _raise;
        private readonly Button _lower;

        internal Band(EqualizerPanel panel, int index)
        {
            _hertz = EqualizerCurve.Frequencies[index];
            _value = Ui.Text("", "Caption");
            _value.HorizontalAlignment = HorizontalAlignment.Center;
            AutomationProperties.SetAccessibilityView(_value, AccessibilityView.Raw);
            _raise = Ui.IconButton(Icons.Add, EqualizerTexts.Raise(_hertz), () => _ = panel._model.StepAsync(index, up: true));
            _raise.Name = $"EqualizerRaise{index}";
            _raise.HorizontalAlignment = HorizontalAlignment.Center;
            _lower = Ui.IconButton(Icons.Remove, EqualizerTexts.Lower(_hertz), () => _ = panel._model.StepAsync(index, up: false));
            _lower.Name = $"EqualizerLower{index}";
            _lower.HorizontalAlignment = HorizontalAlignment.Center;
            Slider = new Slider
            {
                Name = $"EqualizerBand{index}",
                Orientation = Orientation.Vertical,
                Minimum = (double)-EqualizerCurve.Limit,
                Maximum = (double)EqualizerCurve.Limit,
                TickFrequency = (double)EqualizerCurve.Step,
                SmallChange = (double)EqualizerCurve.Step,
                LargeChange = 1,
                IsSnapToTickEnabled = true,
                Height = SliderHeight,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            Slider.ValueChanged += (_, _) =>
            {
                if (!panel._rendering)
                    panel._model.DragBand(index, EqualizerCurve.Clamp((decimal)Slider.Value));
            };
            // The last position is saved as soon as the slider is let go.
            Slider.AddHandler(InputElement.PointerReleasedEvent, (_, _) => panel._model.EndDrag(), RoutingStrategies.Tunnel, handledEventsToo: true);
            Slider.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => panel._model.EndDrag(), RoutingStrategies.Bubble | RoutingStrategies.Direct, handledEventsToo: true);
            var frequency = Ui.Text(EqualizerTexts.Frequency(_hertz), "Caption");
            frequency.HorizontalAlignment = HorizontalAlignment.Center;
            AutomationProperties.SetAccessibilityView(frequency, AccessibilityView.Raw);
            Column = new StackPanel { MinWidth = 56, Spacing = 4, Children = { _value, _raise, Slider, _lower, frequency } };
        }

        internal StackPanel Column { get; }

        internal Slider Slider { get; }

        internal void Show(decimal gain)
        {
            Slider.Value = (double)gain;
            _value.Text = EqualizerTexts.Gain(gain);
            AutomationProperties.SetName(Slider, EqualizerTexts.SpokenBand(_hertz, gain));
            _raise.IsEnabled = gain < EqualizerCurve.Limit;
            _lower.IsEnabled = gain > -EqualizerCurve.Limit;
        }
    }
}
