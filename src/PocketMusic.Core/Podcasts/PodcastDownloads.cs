using System.Net;
using System.Net.Http.Headers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Podcasts;

public sealed class PodcastDownloads
{
    private readonly PodcastStore _store;
    private readonly HttpClient _client;
    private readonly ExternalServices _services;
    private readonly IAppSettings _settings;
    private readonly IBackgroundWork? _work;
    private readonly ILogger<PodcastDownloads> _log;
    private readonly SemaphoreSlim _transfer = new(1, 1);

    // Opens the part of an episode. A test puts a phone without space here.
    internal Func<string, FileMode, FileStream> OpenPart { get; set; } =
        (path, mode) => new(path, mode, FileAccess.Write, FileShare.None, 65536, true);

    private readonly object _gate = new();
    private (Episode Item, CancellationTokenSource Stop)? _active;
    private CancellationTokenSource? _anyNetwork;
    private static readonly TimeSpan Inactivity = TimeSpan.FromSeconds(30);
    private const string RetentionKey = "podcasts.retention";

    public PodcastDownloads(PodcastStore store, HttpClient client, ExternalServices services, IAppSettings settings,
        ILogger<PodcastDownloads> log, IBackgroundWork? work = null)
    {
        _store = store;
        _client = client;
        _services = services;
        _settings = settings;
        _work = work;
        _log = log;
        services.Podcasts.Changed += OnConsent;
        store.Removed += id =>
        {
            CancelMatching(item => item.PodcastId == id);
            Changed?.Invoke();
        };
    }

    public event Action? Changed;
    public event Action? TransferChanged;
    public string? ActiveTitle { get; private set; }
    private CancellationTokenSource _pause = new();

    public async Task PauseAsync()
    {
        await _store.Writer.ExecuteAsync(c => c.Execute("UPDATE podcast_download SET state='paused' WHERE state='queued'"))
            .ConfigureAwait(false);
        var previous = Interlocked.Exchange(ref _pause, new CancellationTokenSource());
        await previous.CancelAsync().ConfigureAwait(false);
        Changed?.Invoke();
    }

    public int Retention
    {
        get => _settings.Get(RetentionKey) switch { "1" => 1, "30" => 30, "0" => 0, _ => 7 };
        set => _settings.Set(RetentionKey, value is 0 or 1 or 7 or 30 ? value.ToString() : throw new ArgumentOutOfRangeException(nameof(value)));
    }

    private bool Wifi => _settings.Get(DownloadCoordinator.WifiOnlyKey) == "on";

    /// <summary>
    /// «Только по Wi-Fi» was set: a transfer that started for any network breaks off, keeps what it has and goes on by the new rule.
    /// </summary>
    public void FollowWifiRule()
    {
        if (!Wifi)
            return;
        long size;
        lock (_gate)
        {
            if (_anyNetwork is not { } transfer || _active is not { } active)
                return;
            size = active.Item.Size;
            _ = transfer.CancelAsync();
        }
        // The job that runs was asked for any network: its next pass waits for Wi-Fi.
        _work?.ScheduleDownloads(DownloadNetwork.Unmetered, size);
    }

    private async void OnConsent(object? sender, EventArgs args)
    {
        if (!_services.Podcasts.Enabled)
            try { await ClearAsync(revoked: true).ConfigureAwait(false); }
            catch (Exception ex) { _log.LogWarning("Cannot clear partial podcasts ({Type}).", ex.GetType().Name); }
    }

    public Task<long> SizeAsync() => _store.Writer.Database.ReadAsync(c =>
        c.Scalar<long>("SELECT coalesce(sum(size),0) FROM podcast_download WHERE state='done'"));

    private string PathOf(Episode item)
    {
        var ext = item.Mime.ToLowerInvariant() switch
        {
            "audio/mp4" or "audio/x-m4a" => "m4a", "audio/ogg" => "ogg", "audio/aac" => "aac", "audio/flac" => "flac", _ => "mp3",
        };
        return Path.Combine(_store.DirectoryPath, item.PodcastId.ToString(), $"{item.Id}.{ext}");
    }

