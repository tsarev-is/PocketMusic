using Avalonia.Controls.Primitives;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem.Controls;

namespace PocketMusic.Library;

internal sealed class AlphabetScrubber : Grid
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private readonly Border bubble;
    private readonly TextBlock letter = Ui.Text("", "Display");
    private readonly UniformGrid rail = new() { Columns = 1, Background = Avalonia.Media.Brushes.Transparent };
    private readonly TextBlock sample = Ui.Text("М", "Caption");
    private readonly string[] keys;
    private bool held;
    private int index = -1;

    public AlphabetScrubber(Control list, IReadOnlyDictionary<string, int> buckets, Action<int> jump, IHaptics? feedback, ISystemGestureInsets? insets)
    {
        ColumnDefinitions = new("64,48");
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
        void Insets(object? sender, EventArgs args)
        {
            // Reserve the touch area for the lifetime of the rail, including while its letters fade out.
            var right = insets?.Current.Right ?? 0;
            Margin = new(0, 0, right, 0);
            list.Margin = new(0, 0, right + ColumnDefinitions[1].Width.Value, 0);
        }
        AttachedToVisualTree += (_, _) => { Insets(null, EventArgs.Empty); if (insets != null) insets.Changed += Insets; Reveal(); };
        DetachedFromVisualTree += (_, _) => { timer.Stop(); if (insets != null) insets.Changed -= Insets; };
        timer.Tick += (_, _) => { timer.Stop(); if (!held) IsVisible = false; };
        void Move(double y)
        {
            var i = Math.Clamp((int)(y / Math.Max(1, rail.Bounds.Height) * keys.Length), 0, keys.Length - 1);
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
        rail.PointerCaptureLost += (_, _) => { held = false; index = -1; bubble.IsVisible = false; Reveal(); };
    }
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
                var key = keys[i * (keys.Length - 1) / Math.Max(1, count - 1)];
                var label = Ui.Text(key, "Caption");
                label.HorizontalAlignment = HorizontalAlignment.Center;
                label.VerticalAlignment = VerticalAlignment.Center;
                rail.Children.Add(label);
            }
        }
        rail.Height = Math.Max(64, count * lineHeight);
        return base.MeasureOverride(availableSize);
    }

    public void Reveal() { IsVisible = true; timer.Stop(); timer.Start(); }
}
