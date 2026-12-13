using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Layout;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.Settings;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;

namespace PocketMusic.Settings;

internal static class SettingsSheets
{
    internal static BottomSheet Preamp(SettingsViewModel model)
    {
        var value = SettingsLayout.Text(SettingsText.Preamp(model.Preamp), "Headline");
        var slider = new Slider
        {
            Minimum = (double)SettingsKeys.PreampMin,
            Maximum = (double)SettingsKeys.PreampMax,
            TickFrequency = (double)SettingsKeys.PreampStep,
            SmallChange = (double)SettingsKeys.PreampStep,
            LargeChange = 1,
            IsSnapToTickEnabled = true,
            Value = (double)model.Preamp,
        };
        AutomationProperties.SetName(slider, Strings.SettingsPreamp);
        var minus = SettingsLayout.Button("−", () => slider.Value -= (double)SettingsKeys.PreampStep);
        var plus = SettingsLayout.Button("+", () => slider.Value += (double)SettingsKeys.PreampStep);
        AutomationProperties.SetName(minus, Strings.SettingsDecrease);
        AutomationProperties.SetName(plus, Strings.SettingsIncrease);
        slider.ValueChanged += async (_, _) =>
        {
            var db = SettingsKeys.ClampPreamp((decimal)slider.Value);
            value.Text = SettingsText.Preamp(db);
            AutomationProperties.SetName(slider, $"{Strings.SettingsPreamp}, {value.Text}");
            minus.IsEnabled = db > SettingsKeys.PreampMin;
            plus.IsEnabled = db < SettingsKeys.PreampMax;
            await model.SetAsync(SettingsKeys.Preamp, db);
        };
        minus.IsEnabled = model.Preamp > SettingsKeys.PreampMin;
        plus.IsEnabled = model.Preamp < SettingsKeys.PreampMax;
        var buttons = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 8 };
        buttons.Place(minus, 0);
        value.HorizontalAlignment = HorizontalAlignment.Center;
        buttons.Place(value, 1);
        buttons.Place(plus, 2);
        var sheet = new BottomSheet(SettingsLayout.Heading(Strings.SettingsPreamp),
            new StackPanel { Spacing = 8, Children = { slider, buttons } });
        slider.AddHandler(InputElement.PointerPressedEvent, (_, _) => sheet.CancelDismissGesture(), RoutingStrategies.Tunnel);
        return sheet;
    }

    internal static BottomSheet OpenPassword(SheetHost host, PasswordSheetViewModel model)
    {
        var password = PasswordBox(Strings.SettingsPassword);
        var confirmation = PasswordBox(Strings.SettingsConfirmation);
        var show = SettingsView.Toggle(Strings.SettingsShowPassword, () =>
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
        password.TextChanged += (_, _) => model.Password = password.Text ?? "";
        confirmation.TextChanged += (_, _) => model.Confirmation = confirmation.Text ?? "";
        password.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBox.PasswordCharProperty) show.IsOn = password.PasswordChar == '\0';
        };
        var active = true;
        save.Click += async (_, _) =>
        {
            if (await model.TrySaveAsync() && active) host.TryCloseTop();
        };
        model.PropertyChanged += (_, _) => Refresh();
        show.IsOn = false;
        Refresh();
        host.Closed += Closed;
        host.Show(sheet);
        return sheet;

        void Refresh()
        {
            save.IsEnabled = model.CanSave;
            password.IsEnabled = confirmation.IsEnabled = show.IsEnabled = !model.IsBusy;
            var tooShort = model.Password.Length > 0 &&
                BackupPasswordService.Validate(model.Password, model.Password) == PasswordResult.TooShort;
            if (minimumError != tooShort)
            {
                minimumColor?.Dispose();
                minimumColor = minimum.Bind(TextBlock.ForegroundProperty,
                    minimum.GetResourceObservable(tooShort ? "State.Error" : "Text.Secondary"));
                minimumError = tooShort;
            }
            mismatch.IsVisible = model.Confirmation.Length > 0 && model.Validation == PasswordResult.Mismatch;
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