    public async Task<bool> EnqueueAsync(Episode item)
    {
        var grant = _services.Podcasts.Start(OutboundOperation.PodcastEpisode) ?? throw new OutboundServiceDisabledException();
        var queued = await _store.Writer.ExecuteAsync(c =>
        {
            if (!_services.Podcasts.IsCurrent(c, grant.GrantEpoch))
                throw new OutboundServiceDisabledException();
            // The screen may still have the episode from before the last download finished.
            var completed = c.Scalar<string>("SELECT path FROM podcast_download WHERE episode_id=@id AND state='done'", ("@id", item.Id));
            if (completed is not null)
            {
                try
                {
                    if (!Directory.Exists(_store.DirectoryPath) || AtomicRename.DestinationExists(completed))
                        return false;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Storage trouble is not evidence that the file was removed.
                    return false;
                }
                c.Execute("DELETE FROM podcast_download WHERE episode_id=@id AND state='done'", ("@id", item.Id));
            }
            return c.Execute("""
                INSERT INTO podcast_download VALUES(@id,@path,0,'queued',NULL,@epoch,NULL)
                ON CONFLICT(episode_id) DO UPDATE SET state='queued' WHERE state IN ('paused','failed','queued') AND grant_epoch=@epoch
                """, ("@id", item.Id), ("@path", PathOf(item)), ("@epoch", grant.GrantEpoch)) == 1;
        }).ConfigureAwait(false);
        if (!queued)
            return false;
        Changed?.Invoke();
        return _work is null || _work.ScheduleDownloads(Wifi ? DownloadNetwork.Unmetered : DownloadNetwork.Any, item.Size) == ScheduleResult.Accepted;
    }

