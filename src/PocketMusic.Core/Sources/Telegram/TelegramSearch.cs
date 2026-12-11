using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Sources.Telegram;

/// <summary>
/// The results and the downloads of Telegram messages.
/// </summary>
public static class TelegramResults
{
    /// <summary>
    /// A message as a result of «Найти и скачать»: a copy with the artist and the title of its audio attribute (otherwise of its file
    /// name, «теги не распознаны»), an estimated bitrate «≈» and no preview.
    /// </summary>
    /// <param name="audio">
    /// The message.
    /// </param>
    /// <param name="track">
    /// What the message is.
    /// </param>
    /// <returns>
    /// The result.
    /// </returns>
    public static RawResult Raw(TelegramAudio audio, TelegramTrack track) =>
        new(RawKind.Track, SourceIds.Telegram, audio.ReferenceId, track.Title, track.Artist is { } artist ? [artist] : [], null, track.DurationMs,
            track.TagsRecognized ? 0.5 : 0.2)
        {
            Format = new AudioFormat(track.Codec, track.BitrateKbps),
            Url = TelegramReference.Address(audio.Peer, audio.MessageId),
            PageUrl = audio.Link,
            Telegram = audio,
            // The federated search ranks a file copy by its size, its name and whether its tags name the artist and the title.
            SizeBytes = audio.File.Size,
            FilePath = audio.File.FileName,
            FullTags = track.TagsRecognized,
        };

    /// <summary>
    /// The download of a message: the address keeps the chat and the message, so the file is found again when its reference expires;
    /// the provenance gets the channel, the message and its date.
    /// </summary>
    /// <param name="audio">
    /// The message.
    /// </param>
    /// <param name="title">
    /// The title shown in «Загрузки»; the title of the message when <see langword="null"/>.
    /// </param>
    /// <param name="artist">
    /// The artist shown in «Загрузки».
    /// </param>
    /// <returns>
    /// The request; <see langword="null"/> for a file that is not music.
    /// </returns>
    public static DownloadRequest? Request(TelegramAudio audio, string? title = null, string? artist = null)
    {
        if (TelegramFormats.Parse(audio) is not { } track)
            return null;
        return new DownloadRequest(DownloadKind.Track, new DownloadItem(SourceIds.Telegram, audio.ReferenceId,
            TelegramReference.Address(audio.Peer, audio.MessageId), title ?? track.Title, artist ?? track.Artist,
            ExpectedDurationMs: track.DurationMs, ExpectedSize: audio.File.Size, Quality: track.Quality)
        {
            Link = new LinkMetadata(LinkType.Track, Container: track.Extension, Bitrate: track.BitrateKbps, Matched: track.TagsRecognized,
                SourcePage: audio.Link)
            {
                Account = audio.ChatTitle,
                MessageDate = audio.Date.ToUnixTimeMilliseconds(),
            },
        });
    }
}

/// <summary>
/// Telegram in «Найти и скачать»: the selected channels (not more than three at once) and, only when «Глобальный поиск Telegram» is on,
/// the chats of the account (not more than three pages of 50). The answer comes within 8 s; what is cut by the time, the page limit, a
/// wait or a paid continuation is marked as a part of the results. Telegram copies have no preview.
/// </summary>
public sealed class TelegramSearch(TelegramSession session, ILogger<TelegramSearch> logger) : ISearchSource
{
    /// <summary>
    /// The time Telegram has to answer a search.
    /// </summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(8);

    internal const int ParallelChannels = 3;
    internal const int GlobalPages = 3;
    internal const int GlobalPageSize = 50;
    internal const int ChannelLimit = 50;

    /// <inheritdoc/>
    public string Id => SourceIds.Telegram;

    /// <inheritdoc/>
    public string DisplayName => SourceIds.Telegram;

    /// <inheritdoc/>
    public OutboundProvider Provider => OutboundProvider.Telegram;

    /// <inheritdoc/>
    public bool IsEnabled => session.SignedIn;

    /// <inheritdoc/>
    public bool CanPreview => false;

    /// <inheritdoc/>
    // Careful mode: one query as the owner typed it, no Latin variant (Telegram searches Cyrillic itself), so a search sends as few
    // requests as it can.
    public bool PlansOwnVariants => true;

    /// <inheritdoc/>
    // The source keeps its own 8 s; the shared limit only catches a source that does not stop.
    public TimeSpan? SearchTimeout => Budget + TimeSpan.FromSeconds(2);

