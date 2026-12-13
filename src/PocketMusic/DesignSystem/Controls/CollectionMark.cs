using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

internal sealed class CollectionMark : Border
{
    internal static string AccessibleName => Strings.Controls_InCollection;
    private const int Size = 20;
    private readonly PmIcon _icon = new() { Text = Icons.DownloadDone, FontSize = Size };

    internal CollectionMark()
    {
        Width = Height = Size;
        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        _icon.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        Child = _icon;
    }

    internal bool IsMarked
    {
        get => _icon.IsVisible;
        set => _icon.IsVisible = value;
    }
}
