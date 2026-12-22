using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Shell;

namespace PocketMusic.Search;

/// <summary>
/// Owns a thumbnail while its row is attached. Search also limits reads to the area around the viewport.
/// </summary>
internal static class NetworkThumbnail
{
    internal static void Bind(Artwork target, IArtworkSource? source, OutboundIntent intent, string? url, double sizeDp,
        Func<CancellationToken>? lifetime = null)
    {
        if (source is null || url is null)
            return;

        Bind(target, sizeDp, (size, _, token) => DecodeAsync(source.LoadAsync(intent, url, size, token), size, token),
            image => target.Source = image, lifetime: lifetime);
    }

    // The cover of a track by its key, small, as in its row: also of a track from the network. The picture comes when it is read.
    internal static void Bind(Artwork target, Player.ITrackInfoSource? source, string? cover)
    {
        if (source is null || cover is null)
            return;

        Bind(target, target.Width, (_, _, _) => source.LoadCoverAsync(cover, ThumbnailSizes.Small), image => target.Source = image);
    }

    internal static async Task<Bitmap?> DecodeAsync(Task<byte[]?> request, int width, CancellationToken token, Func<byte[], byte[]>? prepare = null)
    {
        if (await request.ConfigureAwait(false) is not { } bytes)
            return null;

        return await Task.Run(() =>
        {
            try
            {
                using var stream = new MemoryStream(prepare is null ? bytes : prepare(bytes));
                return Bitmap.DecodeToWidth(stream, width);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or IOException)
            {
                // A broken thumbnail can still have a local album cover as a fallback.
                return null;
            }
        }, token).ConfigureAwait(false);
    }

    internal static void Bind(Control visual, double sizeDp, Func<int, bool, CancellationToken, Task<Bitmap?>> read, Action<Bitmap?> set,
        SearchViewModel? search = null, bool cancelOutsideViewport = false, Func<CancellationToken>? lifetime = null)
    {
        Bitmap? bitmap = null;
        CancellationTokenSource? loading = null;
        Rect? viewport = null;
        var retryAfterLoad = false;
        var builtForFilter = search?.Filter.Active == true;
        var loadingCacheOnly = false;

        async Task LoadAsync()
        {
            using var mine = lifetime is null ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(lifetime());
            loading = mine;
            loadingCacheOnly = builtForFilter || search?.Filter.Active == true;
            var scale = TopLevel.GetTopLevel(visual)?.RenderScaling ?? 1;
            try
            {
                if (await read((int)Math.Ceiling(sizeDp * scale), loadingCacheOnly, mine.Token) is not { } image)
                    return;
                // A decode may finish after a detach and even after the next attach.
                if (loading != mine || mine.IsCancellationRequested)
                {
                    image.Dispose();
                    return;
                }
                bitmap = image;
                set(image);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Ui.Service<ILoggerFactory>()?.CreateLogger(typeof(NetworkThumbnail)).LogDebug("Thumbnail unavailable ({Error}).", ex.GetType().Name);
            }
            finally
            {
                if (loading == mine)
                {
                    loading = null;
                    if (retryAfterLoad)
                    {
                        retryAfterLoad = false;
                        TryLoad();
                    }
                }
            }
        }

        void TryLoad(bool reconnected = false)
        {
            if (bitmap is not null || !visual.IsAttachedToVisualTree())
                return;
            if (search is not null && (!visual.IsEffectivelyVisible || viewport is not { } current ||
                !InArtworkViewport(current, visual.Bounds.Size, search.HasRestoredResults)))
                return;

            if (loading is null)
                _ = LoadAsync();
            else if (reconnected || loading.IsCancellationRequested)
                retryAfterLoad = true;
        }

        if (search is not null)
        {
            void OnNetworkRestored()
            {
                if (!builtForFilter && !search.Filter.Active && search.HasRestoredResults)
                    TryLoad(reconnected: true);
            }

            ViewLifetime.While(visual, () => search.ArtworkNetworkRestored += OnNetworkRestored,
                () => search.ArtworkNetworkRestored -= OnNetworkRestored);
            ViewLifetime.Observe(visual, search, property =>
            {
                if (property == nameof(SearchViewModel.Filter) && search.Filter.Active && !loadingCacheOnly && loading is { } active)
                {
                    retryAfterLoad = true;
                    active.Cancel();
                }
            });
            visual.EffectiveViewportChanged += (_, e) =>
            {
                viewport = e.EffectiveViewport;
                if (cancelOutsideViewport && !InArtworkViewport(e.EffectiveViewport, visual.Bounds.Size, search.HasRestoredResults))
                {
                    retryAfterLoad = false;
                    loading?.Cancel();
                    return;
                }
                // A row put aside learns its place in the same layout that shows it again, a moment before it is visible: no other event follows.
                if (visual.IsEffectivelyVisible)
                    TryLoad();
                else
                    Dispatcher.UIThread.Post(() => TryLoad());
            };
        }

        ViewLifetime.While(visual, () => TryLoad(), () =>
        {
            viewport = null;
            retryAfterLoad = false;
            var cancelled = loading;
            loading = null;
            cancelled?.Cancel();
            set(null);
            bitmap?.Dispose();
            bitmap = null;
        });
    }

    // Restored results load within the viewport. Fresh results prefetch one extra viewport around it.
    private static bool InArtworkViewport(Rect viewport, Size size, bool visibleOnly)
    {
        if (visibleOnly)
        {
            return viewport.Width > 0 && viewport.Height > 0 && viewport.Intersects(new Rect(size));
        }

        if (viewport.Width <= 0 && viewport.Height <= 0)
        {
            return false;
        }

        var near = viewport.Inflate(new Thickness(viewport.Width, viewport.Height));
        return near.Intersects(new Rect(new Point(0, 0), size)) || size == default && near.Contains(new Point(0, 0));
    }
}
