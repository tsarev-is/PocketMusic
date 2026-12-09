using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem;

namespace PocketMusic.Player;

/// <summary>
/// Follows the current playback cover for the application accent.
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
