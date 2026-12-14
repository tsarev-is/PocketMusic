using Avalonia.Media;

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

    /// <summary>
    /// Draws the card once into a picture of its own: a page of many cards then moves as a few pictures. A card is a rounded cover under
    /// gradients and texts, and all of it would be drawn again in every frame of a fling.
    /// </summary>
    internal void KeepPicture() => CacheMode = new BitmapCache();
}
