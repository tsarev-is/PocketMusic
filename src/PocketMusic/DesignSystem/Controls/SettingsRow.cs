using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// A single accessible row with a label, optional description, and a trailing value or switch.
/// </summary>
public sealed class SettingsRow : Grid
{
    private static readonly StyledProperty<double> FontScaleProperty =
        AvaloniaProperty.Register<SettingsRow, double>("FontScale", 1);

    /// <summary>
    /// The space between the sides of a row and its content, inherited from the surface the rows stand on (see <see cref="SettingsCard"/>):
    /// the press fill reaches the sides, the texts do not.
    /// </summary>
    public static readonly AttachedProperty<double> InsetProperty =
        AvaloniaProperty.RegisterAttached<SettingsRow, Control, double>("Inset", inherits: true);

    // The glyph of the chevron has its own empty margin: the visible arrow ends where the switches end.
    private const double ChevronOverhang = 6;

    // In a card a value takes only the width it needs up to this one; the label and its description get the rest.
    private const double MaxCardValueWidth = 160;
    private const double MaxCountWidth = 84;

    /// <summary>
    /// Allows the displayed switch state to follow a view model binding.
    /// </summary>
    public static readonly DirectProperty<SettingsRow, bool> IsOnProperty =
        AvaloniaProperty.RegisterDirect<SettingsRow, bool>(nameof(IsOn), row => row.IsOn, (row, value) => row.IsOn = value);