    /// <inheritdoc/>
    public async IAsyncEnumerable<RawResult> SearchAsync(string query, OutboundIntent intent, [EnumeratorCancellation] CancellationToken token)
    {
        if (intent.Operation is not (OutboundOperation.SourceSearch or OutboundOperation.CopyLookup))
            throw new SourceSearchException(SourceFailure.Disabled);
        await session.Ready.WaitAsync(token).ConfigureAwait(false);
        if (!session.SignedIn)
            throw new SourceSearchException(SourceFailure.Disabled);
        if (session.WaitLeft is { } left)
            throw new SourceSearchException(SourceFailure.Paused) { Wait = left };
        var preferences = session.Preferences;
        // Without selected channels nothing is sent, also when the global search is on: the owner is asked to choose channels first.
        if (preferences.Channels.Count == 0)
            throw new SourceSearchException(SourceFailure.NeedsChannels);

        using var budget = new CancellationTokenSource(Budget, session.Clock);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, budget.Token);
        var output = Channel.CreateUnbounded<RawResult>(new() { SingleReader = true });
        var outcome = new SearchOutcome();
        var work = PumpAsync(query.Trim(), preferences, output.Writer, outcome, lifetime.Token);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            await foreach (var result in output.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (seen.Add(result.Id))
                    yield return result;
            }
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await work.ConfigureAwait(false);
        }

        token.ThrowIfCancellationRequested();
        var timedOut = budget.IsCancellationRequested && !outcome.Finished;
        if (seen.Count == 0 && outcome.Failure == SourceFailure.Disabled)
            throw new SourceSearchException(SourceFailure.Disabled);
        // A cut global search is a part of the results whatever cut it and however many came.
        if (seen.Count == 0 && !outcome.GlobalCut)
        {
            if (outcome.Wait is { } wait)
                throw new SourceSearchException(SourceFailure.Paused) { Wait = wait };
            if (outcome.Failure is { } failure)
                throw new SourceSearchException(failure);
            if (timedOut)
                throw new SourceSearchException(SourceFailure.Unreachable);
        }
        if (timedOut || outcome.Partial || outcome.GlobalCut)
            throw new SourceSearchException(SourceFailure.Partial) { Wait = outcome.Wait };
    }

    private sealed class SearchOutcome
    {
        public volatile bool Finished;
        public volatile bool Partial;
        public volatile bool GlobalCut;
        public TimeSpan? Wait;
        public SourceFailure? Failure;
    }

    private async Task PumpAsync(string query, TelegramPreferences preferences, ChannelWriter<RawResult> output, SearchOutcome outcome,
        CancellationToken token)
    {
        // One journal row for the whole search of the owner.
        var intent = new OutboundIntent(OutboundOperation.TelegramSearch);
        try
        {
            using var slots = new SemaphoreSlim(ParallelChannels, ParallelChannels);
            var channels = preferences.Channels.Select(channel => ChannelAsync(channel, query, intent, slots, output, outcome, token)).ToList();
            var global = preferences.GlobalSearch ? GlobalAsync(query, intent, output, outcome, token) : Task.CompletedTask;
            await Task.WhenAll(channels.Append(global)).ConfigureAwait(false);
            outcome.Finished = !token.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            output.TryComplete();
        }
    }

    private async Task ChannelAsync(TelegramChannel channel, string query, OutboundIntent intent, SemaphoreSlim slots,
        ChannelWriter<RawResult> output, SearchOutcome outcome, CancellationToken token)
    {
        try
        {
            await slots.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            foreach (var filter in new[] { TelegramFilter.Music, TelegramFilter.Document })
            {
                var items = await session.RunAsync(OutboundOperation.TelegramSearch,
                    (wire, stop) => wire.SearchAsync(channel, query, filter, 0, 0, ChannelLimit, stop), token, intent).ConfigureAwait(false);
                Write(items, output);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (TelegramException e)
        {
            Note(e, outcome);
        }
        finally
        {
            slots.Release();
        }
    }

    private async Task GlobalAsync(string query, OutboundIntent intent, ChannelWriter<RawResult> output, SearchOutcome outcome,
        CancellationToken token)
    {
        TelegramGlobalOffset? offset = null;
        try
        {
            for (var page = 0; ; page++)
            {
                if (page == GlobalPages)
                {
                    // The page limit cuts the answer: only what came is shown.
                    outcome.GlobalCut = true;
                    return;
                }
                var current = offset;
                var answer = await session.RunAsync(OutboundOperation.TelegramSearch,
                    (wire, stop) => wire.SearchGlobalAsync(query, current, GlobalPageSize, stop), token, intent).ConfigureAwait(false);
                Write(answer.Items, output);
                if (answer.PaidContinuation)
                {
                    // Telegram offers to go on for Stars: the app never pays and never goes on.
                    outcome.GlobalCut = true;
                    return;
                }
                if (answer.Next is null || answer.Items.Count == 0)
                    return;
                offset = answer.Next;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            outcome.GlobalCut = true;
        }
        catch (TelegramException e)
        {
            Note(e, outcome);
            if (e.Problem is not (TelegramProblem.SessionEnded or TelegramProblem.SignedOut))
                outcome.GlobalCut = true;
        }
    }

    private void Note(TelegramException e, SearchOutcome outcome)
    {
        logger.LogInformation("A Telegram search request ended with {Problem}.", e.Problem);
        switch (e.Problem)
        {
            case TelegramProblem.FloodWait:
                outcome.Partial = true;
                outcome.Wait = e.Wait;
                break;
            case TelegramProblem.ChannelUnavailable:
                break;
            case TelegramProblem.SessionEnded or TelegramProblem.SignedOut:
                outcome.Failure = SourceFailure.Disabled;
                break;
            case TelegramProblem.Unreachable:
                outcome.Partial = true;
                outcome.Failure = SourceFailure.Blocked;
                break;
            default:
                outcome.Partial = true;
                outcome.Failure ??= SourceFailure.Unreachable;
                break;
        }
    }

    private static void Write(IEnumerable<TelegramAudio> items, ChannelWriter<RawResult> output)
    {
        foreach (var item in items)
        {
            if (TelegramFormats.Parse(item) is { Kind: TelegramItemKind.Audio } track)
                output.TryWrite(TelegramResults.Raw(item, track));
        }
    }
}
