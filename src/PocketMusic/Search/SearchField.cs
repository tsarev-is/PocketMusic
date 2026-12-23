using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Layout;
using Avalonia.Media;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.Search;

/// <summary>
/// The query field: at least 48 dp high, <c>Surface2</c>, a magnifier on the left, «очистить» while there is text and
/// a microphone while the field is empty.
/// </summary>
public sealed class SearchField : Border
{
    private readonly TextBox _box = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        AcceptsReturn = false,
    };

    private readonly Button _clear;
    private readonly Button? _voice;
    private string? _placeholder;
    private bool _listening;
    private bool _online;
    private readonly TextBlock _hint = Ui.Text("");

    /// <summary>
    /// Creates the field.
    /// </summary>
    /// <param name="clear">
    /// Called by the «очистить» button.
    /// </param>
    /// <param name="voice">
    /// Called by the microphone button.
    /// </param>
    public SearchField(Action clear, Action voice) : this("SearchQuery", null, clear, voice)
    {
    }

    internal SearchField(string name, string placeholder) : this(name, placeholder, null, null)
    {
    }

    private SearchField(string name, string? placeholder, Action? clear, Action? voice)
    {
        _placeholder = placeholder;
        _box.Name = name;
        TextInputOptions.SetReturnKeyType(_box, TextInputReturnKeyType.Search);
        Name = "SearchField";
        MinHeight = 48;
        CornerRadius = new CornerRadius(24);
        Margin = new Thickness(16, 0);
        BorderThickness = new Thickness(1);
        BorderBrush = Brushes.Transparent;

        // The pill alone shows focus, with the outline of the design system; the box inside has no border and no background.
        _box.GotFocus += (_, _) => this.Role(BorderBrushProperty, "Accent");
        _box.LostFocus += (_, _) => BorderBrush = Brushes.Transparent;
        _box.Classes.Add("search-query");
        _hint.Name = "SearchPlaceholder";
        _hint.IsHitTestVisible = false;
        _hint.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        _hint.Bind(MarginProperty, _box.GetObservable(TextBox.PaddingProperty));
        _hint.Bind(TextBlock.TextProperty, _box.GetObservable(TextBox.PlaceholderTextProperty));
        AutomationProperties.SetAccessibilityView(_hint, AccessibilityView.Raw);
        _box.SizeChanged += (_, _) => UpdatePlaceholder();
        _box.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBox.FontSizeProperty)
                UpdatePlaceholder();
        };
        UpdatePlaceholder();
        AutomationProperties.SetName(_box, placeholder ?? SearchTexts.FieldName);
        _box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Submitted?.Invoke();
            }
        };
        // The paste is done here, not by the box: the box reads the clipboard after the event, so a change of the text between the
        // two could be taken for the paste. The text is inserted, and reported as pasted, in one step.
        if (placeholder is null)
            _box.PastingFromClipboard += (_, e) =>
            {
                e.Handled = true;
                _ = PasteAsync();
            };
        _box.TextChanged += (_, _) =>
        {
            Update();
            if (_silent)
            {
                return;
            }

            TextEdited?.Invoke(_box.Text ?? "");
        };
        _clear = Ui.IconButton(Icons.Close, SearchTexts.Clear, clear ?? (() => { _box.Clear(); _box.Focus(); }));
        _clear.Name = "SearchClear";
        var actions = new StackPanel { MinWidth = 16, Orientation = Orientation.Horizontal, Children = { _clear } };
        if (voice is not null)
        {
            _voice = Ui.IconButton(Icons.Mic, SearchTexts.Voice, voice);
            _voice.Name = "SearchVoice";
            actions.Children.Add(_voice);
        }
        var magnifier = new PmIcon { Text = Icons.Search, Margin = new Thickness(16, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        // The outline sits inside the 48 dp target.
        var row = new Grid { ColumnDefinitions = new("Auto,*,Auto"), Margin = new Thickness(-1) };
        row.Place(magnifier, 0);
        // The text box scrolls its contents horizontally. Keep the visual hint constrained by the input column.
        row.Place(new Grid { Children = { _box, _hint } }, 1);
        row.Place(actions, 2);
        Child = row;
        Update();
    }

    /// <summary>
    /// Raised when the owner edits the text (not when the program sets it).
    /// </summary>
    public event Action<string>? TextEdited;

    /// <summary>
    /// Raised when the owner pastes text (the new text of the field).
    /// </summary>
    public event Action<string>? TextPasted;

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
    /// Reads the text of the clipboard; the clipboard of the window when it is not set (a test sets it).
    /// </summary>
    internal Func<Task<string?>>? ClipboardReader { get; set; }

    /// <summary>
    /// Inserts the clipboard text at the caret, replacing the selection, and reports it as pasted. Resolves when the text is in.
    /// </summary>
    /// <returns>
    /// A task that completes when the text was inserted or the clipboard was empty.
    /// </returns>
    internal async Task PasteAsync()
    {
        string? clip;
        try
        {
            clip = ClipboardReader is { } reader ? await reader() : await ReadWindowClipboardAsync();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return;
        }

        if (string.IsNullOrEmpty(clip))
        {
            return;
        }

        // One line, like the box that does not accept returns.
        clip = clip.ReplaceLineEndings(" ");
        var text = _box.Text ?? "";
        var start = Math.Clamp(Math.Min(_box.SelectionStart, _box.SelectionEnd), 0, text.Length);
        var end = Math.Clamp(Math.Max(_box.SelectionStart, _box.SelectionEnd), start, text.Length);
        var updated = text[..start] + clip + text[end..];
        _silent = true;
        _box.Text = updated;
        _box.CaretIndex = start + clip.Length;
        _silent = false;
        Update();
        TextPasted?.Invoke(updated);
    }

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
    /// Says where the field searches: the placeholder and the accessible name follow the mode.
    /// </summary>
    /// <param name="online">
    /// <see langword="true"/> for the mode «Найти и скачать».
    /// </param>
    public void SetMode(bool online)
    {
        _online = online;
        AutomationProperties.SetName(_box, online ? OnlineSearchTexts.FieldName : SearchTexts.FieldName);
        UpdatePlaceholder();
    }

    /// <summary>
    /// Shows «Слушаю...» in the empty field.
    /// </summary>
    /// <param name="listening">
    /// <see langword="true"/> while the phone listens.
    /// </param>
    public void SetListening(bool listening)
    {
        _listening = listening;
        UpdatePlaceholder();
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

    private async Task<string?> ReadWindowClipboardAsync()
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } board || await board.TryGetDataAsync() is not { } data)
        {
            return null;
        }

        using (data)
        {
            return await data.TryGetTextAsync();
        }
    }

    /// <summary>
    /// Changes what the field asks for.
    /// </summary>
    /// <param name="text">
    /// The text, also the spoken name of the field.
    /// </param>
    internal void SetPlaceholder(string text)
    {
        _placeholder = text;
        UpdatePlaceholder();
        AutomationProperties.SetName(_box, text);
    }

    private void UpdatePlaceholder()
    {
        if (_placeholder is not null)
        {
            _box.PlaceholderText = _placeholder;
            return;
        }
        var hint = _listening ? SearchTexts.Listening : _online ? OnlineSearchTexts.Placeholder : SearchTexts.Placeholder;
        var width = Math.Max(0, _box.Bounds.Width - _box.Padding.Left - _box.Padding.Right);
        if (!_listening && !_online && CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == UiLanguage.Russian && width > 0)
        {
            var text = new FormattedText(hint, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface(_box.FontFamily, _box.FontStyle, _box.FontWeight, _box.FontStretch), _box.FontSize, Brushes.Transparent);
            if (text.Width > width)
                hint = Strings.Search_ShortPlaceholder;
        }
        _box.PlaceholderText = hint;
    }

    private bool _silent;

    private void Update()
    {
        var hasText = !string.IsNullOrEmpty(_box.Text);
        _hint.IsVisible = !hasText;
        _clear.IsVisible = hasText;
        if (_voice is not null) _voice.IsVisible = !hasText && CanListen;
    }
}
