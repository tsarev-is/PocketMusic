using Avalonia.Controls.Primitives;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem.Controls;

namespace PocketMusic.Library;

/// <summary>
/// The letters at the edge of a list. They are always there, in a strip of their own: the rows never move under a finger, and a touch on
/// the button of a row never hits a letter.
/// </summary>
internal sealed class AlphabetScrubber : Grid
{
    private const double RailWidth = 32;
    private readonly Border bubble;
    private readonly TextBlock letter = Ui.Text("", "Display");
    private readonly UniformGrid rail = new() { Columns = 1, Background = Avalonia.Media.Brushes.Transparent };
    private readonly TextBlock sample = Ui.Text("М", "Caption");
    private readonly string[] keys;
    private bool held;
    private int index = -1;

    public AlphabetScrubber(Control list, IReadOnlyDictionary<string, int> buckets, Action<int> jump, IHaptics? feedback)
    {
        ColumnDefinitions = [new(64, GridUnitType.Pixel), new(RailWidth, GridUnitType.Pixel)];
        MinHeight = 64;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Center;
        keys = buckets.Keys.ToArray();
        bubble = new Border { Width = 64, Height = 64, CornerRadius = new(32), Child = letter, IsVisible = false, IsHitTestVisible = false };
        bubble.Role(Border.BackgroundProperty, "Surface2");
        letter.HorizontalAlignment = HorizontalAlignment.Center;
        letter.VerticalAlignment = VerticalAlignment.Center;
        var overlay = new Canvas { IsHitTestVisible = false, Children = { bubble } };
        this.Place(overlay, 0);
        sample.IsVisible = false;
        this.Place(sample, 0);
        this.Place(rail, 1);
        // The finger moves along the edge, so the way back of the system, a swipe across it, does not take the touch.
        list.Margin = new(0, 0, RailWidth, 0);
        void Move(double y)
        {
            // Interpolate between the buckets at the two nearest label centers.
            var count = rail.Children.Count;
            var position = Math.Clamp(y / Math.Max(1, rail.Bounds.Height), 0, 1);
            var row = Math.Clamp(position * count - .5, 0, count - 1);
            var start = (int)row;
            var first = Bucket(start, count);
            var last = Bucket(Math.Min(start + 1, count - 1), count);
            var i = count == 1 ? (int)Math.Round(position * (keys.Length - 1)) : first + (int)Math.Round((row - start) * (last - first));
            var top = y - bubble.Height / 2;
            if (Parent is Control viewport && rail.TranslatePoint(default, viewport) is { } origin)
                top = Math.Clamp(top, -origin.Y, Math.Max(0, viewport.Bounds.Height - bubble.Height) - origin.Y);
            Canvas.SetTop(bubble, top);
            if (i == index) return;
            index = i; letter.Text = keys[i]; feedback?.Perform(Haptic.Tick); jump(buckets[keys[i]]);
        }
        rail.PointerPressed += (_, e) => { held = true; e.Pointer.Capture(rail); bubble.IsVisible = true; Move(e.GetPosition(rail).Y); e.Handled = true; };
        rail.PointerMoved += (_, e) => { if (held) Move(e.GetPosition(rail).Y); };
        rail.PointerReleased += (_, e) => e.Pointer.Capture(null);
        rail.PointerCaptureLost += (_, _) => { held = false; index = -1; bubble.IsVisible = false; };
    }

    private int Bucket(int row, int count) => count == 1 ? (int)Math.Round((keys.Length - 1) * .5) : row * (keys.Length - 1) / (count - 1);

    protected override Size MeasureOverride(Size availableSize)
    {
        var lineHeight = Math.Max(16, sample.FontSize * 1.5);
        var count = double.IsFinite(availableSize.Height)
            ? Math.Clamp((int)(availableSize.Height / lineHeight), 1, keys.Length)
            : keys.Length;
        if (count != rail.Children.Count)
        {
            rail.Children.Clear();
            rail.Rows = count;
            for (int i = 0; i < count; i++)
            {
                var key = keys[Bucket(i, count)];
                var label = Ui.Text(key, "Caption");
                label.HorizontalAlignment = HorizontalAlignment.Center;
                label.VerticalAlignment = VerticalAlignment.Center;
                label.Role(TextBlock.ForegroundProperty, "Text.Secondary");
                rail.Children.Add(label);
            }
        }
        rail.Height = Math.Max(64, count * lineHeight);
        return base.MeasureOverride(availableSize);
    }
}
