using System.Diagnostics;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.InternetRadio;
using PocketMusic.Core.Playback;

namespace PocketMusic.Core.Sync;

/// <summary>
/// The player of this device under the remote control of a paired one: it tells the other device what it does and does what the other one wants.
/// </summary>
public sealed class RemoteHost(DeviceSync sync, SyncMoments moments, SyncSwitches switches, IControlledPlayer player, IPlaybackCatalogue catalogue, ILogger<RemoteHost> logger,
    RemotePlayback? own = null)
{
    // The position runs by itself on the other device; now and then it is told anew.
    private static readonly TimeSpan Often = TimeSpan.FromSeconds(10);

    // The changes of one moment go over together.
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(15);

    // A press on Play that has brought no sound for so long was refused, as the system of a phone does to an app it no longer sees in use.
    private static readonly TimeSpan SoundLimit = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Lets paired devices in from now on.
    /// </summary>
    public void Start() => sync.Remote = ServeAsync;

    private async Task ServeAsync(SyncChannel channel, SyncPeer peer, CancellationToken token)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(token);
        var changed = new SemaphoreSlim(0, 1);
        var gate = new Lock();
        void Signal()
        {
            lock (gate)
            {
                if (changed.CurrentCount == 0)
                    changed.Release();
            }
        }

        void OnState(object? sender, PlaybackState state) => Signal();
        void OnMessage(object? sender, PlaybackMessage message) => _ = SayAsync(channel, message, over.Token);
        logger.LogInformation("Another device controls the player.");
        player.StateChanged += OnState;
        player.Moved += Signal;
        player.Message += OnMessage;
        try
        {
            var telling = TellAsync(channel, changed, over.Token);
            var hearing = HearAsync(channel, peer, over.Token);
            await (await Task.WhenAny(telling, hearing).ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            player.StateChanged -= OnState;
            player.Moved -= Signal;
            player.Message -= OnMessage;
            await over.CancelAsync().ConfigureAwait(false);
            logger.LogInformation("The other device does not control the player any more.");
        }
    }

    private async Task TellAsync(SyncChannel channel, SemaphoreSlim changed, CancellationToken token)
    {
        RemoteState? last = null;
        PlaybackQueue? told = null;
        (long Track, PlaybackTrack? Facts) current = default;
        while (true)
        {
            var (state, position) = await player.ReadAsync().ConfigureAwait(false);
            if (state.Queue.Current is not { } entry)
                current = default;
            else if (current.Track != entry.TrackId)
                current = (entry.TrackId, await Task.Run(() => catalogue.GetTracks([entry.TrackId]).GetValueOrDefault(entry.TrackId), token).ConfigureAwait(false));
            var next = await StateOfAsync(state, position, current.Facts).ConfigureAwait(false);
            if (told is null || told.Entries != state.Queue.Entries || told.Source != state.Queue.Source)
            {
                next = next with { Queue = await QueueOfAsync(state.Queue).ConfigureAwait(false) };
                told = state.Queue;
            }

            if (last is null || next.Queue is not null || !IsSame(last, next) || next.IsPlaying || next.Position != last.Position)
            {
                await channel.SendAsync(SyncFrame.Playing, next, SyncJson.Default.RemoteState, token).ConfigureAwait(false);
                last = next;
            }

            await changed.WaitAsync(state.IsPlaying ? Often : Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            await Task.Delay(Settle, token).ConfigureAwait(false);
        }
    }

    private static bool IsSame(RemoteState a, RemoteState b)
    {
        static byte[] Bytes(RemoteState state) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(state with { Queue = null, Position = 0 }, SyncJson.Default.RemoteState);
        return Bytes(a).AsSpan().SequenceEqual(Bytes(b));
    }

    private async Task<RemoteQueue> QueueOfAsync(PlaybackQueue queue)
    {
        var (names, outside) = await moments.NamesAsync([.. queue.Entries.Select(entry => entry.TrackId)]).ConfigureAwait(false);
        return new([.. queue.Entries.Select((entry, i) => new RemoteEntry(entry.EntryId, names[i].Uid, names[i].Net, (int)entry.Part, entry.SourceIndex,
            entry.EffectiveOrigin.SurfaceType, entry.EffectiveOrigin.InitiatedBy == PlaybackInitiator.User)
        {
            OfSource = SyncMoments.IsOfSource(entry, queue.Source),
        })])
        {
            SourceType = queue.Source?.Type, SourceId = await moments.TellSourceAsync(queue.Source?.Type, queue.Source?.Id).ConfigureAwait(false), SourceTitle = queue.Source?.Title,
            Outside = outside,
        };
    }

    private async Task<RemoteState> StateOfAsync(PlaybackState state, long position, PlaybackTrack? track)
    {
        var broken = state.Unavailable.ToArray();
        return new()
        {
            Current = state.Queue.Current?.EntryId ?? 0, Title = track?.Title, Artist = track?.Artist, Length = track?.DurationMs ?? 0,
            IsPlaying = state.IsPlaying, IsLoading = state.IsLoading, Position = position, QueuePosition = state.QueuePositionMs, Shuffle = state.Queue.Shuffle, Repeat = (int)state.Queue.Repeat,
            StopsAfter = state.Queue.StopAfterCurrent, Autoplay = state.Queue.Autoplay, FilesMissing = state.QueueFilesMissing, Passed = [.. state.PassedOver.Order()],
            Broken = [.. broken.Select(pair => pair.Key)], Issues = [.. broken.Select(pair => (int)pair.Value)],
            Sleep = (int)state.Sleep.Choice, SleepLeft = state.Sleep.Remaining is { } left ? (long)Math.Ceiling(left.TotalMinutes) : null,
            Undo = state.UndoToken, Skips = state.Skips, LyricsOffset = state.LyricsOffsetMs, Volume = player.Volume, Preview = state.Preview,
            Radio = state.Radio is { } radio ? new(radio.Station, (int)radio.Status, radio.CanSkip, radio.Wanted) { Artist = radio.NowPlaying?.Artist, Title = radio.NowPlaying?.Title } : null,
            Episode = state.Episode is { } episode && await moments.EpisodeNameAsync(episode.Id).ConfigureAwait(false) is { } name
                ? new(name.Feed, name.Guid, episode.Show, episode.Title, episode.Duration, episode.Speed) { Played = episode.Played } : null,
        };
    }

    private static async Task SayAsync(SyncChannel channel, PlaybackMessage message, CancellationToken token)
    {
        try
        {
            await channel.SendAsync(SyncFrame.Message, new((int)message.Kind) { Title = message.Title, Undo = message.UndoToken, Count = message.Count },
                SyncJson.Default.RemoteMessage, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SyncException or OperationCanceledException or ObjectDisposedException)
        {
            // The connection is over; the others find it out too.
        }
    }

    private async Task HearAsync(SyncChannel channel, SyncPeer peer, CancellationToken token)
    {
        while (true)
        {
            var (kind, body) = await channel.ReadAsync(token).ConfigureAwait(false);
            if (kind == SyncFrame.End)
                return;
            // One that was on its way when the connection was taken.
            if (kind == SyncFrame.Sounding)
                continue;
            if (kind != SyncFrame.Command)
                throw new SyncException(SyncFailure.Unexpected);
            var command = SyncChannel.Read(body, SyncJson.Default.RemoteCommand);
            RemoteOutcome outcome;
            var missing = new List<int>();
            try
            {
                outcome = await DoAsync(peer.Id, command, missing).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                logger.LogWarning($"A command of the other device failed: {command.Act} ({exception.GetType().Name}).");
                outcome = RemoteOutcome.Failed;
            }

            if (outcome == RemoteOutcome.Lacks && sync.IsSyncing)
                outcome = RemoteOutcome.Receives;
            await channel.SendAsync(SyncFrame.Answer, new(command.Number, outcome) { Missing = missing.Count == 0 ? null : [.. missing] }, SyncJson.Default.RemoteAnswer, token).ConfigureAwait(false);
        }
    }

    private async Task<RemoteOutcome> DoAsync(string peer, RemoteCommand command, List<int> missing)
    {
        // What is to sound here sounds here: this device lets go of the one it controls itself.
        if (command.Act is not (RemoteAct.Pause or RemoteAct.Volume or RemoteAct.Sync))
            own?.Leave();
        switch (command.Act)
        {
            case RemoteAct.GoOn when command.Queue is { } told:
                // Nothing the owner put into the queue is left out in silence: the other device brings it first, or keeps it for the way back.
                var here = await moments.NumbersAsync(peer, [.. told.Entries.Select(entry => new RemoteTrack(entry.Uid, entry.Net))], command.Outside).ConfigureAwait(false);
                missing.AddRange(Enumerable.Range(0, here.Length).Where(i => here[i] is null));
                if (missing.Count > 0)
                    return RemoteOutcome.Lacks;
                return await moments.QueueAsync(peer, told, []).ConfigureAwait(false) is not { } queue ? RemoteOutcome.Lacks
                    : await player.GoOnAsync(queue, command.IsOn).ConfigureAwait(false) ? RemoteOutcome.Done : RemoteOutcome.Failed;
            case RemoteAct.Start or RemoteAct.Replace when command.Context is { } context:
                return await StartAsync(peer, command, context).ConfigureAwait(false);
            case RemoteAct.PlayNext or RemoteAct.AddToEnd:
                var tracks = (await moments.NumbersAsync(peer, command.Tracks, command.Outside).ConfigureAwait(false)).OfType<long>().ToArray();
                if (tracks.Length == 0 || command.Act == RemoteAct.PlayNext && tracks.Length < command.Tracks.Length)
                    return RemoteOutcome.Lacks;
                await (command.Act == RemoteAct.PlayNext ? player.PlayNext(tracks, command.Text) : player.AddToEnd(tracks)).ConfigureAwait(false);
                return RemoteOutcome.Done;
            case RemoteAct.StartEpisode when command.Text is { } feed && command.Tracks is [{ Uid: { } guid }]:
                if (await moments.EpisodeAsync(feed, guid).ConfigureAwait(false) is not { } episode)
                    return RemoteOutcome.Lacks;
                if (command.Entry >= 0)
                    await moments.ProgressAsync(feed, guid, command.Entry, command.IsPlayed).ConfigureAwait(false);
                await player.StartEpisode(episode, (PodcastSegment)command.Value).ConfigureAwait(false);
                // One that is not downloaded may not be allowed to come from the network here.
                return (await player.ReadAsync().ConfigureAwait(false)).State.Episode?.Id == episode ? RemoteOutcome.Done : RemoteOutcome.Failed;
            case RemoteAct.ResetEpisode when command.Text is { } feed && command.Tracks is [{ Uid: { } guid }]:
                if (await moments.EpisodeAsync(feed, guid).ConfigureAwait(false) is not { } known)
                    return RemoteOutcome.Lacks;
                await player.ResetEpisode(known).ConfigureAwait(false);
                return RemoteOutcome.Done;
            // A file of the other device cannot be opened here.
            case RemoteAct.StartPreview or RemoteAct.ReplacePreview when command.Preview is { } preview:
                if (!Uri.TryCreate(preview.StreamUrl, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps)
                    return RemoteOutcome.Failed;
                preview = preview with { Choice = null };
                await (command.Act == RemoteAct.StartPreview ? player.StartPreview(preview) : player.ReplacePreviewStream(preview)).ConfigureAwait(false);
                return RemoteOutcome.Done;
            // Only a phone can begin a sync, and the computer may need music of it or for it.
            case RemoteAct.Sync:
                if (!switches.IsOn(SyncSwitches.Auto(peer)) || !switches.IsOn(SyncSwitches.Music(peer)))
                    return RemoteOutcome.Lacks;
                _ = sync.QuietAsync(peer, CancellationToken.None);
                return RemoteOutcome.Done;
            case RemoteAct.StartRadio when command.Station is { } station:
                await player.StartRadio(station).ConfigureAwait(false);
                // A station that plays on the other device ends there only for one that is opened here.
                return !command.IsOn || (await player.ReadAsync().ConfigureAwait(false)).State.Radio is { Wanted: true } ? RemoteOutcome.Done : RemoteOutcome.Failed;
            case RemoteAct.Play:
                await player.Play().ConfigureAwait(false);
                return await SoundsAsync().ConfigureAwait(false) ? RemoteOutcome.Done : RemoteOutcome.Failed;
        }

        var work = command.Act switch
        {
            RemoteAct.Pause => player.Pause(),
            RemoteAct.Next => player.Next(),
            RemoteAct.Previous => player.Previous(),
            RemoteAct.SkipForReaction => player.SkipForReaction(command.Entry),
            RemoteAct.Seek => player.SeekTo(Math.Max(0, command.Value)),
            RemoteAct.Jump => player.JumpTo(command.Entry),
            RemoteAct.Remove => player.Remove(command.Entry),
            RemoteAct.MoveUp => player.MoveUp(command.Entry),
            RemoteAct.MoveDown => player.MoveDown(command.Entry),
            RemoteAct.Move => MoveAsync(command.Entry, command.Value),
            RemoteAct.Clear => player.Clear(),
            RemoteAct.Autoplay => player.SetAutoplay(command.IsOn),
            RemoteAct.Shuffle => player.SetShuffle(command.IsOn),
            RemoteAct.Repeat => player.CycleRepeat(),
            RemoteAct.Timer when Enum.IsDefined((SleepChoice)command.Value) => player.SetSleepTimer((SleepChoice)command.Value),
            RemoteAct.Undo when Guid.TryParse(command.Text, out var token) => player.Undo(token),
            RemoteAct.Save when command.Text is { Length: > 0 } name => player.SaveQueueAsPlaylist(name),
            RemoteAct.EndRadio => player.EndRadio(),
            RemoteAct.EpisodeSpeed => player.EpisodeSpeed((int)Math.Clamp(command.Value, 5, 30)),
            RemoteAct.EndPreview => player.EndPreview(command.IsOn),
            RemoteAct.NextSource => NextSourceAsync(command),
            RemoteAct.Volume => player.SetVolumeAsync(Math.Clamp(command.Volume, 0, 1)),
            _ => null,
        };
        if (work is null)
            return RemoteOutcome.Failed;
        await work.ConfigureAwait(false);
        return RemoteOutcome.Done;
    }

    private async Task<bool> SoundsAsync()
    {
        for (var begun = Stopwatch.GetTimestamp(); ;)
        {
            var (state, _) = await player.ReadAsync().ConfigureAwait(false);
            if (RemotePlayback.Sounds(state) || !RemotePlayback.HasMusic(state))
                return true;
            if (Stopwatch.GetElapsedTime(begun) > SoundLimit)
                return false;
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    // The place is told by the entry that stands there: the other device may leave out entries it does not have.
    private Task MoveAsync(long entry, long there)
    {
        var queue = player.State.Queue;
        var place = queue.IndexOf(there) - queue.CurrentIndex - 1;
        return place < 0 ? Task.CompletedTask : player.Move(entry, place);
    }

    // The radio goes on without the mood it was started with.
    private Task NextSourceAsync(RemoteCommand command)
    {
        var queue = player.State.Queue;
        return queue.Current is not { } current || command.Context is not { } context ? Task.CompletedTask
            : player.Refill(new(QueuePart.Source, queue.Source, current.EntryId, [], false) { NextSource = new(context.Type, context.Id, context.Title) });
    }

    private async Task<RemoteOutcome> StartAsync(string peer, RemoteCommand command, RemoteContext context)
    {
        var found = await moments.NumbersAsync(peer, command.Tracks, command.Outside).ConfigureAwait(false);
        if (context.Start < 0 || context.Start >= found.Length)
            return RemoteOutcome.Failed;
        // A shuffled list and one that is played from its beginning start with any of their tracks, another one with the one that was chosen: its second is of no other.
        if (context.Shuffle || context is { AsWhole: true, Start: 0, Position: 0 } ? Array.TrueForAll(found, id => id is null) : found[context.Start] is null)
            return RemoteOutcome.Lacks;
        var kept = Enumerable.Range(0, found.Length).Where(i => found[i] is not null).ToArray();
        var places = kept.Select((from, to) => (from, to)).ToDictionary(pair => pair.from, pair => pair.to);
        var list = new QueueContext(new(context.Type, await moments.SourceAsync(peer, context.Type, context.Id).ConfigureAwait(false), context.Title),
            [.. kept.Select(i => found[i]!.Value)], places.TryGetValue(context.Start, out var start) ? start : 0, context.Shuffle,
            found[context.Start] is null ? 0 : Math.Max(0, context.Position), context.Surface,
            [.. kept.Select(i => context.Indices is { } indices && i < indices.Length ? indices[i] : i)], Order: Enum.IsDefined((QueueOrder)context.Order) ? (QueueOrder)context.Order : QueueOrder.Owner,
            Inserts: context.Inserts?.Where(places.ContainsKey).Select(i => places[i]).ToArray()) { AsWhole = context.AsWhole };
        await (command.Act == RemoteAct.Start ? player.PlayContext(list) : player.ReplaceQueue(list)).ConfigureAwait(false);
        return RemoteOutcome.Done;
    }
}
