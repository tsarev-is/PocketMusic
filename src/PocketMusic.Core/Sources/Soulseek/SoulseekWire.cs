using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Soulseek;
using Soulseek.Diagnostics;
using PeerFile = Soulseek.File;

namespace PocketMusic.Core.Sources.Soulseek;

internal enum SoulseekLoginResult { Connected, Created, WrongPassword, InvalidUsername, Unreachable, ConnectedWithoutListener }
internal enum SoulseekProblem { PeerUnavailable, ConnectionLost, Rejected }
internal sealed class SoulseekTransferException(SoulseekProblem problem) : IOException(problem.ToString())
{
    internal SoulseekProblem Problem { get; } = problem;
}

internal sealed record SoulseekTransferProgress(long Bytes, long? Total = null, long? Speed = null, int? Queue = null);

internal interface ISoulseekWire : IDisposable
{
    bool Connected { get; }
    event EventHandler? Disconnected;
    event EventHandler<IReadOnlyCollection<string>>? Phrases;
    Task<SoulseekLoginResult> LoginAsync(string name, string password, bool listen, CancellationToken token);
    void Disconnect();
    Task SearchAsync(string query, TimeSpan window, Action<SoulseekHit> found, CancellationToken token);
    Task<IReadOnlyList<SoulseekFile>> FolderAsync(string peer, string path, CancellationToken token);
    Task DownloadAsync(SoulseekHit hit, string path, long offset, Action<SoulseekTransferProgress> report, CancellationToken token);
    Task UploadAsync(string peer, SoulseekShareFile file, Func<CancellationToken, Task> slot, CancellationToken token);
    Task SetSharingAsync(bool listen, int directories, int files, int speed, CancellationToken token);

    /// <summary>
    /// The least time between two wishlist searches the server told (message 104), or <see langword="null"/> until it did.
    /// </summary>
    TimeSpan? WishlistInterval { get; }

    /// <summary>
    /// Sends one wishlist search (message 103) over the open connection.
    /// </summary>
    Task WishlistSearchAsync(string query, TimeSpan window, Action<SoulseekHit> found, CancellationToken token);
}

internal sealed class SoulseekWire : ISoulseekWire
{
    // PocketMusic's protocol minor version, outside the upstream reserved ranges.
    internal const int ClientMinorVersion = 838172611;

    private readonly SoulseekClient _client;
    private readonly TimeProvider _clock;
    private readonly ILogger<SoulseekWire> _logger;
    private readonly IPEndPoint? _server;

    internal SoulseekWire(SoulseekShares shares, TimeProvider clock, ILogger<SoulseekWire> logger, IPEndPoint? server = null, int listenPort = 50000)
    {
        _clock = clock;
        _logger = logger;
        _server = server;
        _client = new SoulseekClient(ClientMinorVersion, new SoulseekClientOptions(
            enableListener: false, listenPort: listenPort, acceptDistributedChildren: false, maximumConcurrentUploads: 5,
            minimumDiagnosticLevel: DiagnosticLevel.None, autoAcknowledgePrivateMessages: false,
            autoAcknowledgePrivilegeNotifications: false,
            searchResponseResolver: (_, token, query) => Task.FromResult(shares.Search(token, query)),
            browseResponseResolver: (_, _) => Task.FromResult(new BrowseResponse(shares.Browse())),
            directoryContentsResolver: (_, _, _, folder) => Task.FromResult(shares.Browse(folder)),
            userInfoResolver: (_, _) => Task.FromResult(new UserInfo("", shares.Active ? shares.Slots : 0,
                shares.QueueLength, shares.FreeSlot)),
            enqueueDownload: (peer, _, path) => shares.EnqueueAsync(this, peer, path),
            placeInQueueResolver: (peer, _, path) => Task.FromResult(shares.Position(peer, path))));
        _client.Disconnected += (_, _) => Disconnected?.Invoke(this, EventArgs.Empty);
        _client.ExcludedSearchPhrasesReceived += (_, phrases) => Phrases?.Invoke(this, phrases);
    }

    public bool Connected => _client.State.HasFlag(SoulseekClientStates.LoggedIn);
    public event EventHandler? Disconnected;
    public event EventHandler<IReadOnlyCollection<string>>? Phrases;

