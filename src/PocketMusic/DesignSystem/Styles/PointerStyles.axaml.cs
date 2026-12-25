using Avalonia.Markup.Xaml;

namespace PocketMusic.DesignSystem.Styles;

/// <summary>
/// How buttons answer a mouse that rests on them. The phone does without it.
/// </summary>
public sealed partial class PointerStyles : Avalonia.Styling.Styles
{
    /// <summary>
    /// Creates the styles.
    /// </summary>
    public PointerStyles() => AvaloniaXamlLoader.Load(this);
}
