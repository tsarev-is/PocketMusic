using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem;

namespace PocketMusic.Player;

/// <summary>
/// Follows the current playback cover, or the placeholder picture of an album without one, for the application accent.
/// </summary>
internal static class PlaybackArtworkAccent
{
    internal static void Observe(PlaybackSession session, ThemeService.AccentScope accent, IArtworkPalette palette,
        Func<string, Stream> openCover, ILogger logger)
    {
        session.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(PlaybackSession.Cover))
                _ = RefreshAsync();
        };
        _ = RefreshAsync();

        async Task RefreshAsync()
        {
            if (session.Cover is not null && session.CoverPlaceholder is { } placeholder)
            {
                // A track without a cover takes the accent from the placeholder picture of its album.
                accent.Set(ArtworkPlaceholders.Palette(placeholder));
                return;
            }

            if (session.Cover is null || session.Current?.ArtworkHash is not { } artwork)
            {
                accent.Set(null);
                return;
            }

            try
            {
                await accent.LoadAsync(artwork, () => openCover(artwork), palette);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                logger.LogWarning(exception, "Could not apply the current playback artwork accent.");
            }
        }
    }
}
