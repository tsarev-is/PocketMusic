namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// A shared press surface for a media card, with optional surface styling.
/// </summary>
public class MediaCard : ItemSurface
{
    /// <summary>
    /// Creates a card and supplies the name spoken for its primary action.
    /// </summary>
    protected internal MediaCard(string title, bool useSurface = true) : base(title)
    {
        Classes.Add("card");
        if (useSurface) this.Role(BackgroundProperty, "Surface.Card");
    }
}
