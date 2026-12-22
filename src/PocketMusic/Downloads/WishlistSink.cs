using PocketMusic.Core.Acquisition;

namespace PocketMusic.Downloads;

/// <summary>
/// Puts a download that the owner could not or would not finish into the wishlist («В список желаний» of a row of «Загрузки»).
/// </summary>
/// <param name="store">
/// The wishlist.
/// </param>
/// <param name="time">
/// The clock.
/// </param>
public sealed class WishlistSink(WishlistStore store, TimeProvider time) : IWishlistSink
{
    /// <inheritdoc />
    public async Task AddAsync(DownloadJob job)
    {
        var source = job.Source ?? "YouTubeMusic";
        var id = job.SourceId ?? job.Url ?? job.Title;
        await store.AddAsync(new WishlistItem(0, source, id, job.Url, job.Title, job.Artist, job.Album, job.ExpectedDurationMs, time.GetUtcNow()))
            .ConfigureAwait(false);
    }
}