    private static void DeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (DirectoryNotFoundException) { } // The show was removed, or this queued transfer never started.
    }

    private void CancelMatching(Func<Episode, bool> matches)
    {
        lock (_gate)
            if (_active is { } transfer && matches(transfer.Item))
                _ = transfer.Stop.CancelAsync();
    }

    // One pass attempts each queued item once. A transient failure asks Android for another pass.
    public async Task<bool> RunAsync(CancellationToken token)
    {
        await _services.Podcasts.Ready.WaitAsync(token).ConfigureAwait(false);
        await ClearAsync(revoked: true).ConfigureAwait(false);
        var retry = false;
        var pause = _pause.Token;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, pause);
        foreach (var next in await _store.QueuedAsync(token).ConfigureAwait(false))
        {
            if (!_services.Podcasts.Enabled || pause.IsCancellationRequested)
                break;
            try
            {
                ActiveTitle = next.Title;
                TransferChanged?.Invoke();
                retry |= await AttemptAsync(next, null, null, stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (pause.IsCancellationRequested) { break; }
            finally
            {
                ActiveTitle = null;
                TransferChanged?.Invoke();
            }
        }
        return retry;
    }

    internal async Task RunNightAsync(int day, Func<bool> night, CancellationToken token)
    {
        foreach (var item in await _store.WantedAsync(day, token).ConfigureAwait(false))
        {
            if (!night())
                break;
            try { await AttemptAsync(item, day, night, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!night()) { break; }
            catch (Exception ex) when (ex is OutboundServiceDisabledException or Metadata.PlaybackDeferredException) { break; }
        }
    }

    private async Task<bool> AttemptAsync(Episode item, int? day, Func<bool>? night, CancellationToken token)
    {
        await _transfer.WaitAsync(token).ConfigureAwait(false);
        using var removed = new CancellationTokenSource();
        using var restricted = new CancellationTokenSource();
        lock (_gate)
            _active = (item, removed);
        var path = PathOf(item);
        var part = path + ".part";
        OutboundIntent? intent = null;
        try
        {
            // Under the lock: a rule set after it is read finds the transfer to break off.
            lock (_gate)
            {
                intent = _services.PodcastRequest(OutboundOperation.PodcastEpisode, item.Audio, night, Wifi);
                _anyNetwork = intent.WifiOnly ? null : restricted;
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource([token, removed.Token, restricted.Token, intent.OwnerCancellation,
                intent.AdditionalGrant?.OwnerCancellation ?? default]);
            // Check again after waiting for another transfer. Only completed copies use the night's quota.
            if (night is null)
            {
                // The file is the one of the queue: the feed may name another type since, and with it another extension.
                var queued = await _store.Writer.Database.ReadAsync(c => c.Scalar<string>(
                    "SELECT path FROM podcast_download WHERE episode_id=@id AND state='queued' AND grant_epoch=@epoch",
                    ("@id", item.Id), ("@epoch", intent.GrantEpoch)), stop.Token).ConfigureAwait(false);
                if (queued is null)
                    return false;
                path = queued;
                part = path + ".part";
            }
            else if (!await _store.Writer.Database.ReadAsync(c => c.Scalar<bool>("""
                SELECT EXISTS(SELECT 1 FROM podcast_episode e JOIN podcast p ON p.id=e.podcast_id
                    WHERE e.id=@id AND p.auto_download AND e.wanted
                    AND NOT EXISTS(SELECT 1 FROM podcast_download WHERE episode_id=e.id)
                    AND (SELECT count(*) FROM podcast_episode WHERE podcast_id=p.id AND night=@day)<3)
                """, ("@id", item.Id), ("@day", day)), stop.Token).ConfigureAwait(false))
            {
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await TransferAsync(item, part, intent, stop.Token).ConfigureAwait(false);
            var isMoved = false;
            try
            {
                // The token is only looked at inside: a caller that stops waiting would not know whether the record is saved.
                await _store.Writer.ExecuteAsync(c =>
                {
                    stop.Token.ThrowIfCancellationRequested();
                    if (!_services.Podcasts.IsCurrent(c, intent.GrantEpoch) ||
                        night is not null && !_services.PodcastNightRefresh.IsCurrent(c, intent.AdditionalGrant?.GrantEpoch))
                        throw new OutboundServiceDisabledException();
                    var size = new FileInfo(part).Length;
                    c.Execute("INSERT OR REPLACE INTO podcast_download VALUES(@id,@path,@size,'done',@now,@epoch,NULL)",
                        ("@id", item.Id), ("@path", path), ("@size", size), ("@now", _store.Now), ("@epoch", intent.GrantEpoch));
                    c.Execute("UPDATE podcast_episode SET wanted=0,night=@day WHERE id=@id", ("@id", item.Id), ("@day", day));
                    File.Move(part, path, true);
                    isMoved = true;
                }).ConfigureAwait(false);
            }
            catch when (isMoved)
            {
                // The record is taken back and the move is not: nobody would know of the file.
                DeleteFile(path);
                throw;
            }

            Changed?.Invoke();
            return false;
        }
        catch (Exception ex) when (removed.IsCancellationRequested && ex is OperationCanceledException or IOException)
        {
            return false;
        }
        catch (OperationCanceledException) when (restricted.IsCancellationRequested && !token.IsCancellationRequested && _services.Podcasts.Enabled)
        {
            return true;
        }
        // On a full phone the part gives its space back, and the owner decides when to try again. The night asks anew by itself.
        catch (Exception ex) when (ex is InvalidDataException or OutboundBlockedException ||
            night is null && (ex is IOException && (ex.HResult & 0xFFFF) == 28 || ex is SqliteException { SqliteErrorCode: 13 }))
        {
            DeleteFile(part);
            try
            {
                await _store.Writer.ExecuteAsync(c =>
                {
                    if (removed.IsCancellationRequested || intent is null || !_services.Podcasts.IsCurrent(c, intent.GrantEpoch))
                        return;
                    if (night is null)
                        c.Execute("UPDATE podcast_download SET state='failed',validator=NULL WHERE episode_id=@id AND state='queued'",
                            ("@id", item.Id));
                    else
                        c.Execute("""
                            INSERT OR IGNORE INTO podcast_download
                            SELECT id,@path,0,'failed',NULL,@epoch,NULL FROM podcast_episode WHERE id=@id AND wanted
                            """, ("@path", path), ("@epoch", intent.GrantEpoch), ("@id", item.Id));
                }).ConfigureAwait(false);
            }
            catch (SqliteException exception)
            {
                // The library has no space for the mark either: the episode stays in the queue for a later pass.
                _log.LogWarning($"A failed podcast transfer could not be marked ({exception.SqliteErrorCode}).");
                return true;
            }

            Changed?.Invoke();
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OutboundWifiRequiredException or SqliteException)
        {
            _log.LogInformation("Podcast transfer interrupted ({Type}).", ex.GetType().Name);
            return true;
        }
        finally
        {
            lock (_gate)
                (_active, _anyNetwork) = (null, null);
            try
            {
                if (night is not null || removed.IsCancellationRequested || !_services.Podcasts.Enabled)
                    DeleteFile(part);
            }
            finally { _transfer.Release(); }
        }
    }

    private async Task TransferAsync(Episode item, string part, OutboundIntent intent, CancellationToken token)
    {
        var offset = File.Exists(part) ? new FileInfo(part).Length : 0;
        using var request = PodcastHttp.Request(intent);
        if (offset > 0)
        {
            var saved = await _store.Writer.Database.ReadAsync(c => c.Scalar<string>(
                "SELECT validator FROM podcast_download WHERE episode_id=@id", ("@id", item.Id)), token).ConfigureAwait(false);
            if (RangeConditionHeaderValue.TryParse(saved, out var validator))
            {
                request.Headers.Range = new(offset, null);
                request.Headers.IfRange = validator;
            }
            else
                offset = 0;
        }
        using var idle = new CancellationTokenSource(Inactivity, _store.Clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, idle.Token);
        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token).ConfigureAwait(false);
            var headers = response.Content.Headers;
            var partial = response.StatusCode == HttpStatusCode.PartialContent;
            var validator = response.Headers.ETag is { IsWeak: false } tag ? tag.ToString() : headers.LastModified?.ToString("R");
            if (offset > 0 && (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable ||
                partial && validator is not null && request.Headers.IfRange?.ToString() != validator))
            {
                DeleteFile(part);
                await TransferAsync(item, part, intent, token).ConfigureAwait(false);
                return;
            }
            if ((int)response.StatusCode is >= 400 and < 500 and not (408 or 425 or 429))
                throw new InvalidDataException();
            response.EnsureSuccessStatusCode();
            var type = headers.ContentType?.MediaType?.ToLowerInvariant();
            if (type is not ("application/octet-stream" or "binary/octet-stream") && type?.StartsWith("audio/", StringComparison.Ordinal) != true)
                throw new InvalidDataException();
            if (partial && (headers.ContentRange?.From != offset || headers.ContentRange.Unit != "bytes" ||
                headers.ContentRange.To is null || headers.ContentRange.Length is null ||
                headers.ContentLength is { } count && headers.ContentRange.To - offset + 1 != count))
                throw new InvalidDataException();

            // Truncate before changing the validator. A crash must never pair old bytes with a new validator.
            await using var target = OpenPart(part, partial ? FileMode.Append : FileMode.Create);
            if (!partial && !intent.Automatic)
                await _store.Writer.ExecuteAsync(c => c.Execute("UPDATE podcast_download SET validator=@value WHERE episode_id=@id",
                    ("@value", validator), ("@id", item.Id)), stop.Token).ConfigureAwait(false);
            var total = partial ? headers.ContentRange!.Length : headers.ContentLength;
            var limit = partial ? headers.ContentRange!.To + 1 : total;
            using var source = await response.Content.ReadAsStreamAsync(stop.Token).ConfigureAwait(false);
            var buffer = new byte[65536];
            while (true)
            {
                idle.CancelAfter(Inactivity);
                var length = await source.ReadAsync(buffer, stop.Token).ConfigureAwait(false);
                if (length == 0)
                    break;
                if (target.Length + length > limit)
                    throw new InvalidDataException();
                await target.WriteAsync(buffer.AsMemory(0, length), stop.Token).ConfigureAwait(false);
            }
            if (target.Length < total)
                throw new IOException("Incomplete episode.");
            if (target.Length == 0)
                throw new InvalidDataException();
        }
        catch (OperationCanceledException ex) when (idle.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new IOException("Podcast transfer timed out.", ex);
        }
    }

    public async Task ClearAsync(string? id = null, bool expired = false, bool revoked = false)
    {
        if (expired && Retention == 0)
            return;
        await _store.Writer.Ready.ConfigureAwait(false);
        var changed = await _store.Writer.ExecuteAsync(c =>
        {
            if (!expired && !revoked)
            {
                CancelMatching(item => id is null || item.Id == id);
                c.Execute("UPDATE podcast_episode SET wanted=0 WHERE wanted AND (@id IS NULL OR id=@id)", ("@id", id));
            }
            var files = c.Query("""
                SELECT d.episode_id,d.path FROM podcast_download d LEFT JOIN podcast_progress g ON g.episode_id=d.episode_id
                WHERE (@id IS NULL OR d.episode_id=@id)
                AND (NOT @expired OR (d.state='done' AND g.played AND g.updated_at<=@cutoff))
                AND (NOT @revoked OR (d.state<>'done' AND NOT EXISTS
                    (SELECT 1 FROM operation_grant WHERE operation='Podcasts' AND enabled AND grant_epoch=d.grant_epoch)))
                """, r => (Id: r.GetString(0), Path: r.GetString(1)), ("@id", id), ("@expired", expired),
                ("@cutoff", _store.Now - (long)TimeSpan.FromDays(Retention).TotalMilliseconds), ("@revoked", revoked));
            foreach (var file in files)
            {
                DeleteFile(file.Path);
                DeleteFile(file.Path + ".part");
                c.Execute("DELETE FROM podcast_download WHERE episode_id=@id", ("@id", file.Id));
            }
            return files.Count;
        }).ConfigureAwait(false);
        if (changed > 0)
            Changed?.Invoke();
    }
}