    public async Task<SoulseekLoginResult> LoginAsync(string name, string password, bool listen, CancellationToken token)
    {
        try
        {
            try
            {
                await ConnectAsync(listen).ConfigureAwait(false);
            }
            catch (ListenException) when (listen)
            {
                _logger.LogInformation("The Soulseek listener could not start.");
                await ConnectAsync(false).ConfigureAwait(false);
                await _client.SetSharedCountsAsync(0, 0, token).ConfigureAwait(false);
                return SoulseekLoginResult.ConnectedWithoutListener;
            }

            await _client.SetSharedCountsAsync(0, 0, token).ConfigureAwait(false);
            return SoulseekLoginResult.Connected;
        }
        catch (LoginRejectedException ex)
        {
            const string prefix = "The server rejected login attempt: ";
            return (ex.Message.StartsWith(prefix, StringComparison.Ordinal) ? ex.Message[prefix.Length..].Trim() : "") switch
            {
                "INVALIDPASS" => SoulseekLoginResult.WrongPassword,
                "INVALIDUSERNAME" => SoulseekLoginResult.InvalidUsername,
                _ => SoulseekLoginResult.Unreachable,
            };
        }
        catch (Exception ex) when (ex is SoulseekClientException or TimeoutException or SocketException)
        {
            _logger.LogInformation("Soulseek login failed ({ErrorType}).", ex.GetType().Name);
            return SoulseekLoginResult.Unreachable;
        }

        async Task ConnectAsync(bool enableListener)
        {
            await _client.ReconfigureOptionsAsync(new(enableListener: enableListener), token).ConfigureAwait(false);
            if (_server is { } server)
                await _client.ConnectAsync(server.Address.ToString(), server.Port, name, password, token).ConfigureAwait(false);
            else
                await _client.ConnectAsync(name, password, token).ConfigureAwait(false);
        }
    }

    public void Disconnect() => _client.Disconnect();

    public TimeSpan? WishlistInterval => _client.ServerInfo?.WishlistInterval is > 0 and var seconds ? TimeSpan.FromSeconds(seconds) : null;

    public Task SearchAsync(string query, TimeSpan window, Action<SoulseekHit> found, CancellationToken token) =>
        SearchAsync(query, SearchScope.Network, window, found, token);

    public Task WishlistSearchAsync(string query, TimeSpan window, Action<SoulseekHit> found, CancellationToken token) =>
        SearchAsync(query, SearchScope.Wishlist, window, found, token);

    private Task SearchAsync(string query, SearchScope scope, TimeSpan window, Action<SoulseekHit> found, CancellationToken token) =>
        _client.SearchAsync(new SearchQuery(query), response =>
        {
            var peer = new SoulseekPeer(response.Username, response.HasFreeUploadSlot, response.QueueLength, response.UploadSpeed);
            foreach (var file in response.Files)
                found(new(peer, Read(file, file.Filename)));
        }, scope, options: new(searchTimeout: (int)window.TotalMilliseconds, responseLimit: 100, fileLimit: 1000, removeSingleCharacterSearchTerms: false), cancellationToken: token);

    public async Task<IReadOnlyList<SoulseekFile>> FolderAsync(string peer, string path, CancellationToken token)
    {
        var folders = await _client.GetDirectoryContentsAsync(peer, path, cancellationToken: token).ConfigureAwait(false);
        return folders.Where(folder => SoulseekPaths.IsReleaseDirectory(folder.Name, path))
            .SelectMany(folder => folder.Files.Select(file => Read(file,
                folder.Name.TrimEnd('\\', '/') + "\\" + SoulseekPaths.Name(file.Filename))))
            .ToArray();
    }

    private static SoulseekFile Read(PeerFile file, string path) => new(path, file.Size, file.Length, file.BitRate, file.BitDepth);

