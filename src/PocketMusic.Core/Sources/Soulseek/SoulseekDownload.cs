using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Sources.Soulseek;

public sealed class SoulseekDownload(SoulseekSession session, INetworkStatus network, TimeProvider clock,
    ILogger<SoulseekDownload> logger, DownloadJobStore? store = null) : ISource
{
    internal const int MaxPeers = 3;
    private readonly SemaphoreSlim _peers = new(MaxPeers, MaxPeers);

    public SourceCapabilities Capabilities => SourceCapabilities.Download;
    public bool Handles(OutboundProvider provider) => provider == OutboundProvider.Soulseek;

    public async IAsyncEnumerable<EngineEvent> RunAsync(DownloadUnit unit, string stagingRoot, string version,
        [EnumeratorCancellation] CancellationToken token)
    {
        var artworkRoot = Path.Combine(stagingRoot, ".soulseek-artwork");
        var attempted = new Dictionary<(string Peer, string Folder), string?>();
        try
        {
            foreach (var job in unit.Tracks)
            {
                var id = job.SourceId;
                var index = unit.IsPlaylist ? job.ItemIndex : null;
                if (SoulseekReference.Read(job.Url) is not { } target || !SoulseekPaths.IsAudio(target.File.Path) || target.File.Size <= 0)
                {
                    yield return new ItemFailed(EngineError.PeerUnavailable, "invalid_peer_file") { SourceId = id, Index = index };
                    continue;
                }

                var metadata = SoulseekPaths.Parse(target.File, job.ExpectedDurationMs);
                var events = Channel.CreateUnbounded<EngineEvent>(new() { SingleReader = true });
                var folder = YtDlpProtocol.TrackFolder(unit, stagingRoot, job);
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
                var transfer = TransferAsync(job, target, metadata, folder, StageCoverAsync, events.Writer, lifetime.Token);
                try
                {
                    await foreach (var item in events.Reader.ReadAllAsync(token).ConfigureAwait(false))
                        yield return item with { SourceId = id, Index = index };
                }
                finally
                {
                    await lifetime.CancelAsync().ConfigureAwait(false);
                    await transfer.ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (Directory.Exists(artworkRoot))
            {
                try { Directory.Delete(artworkRoot, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug("The staged Soulseek artwork could not be removed ({ErrorType}).", ex.GetType().Name);
                }
            }
        }

        async Task StageCoverAsync(ISoulseekWire wire, DownloadJob job, SoulseekHit hit, string staging, CancellationToken stop)
        {
            var edition = job.Discography?.Edition ?? unit.Owner.Discography?.Edition;
            if (StagedCoverPath(staging) is not null || edition?.CachedCover is { } cached && File.Exists(cached) ||
                store is not null && await store.HasPublishedCoverAsync(job, edition, stop).ConfigureAwait(false))
                return;

            var release = SoulseekPaths.ReleaseFolder(hit.File.Path);
            if (release.Length == 0)
                return;
            var key = (hit.Peer.Name, release);
            if (!attempted.TryGetValue(key, out var cover))
            {
                Directory.CreateDirectory(artworkRoot);
                var scope = Path.Combine(artworkRoot, attempted.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Directory.CreateDirectory(scope);
                cover = await TryCoverAsync(wire, hit, release, scope, stop).ConfigureAwait(false);
                attempted.Add(key, cover);
            }
            if (cover is not null)
                File.Copy(cover, Path.Combine(staging, Path.GetFileName(cover)), overwrite: true);
        }
    }

    private static readonly string[] CoverExtensions = [".jpg", ".jpeg", ".png", ".webp"];

    internal static string? StagedCoverPath(string folder) =>
        CoverExtensions.Select(extension => Path.Combine(folder, "soulseek-cover" + extension)).FirstOrDefault(File.Exists);

    internal static string? PartialPath(DownloadJob job) =>
        job.StagingPath is { } folder && SoulseekReference.Read(job.Url) is { } hit && SoulseekPaths.IsAudio(hit.File.Path)
            ? StagingFile(folder, hit, Path.GetExtension(hit.File.Path).TrimStart('.').ToLowerInvariant()) + ".part" : null;

    private static string StagingFile(string folder, SoulseekHit hit, string extension)
    {
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(SoulseekReference.Address(hit))));
        return Path.Combine(folder, name + "." + extension);
    }

    private async Task TransferAsync(DownloadJob job, SoulseekHit hit, SoulseekTrack metadata, string folder,
        Func<ISoulseekWire, DownloadJob, SoulseekHit, string, CancellationToken, Task> stageCover,
        ChannelWriter<EngineEvent> events, CancellationToken token)
    {
        try
        {
            if (!session.Preferences.Enabled)
            {
                events.TryWrite(new ItemFailed(EngineError.SourceDisabled, "soulseek_disabled"));
                return;
            }
            if (!session.SignedIn)
            {
                events.TryWrite(new ItemFailed(EngineError.SignInRequired, "soulseek_login_required"));
                return;
            }

            await _peers.WaitAsync(token).ConfigureAwait(false);
            try
            {
                using var use = session.Use(download: true);
                var wire = await session.ConnectAsync(token).ConfigureAwait(false);
                Directory.CreateDirectory(folder);
                var path = StagingFile(folder, hit, metadata.Extension);
                var part = path + ".part";
                var size = hit.File.Size;
                events.TryWrite(new ItemStarted(metadata.Extension, metadata.Extension, size, metadata.DurationMs, job.Quality ?? metadata.Quality)
                {
                    Title = metadata.Title, Artist = metadata.Artist, Album = metadata.Album,
                    Url = SoulseekReference.Address(hit),
                    Metadata = new(LinkType.Track, Year: metadata.Year, TrackNumber: metadata.Number, Bitrate: metadata.Bitrate),
                });
                await session.SendAsync(OutboundOperation.SoulseekDownload, async () =>
                {
                    var offset = File.Exists(part) ? new FileInfo(part).Length : 0;
                    if (offset > size)
                    {
                        File.Delete(part);
                        offset = 0;
                    }
                    if (!File.Exists(path) || new FileInfo(path).Length != size)
                    {
                        if (offset > 0)
                            Report(new(offset, size));
                        if (offset < size)
                            await wire.DownloadAsync(hit, part, offset, Report, token).ConfigureAwait(false);
                        if (!File.Exists(part) || new FileInfo(part).Length != size)
                            throw new SoulseekTransferException(SoulseekProblem.Rejected);
                        try
                        {
                            await stageCover(wire, job, hit, folder, token).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (!token.IsCancellationRequested && ex is not OutOfMemoryException)
                        {
                            logger.LogDebug("The Soulseek artwork could not be staged ({ErrorType}).", ex.GetType().Name);
                        }
                        token.ThrowIfCancellationRequested();
                        File.Move(part, path, overwrite: true);
                    }
                    return true;
                }, ok => ok, token, wifiOnly: job.WifiOnly).ConfigureAwait(false);

                events.TryWrite(new ItemFinished(path, metadata.Extension));
            }
            finally
            {
                _peers.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var failure = ex switch
            {
                _ when !session.Preferences.Enabled => new ItemFailed(EngineError.SourceDisabled, "soulseek_disabled"),
                _ when !session.SignedIn => new ItemFailed(EngineError.SignInRequired, "soulseek_login_required"),
                _ when !network.IsConnected => new ItemFailed(EngineError.Transient, "no_network"),
                OutboundWifiRequiredException => new ItemFailed(EngineError.Transient, "wifi_required"),
                SoulseekTransferException { Problem: SoulseekProblem.ConnectionLost } => new ItemFailed(EngineError.SoulseekConnectionLost, "soulseek_connection_lost"),
                SoulseekTransferException => new ItemFailed(EngineError.PeerUnavailable, "soulseek_peer_unavailable"),
                _ => new ItemFailed(EngineError.Other, "soulseek_transfer"),
            };
            logger.LogInformation("Soulseek download ended ({ErrorType}).", ex.GetType().Name);
            events.TryWrite(failure);
        }
        finally
        {
            events.TryComplete();
        }

        void Report(SoulseekTransferProgress progress)
        {
            if (progress.Queue is { } position)
                events.TryWrite(new ItemPeerQueued(position));
            else
                events.TryWrite(new ItemProgress(progress.Bytes, progress.Total, progress.Speed, null));
        }
    }

    private async Task<string?> TryCoverAsync(ISoulseekWire wire, SoulseekHit hit, string folder, string staging, CancellationToken token)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5), clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, limit.Token);
        try
        {
            var contents = await wire.FolderAsync(hit.Peer.Name, folder, linked.Token).ConfigureAwait(false);
            var pictures = contents.Where(file => file.Size is > 0 and <= AlbumCoverPublisher.MaxCoverBytes)
                .Select(file => new CoverCandidate(SoulseekPaths.Name(file.Path), file.Path, file.Size))
                .Where(file => CoverExtensions.Contains(Path.GetExtension(file.Name), StringComparer.OrdinalIgnoreCase))
                .ToArray();
            if (AlbumCoverPublisher.Choose(pictures) is not { } selected)
                return null;
            var destination = Path.Combine(staging, "soulseek-cover" + Path.GetExtension(selected.Name).ToLowerInvariant());
            var part = destination + ".part";
            await wire.DownloadAsync(new(hit.Peer, new(selected.Path, selected.Size)), part, 0, update =>
            {
                // Soulseek.NET also reports an unknown queue position when a transfer starts immediately.
                if (update.Queue is > 0)
                    _ = linked.CancelAsync();
            }, linked.Token).ConfigureAwait(false);
            if (new FileInfo(part).Length == selected.Size)
            {
                File.Move(part, destination, overwrite: true);
                return destination;
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            logger.LogDebug("The Soulseek peer did not supply artwork ({ErrorType}).", ex.GetType().Name);
        }
        return null;
    }
}
