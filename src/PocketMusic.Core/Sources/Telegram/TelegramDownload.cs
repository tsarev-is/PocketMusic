using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Sources.Telegram;

/// <summary>
/// Downloads a Telegram file in parts of 512 KB through the shared queue: the message is read first (a fresh file reference, a deleted
/// message, a protected channel, the size limit), the parts go to <c>&lt;file&gt;.part</c> in staging, an interrupted download goes on
/// from the last whole part, an expired reference is renewed from the message and the same part is asked again. One file at a time.
/// The staging files belong to one document of the message: a message whose file was replaced starts over.
/// </summary>
public sealed class TelegramDownload(TelegramSession session, INetworkStatus network, ILogger<TelegramDownload> logger,
    IDownloadFiles? files = null, IStorageAccess? storage = null) : ISource
{
    /// <summary>
    /// The size of one part: 512 KB, a multiple the API requires.
    /// </summary>
    public const int ChunkSize = TelegramClientWire.ChunkSize;

    /// <summary>
    /// How many Telegram files download at once; the others wait «Ждёт очереди».
    /// </summary>
    public const int MaxParallel = 1;

    internal const string EngineVersion = "telegram-4.4.13";
    private const int ReferenceRenewals = 3;

    /// <inheritdoc/>
    public SourceCapabilities Capabilities => SourceCapabilities.Download;

    /// <inheritdoc/>
    public bool Handles(OutboundProvider provider) => provider == OutboundProvider.Telegram;

    /// <summary>
    /// The partial file of a document of a message.
    /// </summary>
    /// <param name="folder">
    /// The staging folder of the job.
    /// </param>
    /// <param name="message">
    /// The message as read before the transfer.
    /// </param>
    /// <returns>
    /// The path of <c>.part</c>.
    /// </returns>
    internal static string PartialPath(string folder, TelegramAudio message) => StagingFile(folder, message, "bin") + ".part";

    /// <inheritdoc/>
    public async IAsyncEnumerable<EngineEvent> RunAsync(DownloadUnit unit, string stagingRoot, string version,
        [EnumeratorCancellation] CancellationToken token)
    {
        foreach (var job in unit.Tracks)
        {
            var id = job.SourceId;
            var index = unit.IsPlaylist ? job.ItemIndex : null;
            var events = Channel.CreateUnbounded<EngineEvent>(new() { SingleReader = true });
            var folder = YtDlpProtocol.TrackFolder(unit, stagingRoot, job);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            var transfer = TransferAsync(job, folder, events.Writer, lifetime.Token);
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

    // The name starts with the message and goes on with its document and size: a file replaced in the message never continues the
    // parts of the old one, and the files of the old one are found by the start of their name.
    private static string StagingFile(string folder, TelegramAudio message, string extension) =>
        Path.Combine(folder, MessagePrefix(message) + Hash(message.File.DocumentId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" +
            message.File.Size.ToString(System.Globalization.CultureInfo.InvariantCulture))[..16] + "." + extension);

    private static string MessagePrefix(TelegramAudio message) => "tg-" + Hash(TelegramReference.Id(message.Peer, message.MessageId))[..16] + "-";

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];

    private async Task TransferAsync(DownloadJob job, string folder, ChannelWriter<EngineEvent> events, CancellationToken token)
    {
        try
        {
            if (TelegramReference.Read(job.Url) is not { } target)
            {
                events.TryWrite(new ItemFailed(EngineError.Unavailable, "invalid_telegram_address"));
                return;
            }
            await session.Ready.WaitAsync(token).ConfigureAwait(false);
            if (!session.SignedIn)
            {
                events.TryWrite(new ItemFailed(EngineError.SignInRequired, "telegram_login_required"));
                return;
            }
            if (session.WaitLeft is { } left)
            {
                events.TryWrite(new ItemFailed(EngineError.SourceWait, WaitCodeOf(left)));
                return;
            }

            // One journal row «Telegram: загрузка» for the whole transfer of the file.
            var intent = new OutboundIntent(OutboundOperation.TelegramDownload, job.WifiOnly);
            var message = await ReadMessageAsync(target.Peer, target.MessageId, intent, token).ConfigureAwait(false);
            if (message is null)
            {
                events.TryWrite(new ItemFailed(EngineError.Unavailable, "telegram_deleted"));
                return;
            }
            if (TelegramFormats.Parse(message) is not { Kind: not TelegramItemKind.Unsupported } track)
            {
                events.TryWrite(new ItemFailed(EngineError.FormatUnsupported, "telegram_format"));
                return;
            }
            var limit = session.Preferences.Premium ? TelegramFormats.PremiumLimit : TelegramFormats.FreeLimit;
            if (message.Protected || message.File.Size > limit || message.File.Size <= 0)
            {
                events.TryWrite(new ItemFailed(EngineError.Protected, message.Protected ? "telegram_protected" : "telegram_size_limit"));
                return;
            }

            Directory.CreateDirectory(folder);
            var size = message.File.Size;
            var path = StagingFile(folder, message, track.Extension);
            var part = PartialPath(folder, message);
            // The parts of another document of the message (the file was replaced after the queueing) are not continued.
            foreach (var stale in Directory.EnumerateFiles(folder, MessagePrefix(message) + "*").Where(file => file != path && file != part))
                File.Delete(stale);
            events.TryWrite(new ItemStarted(track.Extension, track.Extension, size, track.DurationMs, job.Quality ?? track.Quality)
            {
                Title = track.Title,
                Artist = track.Artist,
                Url = job.Url,
                Metadata = new LinkMetadata(LinkType.Track, Container: track.Extension, Bitrate: track.BitrateKbps,
                    Matched: track.TagsRecognized, SourcePage: message.Link)
                {
                    Account = message.ChatTitle,
                    MessageDate = message.Date.ToUnixTimeMilliseconds(),
                },
            });

            // The space is checked for the size the message has now, before the first part is asked: the file may have grown since
            // the job was queued.
            var done = File.Exists(part) ? new FileInfo(part).Length : 0;
            if (files is not null && storage is not null && !File.Exists(path) &&
                !SpacePolicy.IsEnough(size, Math.Min(done, size), files.FreeSpace(folder), files.FreeSpace(storage.CollectionRoot)))
            {
                events.TryWrite(new ItemFailed(EngineError.InsufficientStorage, "telegram_no_space"));
                return;
            }

            if (!File.Exists(path) || new FileInfo(path).Length != size)
            {
                await TransferPartsAsync(message, part, size, intent, events, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                File.Move(part, path, overwrite: true);
            }
            events.TryWrite(new ItemFinished(path, track.Extension));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var failure = ex switch
            {
                TelegramException { Problem: TelegramProblem.SessionEnded or TelegramProblem.SignedOut } =>
                    new ItemFailed(EngineError.SignInRequired, "telegram_session_ended"),
                TelegramException { Problem: TelegramProblem.FloodWait } wait => new ItemFailed(EngineError.SourceWait, WaitCodeOf(wait.Wait)),
                TelegramException { Problem: TelegramProblem.MessageMissing } => new ItemFailed(EngineError.Unavailable, "telegram_deleted"),
                TelegramException { Problem: TelegramProblem.ChannelUnavailable } => new ItemFailed(EngineError.Unavailable, "telegram_channel_unavailable"),
                TelegramException { Problem: TelegramProblem.Forbidden } forbidden => new ItemFailed(EngineError.Protected, "telegram_" + forbidden.Code.ToLowerInvariant()),
                TelegramException { Problem: TelegramProblem.NotAllowed } => new ItemFailed(EngineError.SourceDisabled, "telegram_not_allowed"),
                // The next attempt reads the message again and downloads the new file from the start.
                TelegramException { Code: "FILE_CHANGED" } => new ItemFailed(EngineError.Transient, "telegram_file_changed"),
                OutboundServiceDisabledException => new ItemFailed(EngineError.SourceDisabled, "service_disabled"),
                OutboundWifiRequiredException => new ItemFailed(EngineError.Transient, "wifi_required"),
                _ when !network.IsConnected => new ItemFailed(EngineError.Transient, "no_network"),
                TelegramException { Problem: TelegramProblem.Unreachable } => new ItemFailed(EngineError.Transient, "telegram_unreachable"),
                IOException or UnauthorizedAccessException => new ItemFailed(EngineError.Other, "telegram_write"),
                _ => new ItemFailed(EngineError.Other, "telegram_transfer"),
            };
            logger.LogInformation("Telegram download ended ({Code}).", failure.Code);
            events.TryWrite(failure);
        }
        finally
        {
            events.TryComplete();
        }
    }

    // FLOOD_WAIT_<seconds>@<end in Unix seconds>: the screen counts down what is left from the saved end.
    internal static string WaitCode(TimeSpan? wait, DateTimeOffset? until = null) =>
        "FLOOD_WAIT_" + ((long)Math.Ceiling((wait ?? TimeSpan.Zero).TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture) +
        (until is { } end ? "@" + ((long)Math.Ceiling(end.ToUnixTimeMilliseconds() / 1000d)).ToString(System.Globalization.CultureInfo.InvariantCulture) : "");

    private string WaitCodeOf(TimeSpan? wait) =>
        WaitCode(wait, session.RetryAfter ?? (wait is { } term ? session.Clock.GetUtcNow() + term : null));

    private Task<TelegramAudio?> ReadMessageAsync(TelegramPeer peer, int messageId, OutboundIntent intent, CancellationToken token) =>
        session.RunAsync(OutboundOperation.TelegramDownload, (wire, stop) => wire.MessageAsync(peer, messageId, stop), token, intent);

    private async Task TransferPartsAsync(TelegramAudio message, string part, long size, OutboundIntent intent, ChannelWriter<EngineEvent> events,
        CancellationToken token)
    {
        await using var stream = new FileStream(part, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        // Only whole parts count: a part cut by a crash is asked again.
        var offset = Math.Min(stream.Length, size) / ChunkSize * ChunkSize;
        stream.SetLength(offset);
        stream.Position = offset;
        if (offset > 0)
            events.TryWrite(new ItemProgress(offset, size, null, null));
        var file = message.File;
        var renewals = 0;
        var started = session.Clock.GetUtcNow();
        var startOffset = offset;
        while (offset < size)
        {
            byte[] bytes;
            try
            {
                var current = file;
                var at = offset;
                bytes = await session.RunAsync(OutboundOperation.TelegramDownload, (wire, stop) => wire.ChunkAsync(current, at, ChunkSize, stop),
                    token, intent).ConfigureAwait(false);
            }
            catch (TelegramException e) when (e.Problem == TelegramProblem.FileReferenceExpired && renewals < ReferenceRenewals)
            {
                // The reference expired: the message is read again and the same part is asked with the new reference.
                renewals++;
                var renewed = await ReadMessageAsync(message.Peer, message.MessageId, intent, token).ConfigureAwait(false)
                    ?? throw new TelegramException(TelegramProblem.MessageMissing, "MESSAGE_DELETED");
                // Only a new reference to the same document continues; a replaced file or a channel that became protected does not.
                if (renewed.Protected)
                    throw new TelegramException(TelegramProblem.Forbidden, "PROTECTED");
                if (renewed.File.DocumentId != file.DocumentId || renewed.File.Size != size)
                    throw new TelegramException(TelegramProblem.Other, "FILE_CHANGED");
                file = renewed.File;
                continue;
            }

            if (bytes.Length == 0)
                break;
            await stream.WriteAsync(bytes, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
            offset += bytes.Length;
            var elapsed = (session.Clock.GetUtcNow() - started).TotalSeconds;
            events.TryWrite(new ItemProgress(offset, size, elapsed > 0 ? (long)((offset - startOffset) / elapsed) : null, null));
            if (bytes.Length < ChunkSize)
                break;
        }

        if (offset != size)
            throw new TelegramException(TelegramProblem.Other, "SIZE_MISMATCH");
    }
}
