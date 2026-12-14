using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;

namespace PocketMusic.DesignSystem.Controls;

internal static class FormField
{
    // A field may appear after the page loads, for example after consent or when sign-in becomes available.
    internal static void FocusOnOpen(this TextBox field, Control? section = null, Func<bool>? when = null)
    {
        field.Loaded += (_, _) => Focus();
        (section ?? field).PropertyChanged += (_, change) =>
        {
            if (change.Property == Control.IsVisibleProperty) Focus();
        };

        void Focus()
        {
            if (when?.Invoke() != false && field.IsLoaded && field.IsEffectivelyVisible && field.IsEffectivelyEnabled)
                field.Focus();
        }
    }

    internal static void SubmitWith(this TextBox field, Button button, Action? invalid = null) =>
        field.OnSubmit(() =>
        {
            if (!button.IsEffectivelyVisible) return;
            if (!button.IsEffectivelyEnabled)
            {
                invalid?.Invoke();
                return;
            }

            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });

    internal static void OnSubmit(this TextBox field, Action submit)
    {
        if (!field.AcceptsReturn)
            TextInputOptions.SetReturnKeyType(field, TextInputReturnKeyType.Done);
        field.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            // Keep Enter for a new paragraph in a description. A physical keyboard can finish with Ctrl+Enter.
            if (e.Key != Key.Enter || field.AcceptsReturn && !e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
            e.Handled = true;
            submit();
        }, RoutingStrategies.Tunnel);
    }

    internal static void Error(this TextBox field, string? message)
    {
        field.Classes.Set("error", !string.IsNullOrEmpty(message));
        AutomationProperties.SetHelpText(field, message);
    }

    internal static TextBlock RequiredName(this TextBox field, Button save, string message, Action? checkOtherFields = null)
    {
        var hint = Ui.Paragraph(message, "Caption");
        hint.Role(TextBlock.ForegroundProperty, "State.Error");
        hint.IsVisible = false;
        AutomationProperties.SetLiveSetting(hint, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(field, field.PlaceholderText);
        field.SubmitWith(save, () =>
        {
            if (!string.IsNullOrWhiteSpace(field.Text))
            {
                checkOtherFields?.Invoke();
                return;
            }
            hint.IsVisible = true;
            field.Error(message);
        });
        field.TextChanging += (_, _) =>
        {
            if (!hint.IsVisible) return;
            hint.IsVisible = false;
            field.Error(null);
        };
        return hint;
    }
}
