using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Holds a text with the room of the longest texts it can show, measured in its own font: a line that changes its text, or rows that
/// change places, keep their height. Nothing of the reserved texts is drawn or read out.
/// </summary>
public sealed class TextRoom : Decorator
{
    private static readonly AvaloniaProperty[] Font =
    [
        TextBlock.FontSizeProperty, TextBlock.FontFamilyProperty, TextBlock.FontWeightProperty, TextBlock.FontStyleProperty,
        TextBlock.FontStretchProperty, TextBlock.LineHeightProperty, TextBlock.LetterSpacingProperty, TextBlock.TextWrappingProperty,
        MarginProperty,
    ];

    private readonly TextBlock _text;
    private IReadOnlyList<string> _reserves;

    /// <summary>
    /// Creates the room around a text.
    /// </summary>
    /// <param name="text">
    /// The text shown.
    /// </param>
    /// <param name="reserves">
    /// The texts whose room is kept.
    /// </param>
    public TextRoom(TextBlock text, IReadOnlyList<string> reserves)
    {
        _text = text;
        _reserves = reserves;
        Child = text;
        text.PropertyChanged += (_, e) =>
        {
            if (Array.IndexOf(Font, e.Property) >= 0)
            {
                InvalidateMeasure();
            }
        };
    }

    /// <summary>
    /// The texts whose room is kept.
    /// </summary>
    public IReadOnlyList<string> Reserves
    {
        get => _reserves;
        set
        {
            _reserves = value;
            InvalidateMeasure();
        }
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        var margin = _text.Margin;
        var width = double.IsInfinity(availableSize.Width) ? double.PositiveInfinity : Math.Max(0, availableSize.Width - margin.Left - margin.Right);
        var typeface = new Typeface(_text.FontFamily, _text.FontStyle, _text.FontWeight, _text.FontStretch);
        var height = size.Height;
        foreach (var reserve in _reserves)
        {
            using var layout = new TextLayout(reserve, typeface, _text.FontSize, null, _text.TextAlignment, _text.TextWrapping, maxWidth: width,
                lineHeight: _text.LineHeight, letterSpacing: _text.LetterSpacing);
            height = Math.Max(height, layout.Height + margin.Top + margin.Bottom);
        }

        return new Size(size.Width, height);
    }
}