    private readonly Grid _layout = new() { ColumnSpacing = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _labels = new() { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _label = MakeText("Body");
    private readonly TextBlock _description = MakeText("Subhead");
    private readonly TextBlock _value = MakeText("Body");
    private readonly Grid _valueSlot = new();
    private readonly SwitchMark _switch = new();
    private readonly Control _content;
    private readonly string? _kind;
    private readonly string? _onLabel;
    private readonly string? _offLabel;
    private readonly Control _trailing;
    private PmIcon? _chevron;
    private PmIcon? _icon;
    private IDisposable? _iconColor;
    private readonly Control? _picture;
    private string? _current;
    private string? _detail;
    private Control? _action;
    private TextBlock? _rowActionLabel;
    private Control? _placeholder;
    private Control? _preview;
    private int _reservedLines;
    private bool _placeValueBelowLabel;
    private StackPanel? _labelRoom;

    /// <summary>
    /// Creates an information, action, or switch row using the supplied labels.
    /// </summary>
    public SettingsRow(string label, string? kind = null, Action? activate = null,
        string? onLabel = null, string? offLabel = null)
    {
        _kind = kind;
        _onLabel = onLabel;
        _offLabel = offLabel;
        _label.Text = label;
        _description.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        _description.IsVisible = false;
        _value.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        _value.IsVisible = false;
        _labels.Children.Add(_label);
        _labels.Children.Add(_description);
        _layout.Children.Add(_labels);
        _valueSlot.Children.Add(_value);
        if (activate is not null && kind == Strings.SettingsChoice)
        {
            _value.Classes.Remove("TextBody");
            _value.Classes.Add("TextSubhead");
            AddChevron();
        }
        _trailing = onLabel is null ? _valueSlot : _switch;
        _layout.Children.Add(_trailing);
        if (activate is null)
        {
            _content = new RowInfo { Child = _layout, Padding = new Thickness(0, 8), MinHeight = 56 };
        }
        else
        {
            var button = new ItemSurface(label, activate)
            {
                Content = _layout, Padding = new Thickness(0, 8), MinHeight = 56,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            _content = button;
        }
        Children.Add(_content);
        ArrangeValue(1);
        UpdateName();
        this.Role(FontScaleProperty, "Font.Scale");
    }

    /// <summary>
    /// The row surface focused by accessibility or when a sheet closes.
    /// </summary>
    public Control FocusTarget => _content;

    /// <summary>
    /// The decorative glyph before the label, one of <see cref="Icons"/>.
    /// </summary>
    public string? Icon
    {
        get => _icon?.Text;
        set
        {
            if (Icon == value) return;
            if (_icon is null)
            {
                _icon = new PmIcon { VerticalAlignment = VerticalAlignment.Center };
                _iconColor = _icon.Bind(TextBlock.ForegroundProperty, _icon.GetResourceObservable("Text.Secondary"));
                _layout.Children.Add(_icon);
            }
            _icon.Text = value;
            _icon.IsVisible = value is not null;
            ArrangeValue(GetValue(FontScaleProperty));
        }
    }

    /// <summary>
    /// The colour of the icon, for a row that tells a state.
    /// </summary>
    internal string IconRole
    {
        set
        {
            if (_icon is null) return;
            _iconColor?.Dispose();
            _iconColor = _icon.Bind(TextBlock.ForegroundProperty, _icon.GetResourceObservable(value));
        }
    }

    /// <summary>
    /// A picture before the label, in place of the glyph.
    /// </summary>
    internal Control? Picture
    {
        get => _picture;
        init
        {
            if (value is null) return;
            _picture = value;
            value.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetAccessibilityView(value, AccessibilityView.Raw);
            _layout.Children.Add(value);
            ArrangeValue(GetValue(FontScaleProperty));
        }
    }

    /// <summary>
    /// Shows the arrow of a row that opens a page or a sheet.
    /// </summary>
    public bool OpensPage
    {
        get => _chevron is not null;
        init
        {
            if (!value || _chevron is not null) return;
            _value.Classes.Remove("TextBody");
            _value.Classes.Add("TextSubhead");
            AddChevron();
            ArrangeValue(GetValue(FontScaleProperty));
        }
    }

    /// <summary>
    /// Shows the label in the accent: the row does something at once instead of opening or switching.
    /// </summary>
    public bool IsAction
    {
        init
        {
            if (value) _label.Role(TextBlock.ForegroundProperty, "Accent");
        }
    }

    /// <summary>
    /// The label of the row, also the start of its accessible name.
    /// </summary>
    public string Label
    {
        get => _label.Text ?? "";
        set
        {
            _label.Text = value;
            UpdateName();
        }
    }

    /// <summary>
    /// The trailing value, also included in the accessible name.
    /// </summary>
    public string? Value
    {
        get => _current;
        set
        {
            if (_current == value) return;
            var hadValue = _value.IsVisible;
            _current = value;
            _value.Text = value;
            _value.IsVisible = !string.IsNullOrEmpty(value);
            if (hadValue != _value.IsVisible) ArrangeValue(GetValue(FontScaleProperty));
            UpdateName();
        }
    }

    /// <summary>
    /// Places a long value below its label at every font scale.
    /// </summary>
    public bool PlaceValueBelowLabel
    {
        get => _placeValueBelowLabel;
        set
        {
            if (_placeValueBelowLabel == value) return;
            _placeValueBelowLabel = value;
            _value.Classes.Set("TextBody", !value && _chevron is null);
            _value.Classes.Set("TextSubhead", value || _chevron is not null);
            ArrangeValue(GetValue(FontScaleProperty));
        }
    }

    /// <summary>
    /// Optional secondary text displayed inside the row.
    /// </summary>
    public string? Description
    {
        get => _detail;
        set
        {
            if (_detail == value) return;
            _detail = value;
            _description.Text = value;
            _description.IsVisible = !string.IsNullOrEmpty(value);
            UpdateName();
        }
    }

    /// <summary>
    /// The displayed state of a switch row.
    /// </summary>
    public bool IsOn
    {
        get => _switch.IsOn;
        set
        {
            var old = _switch.IsOn;
            _switch.IsOn = value;
            Value = value ? _onLabel : _offLabel;
            if (old != value) RaisePropertyChanged(IsOnProperty, old, value);
        }
    }

    /// <summary>
    /// Adds an independent action after the row in focus order.
    /// </summary>
    public void SetAction(Control action)
    {
        _action = action;
        if (_content is ItemSurface button && ReferenceEquals(button.Content, _layout))
        {
            button.Content = null;
            Children.Add(_layout);
        }
        action.HorizontalAlignment = HorizontalAlignment.Right;
        action.VerticalAlignment = VerticalAlignment.Center;
        Children.Add(action);
        ArrangeValue(GetValue(FontScaleProperty));
    }

    /// <summary>
    /// Labels the action of a pressable row within its shared press surface.
    /// </summary>
    public void SetRowActionLabel(string text)
    {
        if (_rowActionLabel?.Text == text) return;
        if (_rowActionLabel is null)
        {
            _content.Classes.Add("row-action");
            _rowActionLabel = MakeText("Subhead");
            _rowActionLabel.Classes.Add("row-action-label");
            _rowActionLabel.Role(TextBlock.ForegroundProperty, "Accent");
            _layout.Children.Add(_rowActionLabel);
        }
        _rowActionLabel.Text = text;
        ArrangeValue(GetValue(FontScaleProperty));
        UpdateName();
    }

    internal void SetPreview(Control preview)
    {
        _preview = preview;
        _layout.Children.Add(preview);
        ArrangeValue(GetValue(FontScaleProperty));
    }

    internal void OnHold(Action menu, TimeSpan? after = null)
    {
        if (_content is not ItemSurface button) return;
        button.HoldAfter = after;
        button.MenuRequested += menu;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FontScaleProperty) ArrangeValue(GetValue(FontScaleProperty));
        if (change.Property == InsetProperty) ArrangeValue(GetValue(FontScaleProperty));
    }

    /// <summary>
    /// Reserves room for the value and adds a loading placeholder.
    /// </summary>
    public void AddValuePlaceholder(Control placeholder, int reservedLines)
    {
        _placeholder = placeholder;
        _reservedLines = reservedLines;
        _valueSlot.Children.Add(placeholder);
        ArrangeValue(GetValue(FontScaleProperty));
    }

    /// <summary>
    /// Keeps the room of the longest texts the row can show. Rows given the same texts have one height whatever each shows, so that a
    /// list whose rows change places or texts (skeletons replaced by counts) does not move.
    /// </summary>
    /// <param name="labels">
    /// The labels the row can show.
    /// </param>
    /// <param name="descriptions">
    /// The second lines the row can show.
    /// </param>
    /// <param name="values">
    /// The values the row can show.
    /// </param>
    public void ReserveRoom(IReadOnlyList<string> labels, IReadOnlyList<string> descriptions, IReadOnlyList<string> values)
    {
        // Measure the longest labels alongside a full value column, even when a short count
        // leaves the visible labels more space. This keeps both lines together and centred.
        _labelRoom = new StackPanel
        {
            Spacing = _labels.Spacing,
            IsHitTestVisible = false,
            Children = { new TextRoom(MakeText("Body"), labels), new TextRoom(MakeText("Subhead"), descriptions) },
        };
        AutomationProperties.SetAccessibilityView(_labelRoom, AccessibilityView.Raw);
        _layout.Children.Add(_labelRoom);
        _valueSlot.Children.Remove(_value);
        _valueSlot.Children.Insert(0, new TextRoom(_value, values));
        ArrangeValue(GetValue(FontScaleProperty));
    }

    private void AddChevron()
    {
        _chevron = new PmIcon { Text = Icons.ChevronRight, FontSize = 24, VerticalAlignment = VerticalAlignment.Center };
        _chevron.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        AutomationProperties.SetAccessibilityView(_chevron, AccessibilityView.Raw);
        _layout.Children.Add(_chevron);
    }

    private void ArrangeInset()
    {
        var inset = GetValue(InsetProperty);
        var end = _chevron is null || inset == 0 ? inset : inset - ChevronOverhang;
        if (_preview is not null)
            _preview.Margin = new Thickness(0, 0, inset - end, 0);
        if (_content is RowInfo info)
            info.Padding = new Thickness(inset, 8, _action is null ? end : 0, 8);
        else if (_content is ItemSurface surface)
            surface.Padding = new Thickness(inset, 8, end, 8);

        // With an action of its own the texts stand beside the press surface and keep the same insets.
        _layout.Margin = _layout.Parent == this ? new Thickness(inset, 8, 0, 8) : default;
        if (_action is Button { Padding: var padding } button && inset > 0)
        {
            // The text of a button without a frame stands on the inset; a button with one ends there itself.
            var framed = button.Classes.Contains("secondary") || button.Classes.Contains("primary");
            _action.Margin = new Thickness(Math.Max(0, inset - padding.Left), 0, framed ? inset : Math.Max(0, inset - padding.Right), 0);
        }
    }

    private void ArrangeValue(double scale)
    {
        var stacked = (PlaceValueBelowLabel || scale >= 1.5) && _trailing == _valueSlot;
        var hasTrailingValue = _trailing == _valueSlot && (_valueSlot.Children.Count > 1 || _value.IsVisible);
        var first = _picture is not null || _icon is { IsVisible: true } ? 1 : 0;
        var inCard = GetValue(InsetProperty) > 0;
        var columns = hasTrailingValue && !inCard ? "3*,2*" : "*,Auto";
        var maxWidth = _labelRoom is null ? MaxCardValueWidth : MaxCountWidth;
        _valueSlot.MaxWidth = inCard && !stacked ? maxWidth : double.PositiveInfinity;
        _layout.ColumnDefinitions = new((first == 0 ? "" : "Auto,") + (stacked ? "*" : columns) + (_chevron is null ? "" : ",Auto"));
        var rows = stacked ? "Auto,Auto" : "Auto";
        if (_rowActionLabel is not null) rows += ",Auto";
        if (_preview is not null) rows += ",Auto";
        _layout.RowDefinitions = new(rows);
        if (_labelRoom is not null)
        {
            SetColumn(_labelRoom, first);
            SetColumnSpan(_labelRoom, stacked ? 1 : 2);
            _labelRoom.Margin = new Thickness(0, 0, stacked ? 0 : maxWidth + _layout.ColumnSpacing, 0);
        }
        if (_preview is not null)
        {
            SetRow(_preview, _layout.RowDefinitions.Count - 1);
            SetColumnSpan(_preview, _layout.ColumnDefinitions.Count);
        }
        SetColumn(_labels, first);
        if (_icon is not null)
            SetRowSpan(_icon, _layout.RowDefinitions.Count);
        if (_picture is not null)
            SetRowSpan(_picture, _layout.RowDefinitions.Count);
        if (_rowActionLabel is not null)
        {
            SetRow(_rowActionLabel, stacked ? 2 : 1);
            SetColumn(_rowActionLabel, first);
            SetColumnSpan(_rowActionLabel, _layout.ColumnDefinitions.Count - first);
        }
        if (_chevron is not null)
        {
            SetColumn(_chevron, first + (stacked ? 1 : 2));
            SetRowSpan(_chevron, stacked ? 2 : 1);
        }
        SetColumn(_trailing, first + (stacked ? 0 : 1));
        SetRow(_trailing, stacked ? 1 : 0);
        _trailing.HorizontalAlignment = _trailing == _switch ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        _value.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        if (_placeholder is not null)
        {
            _placeholder.HorizontalAlignment = _value.HorizontalAlignment;
            _valueSlot.MinHeight = 20 * scale * _reservedLines;
        }
        ArrangeInset();
        if (_action is null) return;
        var stackAction = scale >= 1.5;
        ColumnDefinitions = new(stackAction ? "*" : "*,Auto");
        RowDefinitions = new(stackAction ? "Auto,Auto" : "Auto");
        if (_content is ItemSurface)
        {
            SetColumnSpan(_content, stackAction ? 1 : 2);
            SetRowSpan(_content, stackAction ? 2 : 1);
        }
        SetColumn(_action, stackAction ? 0 : 1);
        SetRow(_action, stackAction ? 1 : 0);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new RowPeer(this);

    private void UpdateName() => AutomationProperties.SetName(_content,
        string.Join(", ", new[] { _label.Text, _kind, _current, _detail, _rowActionLabel?.Text }.Where(part => !string.IsNullOrEmpty(part))));

    private static TextBlock MakeText(string style)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        text.Classes.Add("Text" + style);
        return text;
    }

    /// <summary>
    /// The row reads as its surface and its own action: with an action the texts stand beside the surface, and are read in its name.
    /// </summary>
    private sealed class RowPeer(SettingsRow row) : ControlAutomationPeer(row)
    {
        protected override IReadOnlyList<AutomationPeer> GetChildrenCore() => row._action is null
            ? [CreatePeerForElement(row._content)]
            : [CreatePeerForElement(row._content), CreatePeerForElement(row._action)];
    }

    private sealed class SwitchMark : Border
    {
        private readonly Border _thumb = new() { Width = 18, Height = 18, CornerRadius = new(9) };
        private bool? _isOn;
        private IDisposable? _trackColor;
        private IDisposable? _thumbColor;

        internal SwitchMark()
        {
            Width = 40;
            Height = 24;
            CornerRadius = new(12);
            Padding = new Thickness(3);
            VerticalAlignment = VerticalAlignment.Center;
            Child = _thumb;
            IsOn = false;
        }

        internal bool IsOn
        {
            get => _isOn == true;
            set
            {
                if (_isOn == value) return;
                _isOn = value;
                _trackColor?.Dispose();
                _thumbColor?.Dispose();
                _trackColor = Bind(BackgroundProperty, this.GetResourceObservable(value ? "Accent" : "Surface3"));
                _thumbColor = _thumb.Bind(BackgroundProperty, _thumb.GetResourceObservable(value ? "Accent.Label" : "Text.Secondary"));
                _thumb.HorizontalAlignment = value ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            }
        }
    }
}
