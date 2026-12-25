using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Layout;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Settings;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Settings;

internal static class SettingsSheets
{
    internal static string ThemeLabel(ThemeChoice value) => value switch
    {
        ThemeChoice.Dark => Strings.SettingsDark,
        ThemeChoice.Light => Strings.SettingsLight,
        _ => Strings.SettingsSystem,
    };

    internal static BottomSheet Appearance(SettingsViewModel model)
    {
        ThemeChoice[] themes = [ThemeChoice.System, ThemeChoice.Light, ThemeChoice.Dark];
        var body = new StackPanel();
        var radios = new List<RadioButton>();
        foreach (var theme in themes)
        {
            var radio = SettingsLayout.Choice(ThemeLabel(theme), model.Theme == theme, "AppearanceThemes");
            radio.Click += async (_, _) => await model.SetAsync(SettingsKeys.Theme, theme);
            radios.Add(radio);
            body.Children.Add(radio);
        }

        var accent = SettingsLayout.Toggle(Strings.SettingsCoverAccent,
            async () => await model.SetAsync(SettingsKeys.CoverAccent, !model.CoverAccent));
        accent.Description = Strings.Settings_CoverAccentHint;
        var language = new SettingsRow(Strings.Settings_Language, Strings.SettingsOpen, model.OpenLanguage)
        {
            OpensPage = true, PlaceValueBelowLabel = true, IsVisible = model.HasLanguage && !model.ChoosesLanguage,
        };
        body.Children.AddRange([accent, language]);
        if (model.ChoosesLanguage)
            body.Children.AddRange(Languages(model));
        var sheet = new BottomSheet(SettingsLayout.Heading(Strings.SettingsAppearance), body);

        void Render()
        {
            for (var index = 0; index < themes.Length; index++)
                radios[index].IsChecked = model.Theme == themes[index];
            accent.IsOn = model.CoverAccent;
            language.Value = model.LanguageValue;
        }

        Render();
        ViewLifetime.Observe(sheet, model, _ => Render());
        return sheet;
    }

    // The languages of the app, where the system has no setting of its own for them.
    private static IEnumerable<Control> Languages(SettingsViewModel model)
    {
        yield return SettingsLayout.SectionHeading(Strings.Settings_Language);
        foreach (var choice in new[] { null, UiLanguage.English, UiLanguage.Russian })
        {
            var radio = SettingsLayout.Choice(SettingsText.Language(choice, model.SystemLanguage), model.ChosenLanguage == choice, "AppearanceLanguages");
            radio.Click += (_, _) => model.ChooseLanguage(choice);
            yield return radio;
        }
    }

    internal static BottomSheet Preamp(SettingsViewModel model) =>
        Range(Strings.SettingsPreamp, (double)SettingsKeys.PreampMin, (double)SettingsKeys.PreampMax,
            (double)SettingsKeys.PreampStep, (double)model.Preamp,
            value => SettingsText.Preamp(SettingsKeys.ClampPreamp((decimal)value)),
            value => model.SetAsync(SettingsKeys.Preamp, SettingsKeys.ClampPreamp((decimal)value)));

    internal static BottomSheet Crossfade(SettingsViewModel model) =>
        Range(CrossfadeTexts.Title, 0, TransitionPlanner.MaximumSeconds, 1, model.Crossfade,
            value => CrossfadeTexts.Value((int)value),
            value => model.SetAsync(SettingsKeys.Crossfade, (int)value), CrossfadeTexts.Hint, "CrossfadeSlider",
            Strings.Crossfade_Decrease, Strings.Crossfade_Increase);

