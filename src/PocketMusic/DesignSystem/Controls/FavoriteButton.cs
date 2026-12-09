using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Rendering.Composition;
using PocketMusic.Core.Platform;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Toggles the favorite state and announces the resulting action.
/// </summary>
public sealed class FavoriteButton : Button
{
    private readonly PmIcon heart = new() { Text = Icons.Favorite };
    protected override Type StyleKeyOverride => typeof(Button);

    /// <summary>
    /// Gets or sets whether the track belongs to the favorites collection.
    /// </summary>
    public bool IsFavorite
    {
        get => heart.IsFilled;
        set
        {
            heart.IsFilled = value;
            heart.Role(TextBlock.ForegroundProperty, value ? "Accent" : "Text.Primary");
            AutomationProperties.SetName(this, value ? Strings.FavoriteRemove : Strings.FavoriteAdd);
        }
    }

    /// <summary>
    /// Creates an initially unselected favorite toggle.
    /// </summary>
    public FavoriteButton()
    {
        Classes.Add("icon"); Content = heart; IsFavorite = false;
        Click += (_, _) =>
        {
            IsFavorite = !IsFavorite;
            Ui.Service<IHaptics>()?.Perform(Haptic.Confirm);
            if (!Ui.Animations || ElementComposition.GetElementVisual(heart) is not { } visual) return;
            visual.CenterPoint = new((float)heart.Bounds.Width / 2, (float)heart.Bounds.Height / 2, 0);
            Motion.Motion.AnimateVector(heart, "Scale", Motion.Motion.Favorite, new(1, 1, 1), new(1, 1, 1), middle: new(1.25, 1.25, 1));
        };
    }
}
