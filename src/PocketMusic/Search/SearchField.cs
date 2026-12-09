using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using PocketMusic.DesignSystem.Controls;

namespace PocketMusic.Search;

/// <summary>
/// The query field: 48 dp high, <c>Surface2</c>, a magnifier on the left, «очистить» while there is text and
/// a microphone while the field is empty.
/// </summary>
public sealed class SearchField : Border
{
    private readonly TextBox _box = new()
    {
        Name = "SearchQuery",
        BorderThickness = new Thickness(0),
        Background = Brushes.Transparent,
        VerticalContentAlignment = VerticalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        AcceptsReturn = false,
    };

    private readonly Button _clear;
    private readonly Button _voice;

    /// <summary>
    /// Creates the field.
    /// </summary>
    /// <param name="clear">
    /// Called by the «очистить» button.
    /// </param>
    /// <param name="voice">
    /// Called by the microphone button.
    /// </param>
    public SearchField(Action clear, Action voice)
    {
        Name = "SearchField";
        Height = 48;
        MinHeight = 48;
        CornerRadius = new CornerRadius(24);
        Margin = new Thickness(16, 0);
        this.Role(BackgroundProperty, "Surface2");
        BorderThickness = new Thickness(2);
        BorderBrush = Brushes.Transparent;
        BareBox(_box);

        // The pill alone shows focus, with the outline of the design system; the box inside has no border and no background.
        _box.GotFocus += (_, _) => this.Role(BorderBrushProperty, "Accent");
        _box.LostFocus += (_, _) => BorderBrush = Brushes.Transparent;
        _box.PlaceholderText = SearchTexts.Placeholder;
        AutomationProperties.SetName(_box, SearchTexts.FieldName);
        _box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Submitted?.Invoke();
            }
        };
        _box.TextChanged += (_, _) =>
        {
            Update();
            if (!_silent)
            {
                TextEdited?.Invoke(_box.Text ?? "");
            }
        };
        _clear = Ui.IconButton(Icons.Close, SearchTexts.Clear, clear);
        _clear.Name = "SearchClear";
        _voice = Ui.IconButton(Icons.Mic, SearchTexts.Voice, voice);
        _voice.Name = "SearchVoice";
        var magnifier = new PmIcon { Text = Icons.Search, Margin = new Thickness(16, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        var row = new Grid { ColumnDefinitions = new("Auto,*,Auto") };
        row.Place(magnifier, 0);
        row.Place(_box, 1);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Children = { _clear, _voice } };
        row.Place(actions, 2);
        Child = row;
        Update();
    }

    // The Fluent template draws a border and a background in every state (rest, pointer over, focus); these resources are theirs.
    private static void BareBox(TextBox box)
    {
        foreach (var key in new[]
        {
            "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused", "TextControlBackgroundDisabled",
            "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused", "TextControlBorderBrushDisabled",
        })
        {
            box.Resources[key] = Brushes.Transparent;
        }

        box.Resources["TextControlBorderThemeThickness"] = new Thickness(0);
        box.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
    }

    /// <summary>
    /// Raised when the owner edits the text (not when the program sets it).
    /// </summary>
    public event Action<string>? TextEdited;

    /// <summary>
    /// Raised by «Найти» on the keyboard.
    /// </summary>
    public event Action? Submitted;

    /// <summary>
    /// <see langword="true"/> when the microphone may be shown.
    /// </summary>
    public bool CanListen
    {
        get => _canListen;
        set
        {
            _canListen = value;
            Update();
        }
    }

    private bool _canListen;

    /// <summary>
    /// The text box.
    /// </summary>
    public TextBox Box => _box;

    /// <summary>
    /// Sets the text from the program without raising <see cref="TextEdited"/>.
    /// </summary>
    /// <param name="text">
    /// The text.
    /// </param>
    public void SetText(string text)
    {
        if ((_box.Text ?? "") == text)
        {
            return;
        }

        _silent = true;
        _box.Text = text;
        _silent = false;
        Update();
    }

    /// <summary>
    /// Shows «Слушаю…» in the empty field.
    /// </summary>
    /// <param name="listening">
    /// <see langword="true"/> while the phone listens.
    /// </param>
    public void SetListening(bool listening)
    {
        _box.PlaceholderText = listening ? SearchTexts.Listening : SearchTexts.Placeholder;
        Update();
    }

    /// <summary>
    /// Takes the focus (the keyboard rises) and optionally selects the text.
    /// </summary>
    /// <param name="selectAll">
    /// <see langword="true"/> to select the query.
    /// </param>
    public void Focus(bool selectAll)
    {
        // The box may hold the focus already (the activity gives it back after a system dialog) with the keyboard hidden; the keyboard
        // rises when the box gains the focus, so it is taken away and given again.
        if (_box.IsFocused)
        {
            Focusable = true;
            base.Focus();
            Focusable = false;
        }

        _box.Focus();
        if (selectAll)
        {
            _box.SelectAll();
        }
    }

    private bool _silent;

    private void Update()
    {
        var hasText = !string.IsNullOrEmpty(_box.Text);
        _clear.IsVisible = hasText;
        _voice.IsVisible = !hasText && CanListen;
    }
}