    private static BottomSheet Range(string title, double minimum, double maximum, double step, double current,
        Func<double, string> format, Func<double, Task> save, string? hint = null, string? name = null, string? decrease = null, string? increase = null)
    {
        var value = SettingsLayout.Text(string.Empty, "Headline");
        var slider = new Slider
        {
            Name = name, Minimum = minimum, Maximum = maximum, TickFrequency = step,
            SmallChange = step, LargeChange = 1, IsSnapToTickEnabled = true, Value = current,
        };
        AutomationProperties.SetAccessibilityView(value, AccessibilityView.Raw);
        var minus = SettingsLayout.Button("−", () => slider.Value -= step);
        var plus = SettingsLayout.Button("+", () => slider.Value += step);
        AutomationProperties.SetName(minus, decrease ?? Strings.SettingsDecrease);
        AutomationProperties.SetName(plus, increase ?? Strings.SettingsIncrease);
        void Render()
        {
            value.Text = format(slider.Value);
            AutomationProperties.SetName(slider, $"{title}, {value.Text}");
            minus.IsEnabled = slider.Value > minimum;
            plus.IsEnabled = slider.Value < maximum;
        }

        Render();
        slider.ValueChanged += async (_, _) =>
        {
            Render();
            await save(slider.Value);
        };
        var buttons = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 8 };
        buttons.Place(minus, 0);
        value.HorizontalAlignment = HorizontalAlignment.Center;
        buttons.Place(value, 1);
        buttons.Place(plus, 2);
        var body = new StackPanel { Spacing = 8 };
        if (hint is not null)
        {
            var text = SettingsLayout.Text(hint, "Subhead");
            text.Name = "ChoiceHint";
            body.Children.Add(text);
        }
        body.Children.AddRange([slider, buttons]);
        var sheet = new BottomSheet(SettingsLayout.Heading(title), body);
        slider.AddHandler(InputElement.PointerPressedEvent, (_, _) => sheet.CancelDismissGesture(), RoutingStrategies.Tunnel);
        return sheet;
    }

    internal static BottomSheet OpenPassword(SheetHost host, PasswordSheetViewModel model, InputElement? source = null)
    {
        var password = PasswordBox(Strings.SettingsPassword);
        var confirmation = PasswordBox(Strings.SettingsConfirmation);
        var show = SettingsLayout.Toggle(Strings.SettingsShowPassword, () =>
        {
            var reveal = password.PasswordChar != '\0';
            password.PasswordChar = confirmation.PasswordChar = reveal ? '\0' : '●';
        });
        var minimum = SettingsLayout.Text(Strings.SettingsPasswordLength);
        IDisposable? minimumColor = null;
        bool? minimumError = null;
        var mismatch = SettingsLayout.Text(Strings.SettingsPasswordMismatch);
        var warning = SettingsLayout.Text(Strings.SettingsPasswordWarning);
        var progress = SettingsLayout.Text(Strings.SettingsCheckingPassword);
        var failure = SettingsLayout.Text("");
        failure.Role(TextBlock.ForegroundProperty, "State.Error");
        mismatch.Role(TextBlock.ForegroundProperty, "State.Error");
        var body = new StackPanel { Spacing = 8, Children = { password } };
        if (!model.Unlock) body.Children.AddRange([minimum, confirmation, mismatch]);
        body.Children.AddRange([show, warning, progress, failure]);
        var save = new Button { Content = Strings.SettingsSave, HorizontalAlignment = HorizontalAlignment.Stretch };
        save.Classes.Add("primary");
        AutomationProperties.SetName(save, Strings.SettingsSave);
        var sheet = new BottomSheet(SettingsLayout.Heading(Strings.SettingsPasswordTitle), body, save);
        password.TextChanging += (_, _) => model.Password = password.Text ?? "";
        confirmation.TextChanging += (_, _) => model.Confirmation = confirmation.Text ?? "";
        password.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBox.PasswordCharProperty) show.IsOn = password.PasswordChar == '\0';
        };
        var active = true;
        var attempted = false;
        save.Click += async (_, _) =>
        {
            if (await model.TrySaveAsync() && active) host.TryCloseTop();
        };
        model.PropertyChanged += (_, _) => Refresh();
        show.IsOn = false;
        Refresh();
        host.Closed += Closed;
        password.SubmitWith(save, Validate);
        confirmation.SubmitWith(save, Validate);
        host.Show(sheet, source);
        password.Focus();
        return sheet;

        void Validate()
        {
            attempted = true;
            Refresh();
            if (mismatch.IsVisible) confirmation.Focus();
        }

        void Refresh()
        {
            save.IsEnabled = model.CanSave;
            password.IsEnabled = confirmation.IsEnabled = show.IsEnabled = !model.IsBusy;
            var tooShort = attempted && !model.Unlock &&
                BackupPasswordService.Validate(model.Password, model.Password) == PasswordResult.TooShort;
            if (minimumError != tooShort)
            {
                minimumColor?.Dispose();
                minimumColor = minimum.Bind(TextBlock.ForegroundProperty,
                    minimum.GetResourceObservable(tooShort ? "State.Error" : "Text.Secondary"));
                minimumError = tooShort;
            }
            mismatch.IsVisible = attempted && !model.Unlock && model.Validation == PasswordResult.Mismatch;
            password.Error(tooShort ? minimum.Text : model.Error);
            confirmation.Error(mismatch.IsVisible ? mismatch.Text : null);
            failure.IsVisible = model.Error is not null;
            failure.Text = model.Error;
            progress.IsVisible = model.IsBusy;
        }

        void Closed(BottomSheet closing)
        {
            if (closing != sheet) return;
            active = false;
            host.Closed -= Closed;
            password.Text = confirmation.Text = "";
            model.Password = model.Confirmation = "";
        }
    }

    private static TextBox PasswordBox(string label)
    {
        var field = new TextBox { PlaceholderText = label, PasswordChar = '●' };
        AutomationProperties.SetName(field, label);
        return field;
    }
}
