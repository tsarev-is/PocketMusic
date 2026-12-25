using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Podcasts;

/// <summary>
/// Keeps the covers of the podcasts beside their downloads.
/// </summary>
internal sealed class PodcastCovers(PodcastStore store, HttpClient client, ILogger logger)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    internal bool IsNeeded(Podcast? old, long show, Uri image) =>
        old?.LoadedImage != image.AbsoluteUri || !File.Exists(store.Cover(show));

    internal async Task LoadAsync(long id, Uri image, OutboundIntent cover, CancellationToken token)
    {
        // The client waits without an end, and every refresh waits for this one.
        using var timeout = new CancellationTokenSource(Patience, store.Clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        token = stop.Token;
        try
        {
            using var request = PodcastHttp.Request(cover);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return;
            var bytes = await PodcastHttp.BytesAsync(response.Content, 4 * 1024 * 1024, token).ConfigureAwait(false);
            // The sign-in page of a public network, an error of the server and a damaged picture can come with success and the type of a picture
            // too: kept as the cover, they would never be asked again.
            if (CoverImageFacts.Read(bytes, 1, requireSquare: false) is null)
                return;
            var path = store.Cover(id);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                await File.WriteAllBytesAsync(temp, bytes, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                File.Move(temp, path, true);
                await store.CoverLoadedAsync(id, image).ConfigureAwait(false);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogInformation("Podcast artwork unavailable ({Type}).", ex.GetType().Name);
        }
    }
}
