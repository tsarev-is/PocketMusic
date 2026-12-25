using PocketMusic.Core.Playback;

namespace PocketMusic.Core.Sync;

/// <summary>
/// What a talk has brought from the other device.
/// </summary>
/// <param name="Device">
/// The ID of the device.
/// </param>
/// <param name="Name">
/// Its name.
/// </param>
/// <param name="Queue">
/// What it played later than this one, if it did.
/// </param>
/// <param name="PlayedAt">
/// When that was, in the clock of this device.
/// </param>
/// <param name="IsMaking">
/// Whether it is making generated lists.
/// </param>
/// <param name="HasChanges">
/// Whether its library has changed since the last sync of the two.
/// </param>
/// <param name="Waits">
/// Whether something it told is about tracks that are not here yet.
/// </param>
public sealed record SyncTalked(string Device, string Name, PlaybackSnapshot? Queue, long PlayedAt, bool IsMaking, bool HasChanges, bool Waits)
{
    /// <summary>
    /// Whether the last sync of the two left something undone there that can be done now.
    /// </summary>
    public bool WantsSync { get; init; }
}

/// <summary>
/// The short exchange of two paired devices about everything that is no file and no part of the library. Both sides run this same code.
/// </summary>
internal sealed class SyncTalk(SyncChannel channel, bool isHost, SyncMoments moments, SyncPeer peer, string self, SyncMoments.Shares shares, Func<bool> isMaking, TimeProvider time)
{
    // Each round carries some thousand listens; more than this never waits.
    private const int MaxRounds = 500;
    private const int MaxClocks = 20;

    // The other side may be writing down what came before. One that only shows that it is alive must not keep every other device waiting.
    private static readonly TimeSpan WordLimit = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Runs the talk to its end.
    /// </summary>
    /// <param name="token">
    /// Cancels it.
    /// </param>
    /// <returns>
    /// What it brought.
    /// </returns>
    public async Task<SyncTalked> RunAsync(CancellationToken token)
    {
        var ahead = await LimitAsync(limited => isHost ? TellClockAsync(limited) : AskClockAsync(limited), token).ConfigureAwait(false);
        SyncMoments.Heard? found = null;
        var waits = false;
        for (var round = 0; round < MaxRounds; round++)
        {
            var mine = await moments.GreetAsync(peer.Id, self, shares, isMaking()).ConfigureAwait(false);
            var theirs = await LimitAsync(limited => ExchangeAsync(SyncFrame.Greeting, () => Task.FromResult(mine), SyncJson.Default.SyncGreeting, limited), token).ConfigureAwait(false);
            var told = false;
            var news = await LimitAsync(limited => ExchangeAsync(SyncFrame.News, async () =>
            {
                var own = await moments.TellAsync(self, mine, theirs, ahead).ConfigureAwait(false);
                told = own.HasMore;
                return own;
            }, SyncJson.Default.SyncNews, limited), token).ConfigureAwait(false);
            var heard = await moments.HearAsync(peer.Id, self, mine, theirs, news, ahead).ConfigureAwait(false);
            waits |= heard.Waits;
            if (heard.Playback is not null)
                found = heard;
            if (!told && !news.HasMore)
                return new(peer.Id, peer.Name, found?.Playback, found?.UsedAt ?? 0, theirs.IsMaking, theirs.HasChanges, waits) { WantsSync = theirs.WantsSync };
        }

        throw new SyncException(SyncFailure.Unexpected);
    }

    private async Task<T> LimitAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken token)
    {
        using var limit = new CancellationTokenSource(WordLimit, time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(token, limit.Token);
        try
        {
            return await work(both.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && limit.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new SyncException(SyncFailure.Lost, exception);
        }
    }

    // The guest speaks first.
    private async Task<T> ExchangeAsync<T>(SyncFrame kind, Func<Task<T>> own, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, CancellationToken token)
    {
        if (isHost)
        {
            var heard = await channel.ReceiveAsync(kind, type, token).ConfigureAwait(false);
            await channel.SendAsync(kind, await own().ConfigureAwait(false), type, token).ConfigureAwait(false);
            return heard;
        }

        await channel.SendAsync(kind, await own().ConfigureAwait(false), type, token).ConfigureAwait(false);
        return await channel.ReceiveAsync(kind, type, token).ConfigureAwait(false);
    }

    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    // The clock of the host minus the one of the guest, by the quickest of three questions.
    private async Task<long> AskClockAsync(CancellationToken token)
    {
        var (shortest, ahead) = (TimeSpan.MaxValue, 0L);
        for (var i = 0; i < 3; i++)
        {
            var (sent, watch) = (Now, time.GetTimestamp());
            await channel.SendAsync(SyncFrame.Clock, new(0), SyncJson.Default.SyncClock, token).ConfigureAwait(false);
            var there = await channel.ReceiveAsync(SyncFrame.Clock, SyncJson.Default.SyncClock, token).ConfigureAwait(false);
            var way = time.GetElapsedTime(watch);
            if (way < shortest)
                (shortest, ahead) = (way, there.Time - sent - (long)(way.TotalMilliseconds / 2));
        }

        // A difference smaller than what the question can be wrong by is none.
        if (Math.Abs(ahead) <= shortest.TotalMilliseconds / 2 + 1)
            ahead = 0;
        await channel.SendAsync(SyncFrame.Start, new(ahead, null, []), SyncJson.Default.SyncStart, token).ConfigureAwait(false);
        return ahead;
    }

    private async Task<long> TellClockAsync(CancellationToken token)
    {
        for (var asked = 0; asked < MaxClocks; asked++)
        {
            var (kind, body) = await channel.ReadAsync(token).ConfigureAwait(false);
            if (kind == SyncFrame.Start)
                return -SyncChannel.Read(body, SyncJson.Default.SyncStart).Offset;
            if (kind != SyncFrame.Clock)
                throw new SyncException(SyncFailure.Unexpected);
            await channel.SendAsync(SyncFrame.Clock, new(Now), SyncJson.Default.SyncClock, token).ConfigureAwait(false);
        }

        throw new SyncException(SyncFailure.Unexpected);
    }
}