    public async Task DownloadAsync(SoulseekHit hit, string path, long offset, Action<SoulseekTransferProgress> report, CancellationToken token)
    {
        var peer = hit.Peer.Name;
        var remote = hit.File.Path;
        var queued = 0;
        var started = 0;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        Disconnected += StopTransfer;
        var poll = PollQueueAsync();
        try
        {
            await _client.DownloadAsync(peer, remote, path, hit.File.Size, offset, options: new TransferOptions(
                stateChanged: args =>
                {
                    if (args.Transfer.State.HasFlag(TransferStates.Queued))
                    {
                        Volatile.Write(ref queued, 1);
                        report(new(offset, hit.File.Size, Queue: 0));
                    }
                    else
                    {
                        Volatile.Write(ref queued, 0);
                        if (args.Transfer.State.HasFlag(TransferStates.InProgress))
                        {
                            Volatile.Write(ref started, 1);
                            report(new(offset, hit.File.Size));
                        }
                    }
                },
                progressUpdated: args =>
                {
                    if (Volatile.Read(ref started) == 1)
                        report(new(args.Transfer.BytesTransferred, hit.File.Size, (long)args.Transfer.AverageSpeed));
                }), cancellationToken: lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && lifetime.IsCancellationRequested)
        {
            throw new SoulseekTransferException(SoulseekProblem.ConnectionLost);
        }
        catch (UserOfflineException)
        {
            throw new SoulseekTransferException(SoulseekProblem.PeerUnavailable);
        }
        catch (Exception ex) when (ex is TransferRejectedException or TransferSizeMismatchException)
        {
            throw new SoulseekTransferException(SoulseekProblem.Rejected);
        }
        catch (Exception ex) when (ex is SoulseekClientException or TimeoutException || ex is InvalidOperationException && !Connected)
        {
            _logger.LogInformation("Soulseek transfer failed ({ErrorType}).", ex.GetType().Name);
            var problem = !Connected || Volatile.Read(ref started) == 1
                ? SoulseekProblem.ConnectionLost : SoulseekProblem.PeerUnavailable;
            if (Connected && problem == SoulseekProblem.ConnectionLost)
            {
                try
                {
                    if ((await _client.GetUserStatusAsync(peer, cancellationToken: token).ConfigureAwait(false)).Presence == UserPresence.Offline)
                        problem = SoulseekProblem.PeerUnavailable;
                }
                catch (Exception status) when (status is SoulseekClientException or TimeoutException)
                {
                    _logger.LogDebug("Soulseek could not check peer presence ({ErrorType}).", status.GetType().Name);
                }
            }
            throw new SoulseekTransferException(problem);
        }
        finally
        {
            Disconnected -= StopTransfer;
            await lifetime.CancelAsync().ConfigureAwait(false);
            await poll.ConfigureAwait(false);
        }

        void StopTransfer(object? sender, EventArgs args) => _ = lifetime.CancelAsync();

        async Task PollQueueAsync()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), _clock);
                while (await timer.WaitForNextTickAsync(lifetime.Token).ConfigureAwait(false))
                {
                    if (Volatile.Read(ref queued) != 1)
                        continue;
                    try
                    {
                        var position = await _client.GetDownloadPlaceInQueueAsync(peer, remote, cancellationToken: lifetime.Token).ConfigureAwait(false);
                        if (Volatile.Read(ref queued) == 1)
                            report(new(offset, hit.File.Size, Queue: Math.Max(0, position)));
                    }
                    catch (Exception ex) when (ex is SoulseekClientException or TimeoutException or InvalidOperationException)
                    {
                        _logger.LogDebug("Soulseek could not check the peer queue ({ErrorType}).", ex.GetType().Name);
                    }
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
        }
    }

    public Task UploadAsync(string peer, SoulseekShareFile file, Func<CancellationToken, Task> slot, CancellationToken token) =>
        _client.UploadAsync(peer, file.VirtualPath, file.Size,
            _ => Task.FromResult(file.Open()),
            options: new(slotAwaiter: (_, cancel) => slot(cancel)), cancellationToken: token);

    public async Task SetSharingAsync(bool listen, int directories, int files, int speed, CancellationToken token)
    {
        if (_client.Options.EnableListener != listen || _client.Options.MaximumUploadSpeed != speed)
            await _client.ReconfigureOptionsAsync(new(enableListener: listen, maximumUploadSpeed: speed), token).ConfigureAwait(false);
        if (Connected)
            await _client.SetSharedCountsAsync(directories, files, token).ConfigureAwait(false);
    }

    public void Dispose() => _client.Dispose();
}
