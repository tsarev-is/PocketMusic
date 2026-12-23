using Avalonia.Controls;
using Avalonia.VisualTree;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Texts;

namespace PocketMusic.Recommendations;

/// <summary>
/// «⋮» of a page of an artist from the network: «Исключить исполнителя», so that what the app finds by itself does not offer the artist any
/// more, or «Вернуть исполнителя» for an excluded one.
/// </summary>
internal static class ArtistNeverMenu
{
    // The surface of the reactions given on the page of an artist.
    private const string Surface = "artist_page";

    /// <summary>
    /// Opens the menu.
    /// </summary>
    /// <param name="page">
    /// The page, inside the sheets of the shell.
    /// </param>
    /// <param name="name">
    /// The name of the artist on the page.
    /// </param>
    /// <param name="mbid">
    /// The identifier of the artist, when the page knows it.
    /// </param>
    /// <param name="localId">
    /// The artist of the library the page stands for, when it is known.
    /// </param>
    /// <param name="recommendations">
    /// The reactions.
    /// </param>
    /// <param name="messages">
    /// The snackbar.
    /// </param>
    /// <param name="placeholder">
    /// The picture of the menu.
    /// </param>
    /// <returns>
    /// A task that completes when the menu is shown.
    /// </returns>
    internal static async Task ShowAsync(Control page, string name, string? mbid, long? localId, RecommendationActions recommendations,
        SnackbarQueue messages, PlaceholderArt? placeholder)
    {
        if (name.Length == 0 || page.FindAncestorOfType<SheetHost>() is not { } host)
            return;

        var excluded = await recommendations.Reactions.ArtistNeverAsync(name, mbid, localId);
        if (!page.IsAttachedToVisualTree())
            return;

        MenuAction action = excluded is { } never
            ? new(RecommendationTexts.ReturnArtist, Icons.Undo, () =>
            {
                recommendations.Run(() => recommendations.AllowArtistAsync(never));
                return null;
            })
            : new(RecommendationTexts.ExcludeArtist, Icons.Block, () =>
            {
                recommendations.Run(() => recommendations.NeverArtistAsync(name, mbid, localId, Surface));
                return null;
            });
        host.Show(ActionMenu.Create(name, excluded is null ? "" : RecommendationTexts.ArtistExcluded, null, [[action]], host, messages, placeholder));
    }
}
