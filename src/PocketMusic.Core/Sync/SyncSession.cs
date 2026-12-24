using PocketMusic.Core.Library.Import;

namespace PocketMusic.Core.Sync;

/// <summary>
/// What a sync is doing.
/// </summary>
public enum SyncPhase
{
    /// <summary>
    /// Nothing.
    /// </summary>
    Idle,

    /// <summary>
    /// The computer listens, the phone looks for it.
    /// </summary>
    Waiting,

    /// <summary>
    /// The two libraries are read and compared.
    /// </summary>
    Comparing,

    /// <summary>
    /// The owner is asked about the removals on this device.
    /// </summary>
    Question,

    /// <summary>
    /// The other device asks about removals there.
    /// </summary>
    QuestionThere,

    /// <summary>
    /// Files go over.
    /// </summary>
    Copying,

    /// <summary>
    /// Everything else is written into the library.
    /// </summary>
    Applying,

    /// <summary>
    /// It is over, with a result.
    /// </summary>
    Done,

    /// <summary>
    /// It ended without a result.
    /// </summary>
    Stopped,
}

/// <summary>
/// What an owner is asked about: what would leave this device because it was removed on the other one.
/// </summary>
/// <param name="Tracks">
/// The names of the tracks that would go to the trash.
/// </param>
/// <param name="Playlists">
/// The names of the playlists that would be deleted.
/// </param>
public sealed record SyncQuestion(IReadOnlyList<string> Tracks, IReadOnlyList<string> Playlists);

/// <summary>
/// One sync over an open connection. Both sides run this same code; the host only goes first where somebody has to.
/// </summary>
internal sealed class SyncSession(SyncChannel channel, bool isHost, SyncLibrary library, string peer, Action<SyncPhase, int, int, string?> report,
    Func<SyncQuestion, CancellationToken, Task<SyncDecision>> ask)
{
    // So few that also names of the greatest length fit into one message.
    private const int TracksInPart = 200;
    private const int PlaylistsInPart = 50;
    private const int EntriesInPart = 20_000;
    private const int MaxParts = 5000;

    // A clock that differs from the one of the last sync by more was set anew.
    private const long SetClock = 60_000;

    // Host clock minus guest clock.
    private long _offset;

    // What the plan's times differ by from the clock of this device.
    private long Shift => isHost ? 0 : _offset;

    /// <summary>
    /// Runs the sync to its end.
    /// </summary>
    /// <param name="token">
    /// Cancels it: what has arrived stays, the rest comes the next time.
    /// </param>
    /// <returns>
    /// What it did here.
    /// </returns>
    public async Task<SyncResult> RunAsync(CancellationToken token)
    {
        report(SyncPhase.Comparing, 0, 0, null);
        var agreed = isHost ? await AgreeAsHostAsync(token).ConfigureAwait(false) : await AgreeAsGuestAsync(token).ConfigureAwait(false);
        if (!await library.IsFolderThereAsync().ConfigureAwait(false))
            throw new SyncException(SyncFailure.NoFolder);
        var (own, top) = await library.ReadAsync(peer, agreed.Common, token).ConfigureAwait(false);
        var mine = SyncGuard.Clean(own);
        var theirs = await ExchangeAsync(() => SendListAsync(mine, token), () => ReceiveListAsync(token), token).ConfigureAwait(false);
        await HashAsync(mine, theirs, token).ConfigureAwait(false);
        var (host, guest) = isHost ? (mine, SyncGuard.Shift(theirs, _offset)) : (theirs, SyncGuard.Shift(mine, _offset));
        var terms = new SyncTerms(agreed.Common is null, agreed.Steady, Now: agreed.Now);
        var plan = SyncPlan.Make(host, guest, terms);
        if (plan.Host.Asks || plan.Guest.Asks)
        {
            var (kept, keptThere) = await DecideAsync(mine, isHost ? plan.Host : plan.Guest, isHost ? plan.Guest : plan.Host, token).ConfigureAwait(false);
            report(SyncPhase.Comparing, 0, 0, null);
            if (kept || keptThere)
                plan = SyncPlan.Make(host, guest, terms with { HostKeeps = isHost ? kept : keptThere, GuestKeeps = isHost ? keptThere : kept });
        }

        var (here, there) = isHost ? (plan.Host, plan.Guest) : (plan.Guest, plan.Host);
        var work = new SyncLibrary.Work(peer, top, Shift);
        await library.PrepareAsync(here, work, (done, all) => report(SyncPhase.Applying, done, all, null), token).ConfigureAwait(false);
        var copy = new Copying();
        if (isHost)
        {
            await ServeAsync(there, token).ConfigureAwait(false);
            await FetchAsync(here, copy, token).ConfigureAwait(false);
        }
        else
        {
            await FetchAsync(here, copy, token).ConfigureAwait(false);
            await ServeAsync(there, token).ConfigureAwait(false);
        }

        report(SyncPhase.Applying, 0, 0, null);
        await library.CompleteAsync(here, copy.Tracks, work, (done, all) => report(SyncPhase.Applying, done, all, null), token).ConfigureAwait(false);
        var given = await ExchangeAsync(() => SendReceivedAsync(copy, token), () => ReceiveReceivedAsync(there, token), token).ConfigureAwait(false);
        var pairs = SyncLibrary.PairsAfter(here, copy.Tracks, given, work);
        await FinishAsync(() => library.FinishAsync(peer, agreed.Next, agreed.Common, top, _offset, pairs), token).ConfigureAwait(false);
        var result = new SyncResult(copy.Tracks.Count + work.Restored, work.Changed.Count + work.Others, work.Trashed, copy.Failed.Count + work.Failed)
        {
            NoSpace = copy.NoSpace, FailedTitles = [.. copy.Failed.Take(5)],
        };
        if (result.Failed == 0)
            await library.CleanAsync(peer).ConfigureAwait(false);
        return result;
    }

    // The host writes the end down first. When the last word does not arrive, the two still have the sync before it in common.
    private async Task FinishAsync(Func<Task> write, CancellationToken token)
    {
        if (isHost)
        {
            await channel.ReceiveAsync(SyncFrame.Finished, token).ConfigureAwait(false);
            await write().ConfigureAwait(false);
            await channel.SendAsync(SyncFrame.Finished, token).ConfigureAwait(false);
        }
        else
        {
            await channel.SendAsync(SyncFrame.Finished, token).ConfigureAwait(false);
            await channel.ReceiveAsync(SyncFrame.Finished, token).ConfigureAwait(false);
            await write().ConfigureAwait(false);
        }
    }

    private async Task SendReceivedAsync(Copying copy, CancellationToken token)
    {
        foreach (var part in copy.Tracks.Chunk(5000))
        {
            await channel.SendAsync(SyncFrame.Received, new(part.ToDictionary(p => p.Key, p => p.Value.Uid)), SyncJson.Default.SyncReceived, token).ConfigureAwait(false);
        }

        await channel.SendAsync(SyncFrame.End, token).ConfigureAwait(false);
    }

    // Only what the plan gave away can have arrived there.
    private async Task<Dictionary<long, string>> ReceiveReceivedAsync(SidePlan there, CancellationToken token)
    {
        var given = there.Copies.Select(c => c.Track.Id).ToHashSet();
        var received = new Dictionary<long, string>();
        for (var parts = 0; parts < MaxParts; parts++)
        {
            var (kind, body) = await channel.ReadAsync(token).ConfigureAwait(false);
            if (kind == SyncFrame.End)
                return received;
            if (kind != SyncFrame.Received)
                break;
            foreach (var (track, uid) in SyncChannel.Read(body, SyncJson.Default.SyncReceived).Tracks ?? [])
            {
                if (given.Contains(track) && SyncGuard.IsUid(uid))
                    received[track] = uid;
            }
        }

        throw new SyncException(SyncFailure.Unexpected);
    }

    private long Now => library.Time.GetUtcNow().ToUnixTimeMilliseconds();

    private async Task<SyncBase> AgreeAsGuestAsync(CancellationToken token)
    {
        var shortest = TimeSpan.MaxValue;
        for (var i = 0; i < 3; i++)
        {
            var (sent, watch) = (Now, library.Time.GetTimestamp());
            await channel.SendAsync(SyncFrame.Clock, new(0), SyncJson.Default.SyncClock, token).ConfigureAwait(false);
            var there = await channel.ReceiveAsync(SyncFrame.Clock, SyncJson.Default.SyncClock, token).ConfigureAwait(false);
            var way = library.Time.GetElapsedTime(watch);
            if (way < shortest)
                (shortest, _offset) = (way, there.Time - sent - (long)(way.TotalMilliseconds / 2));
        }

        var memory = await library.RememberAsync(peer).ConfigureAwait(false);
        await channel.SendAsync(SyncFrame.Start, new(_offset, memory.Clock, memory.Finished), SyncJson.Default.SyncStart, token).ConfigureAwait(false);
        var found = await channel.ReceiveAsync(SyncFrame.Base, SyncJson.Default.SyncBase, token).ConfigureAwait(false);
        return (found.Common is null || memory.Finished.Contains(found.Common)) && SyncGuard.IsUid(found.Next) ? found : throw new SyncException(SyncFailure.Unexpected);
    }

    private async Task<SyncBase> AgreeAsHostAsync(CancellationToken token)
    {
        while (true)
        {
            var (kind, body) = await channel.ReadAsync(token).ConfigureAwait(false);
            if (kind == SyncFrame.Clock)
            {
                await channel.SendAsync(SyncFrame.Clock, new(Now), SyncJson.Default.SyncClock, token).ConfigureAwait(false);
                continue;
            }

            if (kind != SyncFrame.Start)
                throw new SyncException(SyncFailure.Unexpected);
            var start = SyncChannel.Read(body, SyncJson.Default.SyncStart);
            _offset = start.Offset;
            var memory = await library.RememberAsync(peer).ConfigureAwait(false);
            var common = memory.Finished.FirstOrDefault(id => start.Finished?.Contains(id) == true);
            var agreed = new SyncBase(common, SyncKeys.Random(16), (memory.Clock ?? start.FormerOffset) is not { } former || Math.Abs(former - _offset) <= SetClock, Now);
            await channel.SendAsync(SyncFrame.Base, agreed, SyncJson.Default.SyncBase, token).ConfigureAwait(false);
            return agreed;
        }
    }

    // One side speaks while the other listens, and only once that one is ready to: a full buffer never stops both, nor looks like a lost connection.
    private async Task<T> ExchangeAsync<T>(Func<Task> send, Func<Task<T>> receive, CancellationToken token)
    {
        if (isHost)
        {
            await channel.ReceiveAsync(SyncFrame.End, token).ConfigureAwait(false);
            await send().ConfigureAwait(false);
            return await receive().ConfigureAwait(false);
        }

        await channel.SendAsync(SyncFrame.End, token).ConfigureAwait(false);
        var received = await receive().ConfigureAwait(false);
        await send().ConfigureAwait(false);
        return received;
    }

    private async Task SendListAsync(SyncList list, CancellationToken token)
    {
        foreach (var tracks in list.Tracks.Chunk(TracksInPart))
            await channel.SendAsync(SyncFrame.List, new() { Tracks = [.. tracks] }, SyncJson.Default.SyncList, token).ConfigureAwait(false);
        foreach (var hidden in list.Hidden.Chunk(5000))
            await channel.SendAsync(SyncFrame.List, new() { Hidden = [.. hidden] }, SyncJson.Default.SyncList, token).ConfigureAwait(false);
        foreach (var marks in list.Marks.Chunk(TracksInPart))
            await channel.SendAsync(SyncFrame.List, new() { Marks = [.. marks] }, SyncJson.Default.SyncList, token).ConfigureAwait(false);
        var part = new SyncList();
        var entries = 0;
        foreach (var playlist in list.Playlists)
        {
            var isMore = false;
            foreach (var tracks in playlist.Tracks.Length == 0 ? [[]] : playlist.Tracks.Chunk(EntriesInPart))
            {
                part.Playlists.Add(playlist with { Tracks = tracks, More = isMore, Description = isMore ? null : playlist.Description });
                isMore = true;
                if ((entries += tracks.Length) < EntriesInPart && part.Playlists.Count < PlaylistsInPart)
                    continue;
                await channel.SendAsync(SyncFrame.List, part, SyncJson.Default.SyncList, token).ConfigureAwait(false);
                (part, entries) = (new(), 0);
            }
        }

        if (part.Playlists.Count > 0)
            await channel.SendAsync(SyncFrame.List, part, SyncJson.Default.SyncList, token).ConfigureAwait(false);
        await channel.SendAsync(SyncFrame.End, token).ConfigureAwait(false);
    }

    private async Task<SyncList> ReceiveListAsync(CancellationToken token)
    {
        var intake = new SyncGuard.Intake();
        for (var parts = 0; parts < MaxParts; parts++)
        {
            var (kind, body) = await channel.ReadAsync(token).ConfigureAwait(false);
            if (kind == SyncFrame.End)
                return SyncGuard.Clean(intake.List);
            if (kind != SyncFrame.List)
                break;
            intake.Add(SyncChannel.Read(body, SyncJson.Default.SyncList), body.Length);
        }

        throw new SyncException(SyncFailure.Unexpected);
    }

    // The files whose hash is on one side only: the same music with other tags has the same audio.
    private async Task HashAsync(SyncList mine, SyncList theirs, CancellationToken token)
    {
        var asked = SyncPlan.Unmatched(mine, theirs);
        var sounds = await library.SoundsAsync(asked, done => report(SyncPhase.Comparing, done, asked.Count, null), token).ConfigureAwait(false);
        Put(mine, sounds);
        Put(theirs, await ExchangeAsync(async () =>
        {
            foreach (var part in sounds.Chunk(5000))
                await channel.SendAsync(SyncFrame.Sounds, part.ToDictionary(), SyncJson.Default.DictionaryInt64String, token).ConfigureAwait(false);
            await channel.SendAsync(SyncFrame.End, token).ConfigureAwait(false);
        }, async () =>
        {
            var known = theirs.Tracks.Select(t => t.Id).ToHashSet();
            var received = new Dictionary<long, string>();
            for (var parts = 0; parts < MaxParts; parts++)
            {
                var (kind, body) = await channel.ReadAsync(token).ConfigureAwait(false);
                if (kind == SyncFrame.End)
                    return received;
                if (kind != SyncFrame.Sounds)
                    break;
                foreach (var (track, sound) in SyncChannel.Read(body, SyncJson.Default.DictionaryInt64String))
                {
                    // One for each track of the list and no more.
                    if (known.Contains(track) && SyncGuard.IsHash(sound))
                        received[track] = sound;
                }
            }

            throw new SyncException(SyncFailure.Unexpected);
        }, token).ConfigureAwait(false));

        static void Put(SyncList list, Dictionary<long, string> sounds)
        {
            foreach (var track in list.Tracks)
            {
                if (sounds.TryGetValue(track.Id, out var sound) && !track.Sounds.Contains(sound))
                    track.Sounds = [.. track.Sounds, sound];
            }
        }
    }

    // Whoever would lose music or playlists asks its own owner; the other side cannot answer for it and only shows that it waits. Each side sends one
    // word: its answer, or that it has nothing to ask.
    private async Task<(bool Kept, bool KeptThere)> DecideAsync(SyncList mine, SidePlan own, SidePlan other, CancellationToken token)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(token);
        // An answer may come as soon as the question is seen.
        var asked = own.Asks ? ask(Named(mine, own), over.Token) : Task.FromResult(SyncDecision.Remove);
        SyncDecision? there = null;
        try
        {
            if (own.Asks)
                report(SyncPhase.Question, 0, 0, null);
            while (!asked.IsCompleted)
            {
                // The other side may end the sync, or be gone, while the question stands here.
                var heard = channel.PeekAsync(token);
                if (await Task.WhenAny(asked, heard).ConfigureAwait(false) == asked)
                    break;
                await heard.ConfigureAwait(false);
                there = there is null ? await HearAsync().ConfigureAwait(false) : throw new SyncException(SyncFailure.Unexpected);
            }

            var decision = await asked.ConfigureAwait(false);
            if (decision == SyncDecision.Cancel)
                throw new SyncException(SyncFailure.Cancelled);
            await channel.SendAsync(SyncFrame.Answer, new(decision), SyncJson.Default.SyncAnswer, token).ConfigureAwait(false);
            if (there is null)
            {
                report(other.Asks ? SyncPhase.QuestionThere : SyncPhase.Comparing, 0, 0, null);
                there = await HearAsync().ConfigureAwait(false);
            }

            return (decision == SyncDecision.Keep, there == SyncDecision.Keep);
        }
        finally
        {
            await over.CancelAsync().ConfigureAwait(false);
        }

        async Task<SyncDecision> HearAsync()
        {
            var said = (await channel.ReceiveAsync(SyncFrame.Answer, SyncJson.Default.SyncAnswer, token).ConfigureAwait(false)).Decision;
            return said is SyncDecision.Remove or SyncDecision.Keep ? said : throw new SyncException(SyncFailure.Unexpected);
        }
    }

    private static SyncQuestion Named(SyncList mine, SidePlan own)
    {
        var (tracks, playlists) = (own.Trash.Select(t => t.Track).ToHashSet(), own.Removals.Select(p => p.Here).ToHashSet(StringComparer.Ordinal));
        return new([.. mine.Tracks.Where(t => tracks.Contains(t.Id)).Select(t => t.Tags.Title ?? "")], [.. mine.Playlists.Where(p => playlists.Contains(p.Uid)).Select(p => p.Name)]);
    }

    private sealed class Copying
    {
        // By the number there.
        public Dictionary<long, SyncLibrary.Taken> Tracks { get; } = [];

        public List<string> Failed { get; } = [];

        public bool NoSpace { get; set; }
    }

    private async Task FetchAsync(SidePlan plan, Copying copy, CancellationToken token)
    {
        var done = 0;
        foreach (var wanted in plan.Copies)
        {
            var title = wanted.Track.Tags.Title;
            report(SyncPhase.Copying, done++, plan.Copies.Count, title);
            if (wanted.Into == 0 && await library.IsHiddenAsync(peer, wanted.Track, sound: null, token).ConfigureAwait(false))
                continue;
            var taken = !copy.NoSpace && await FetchAsync(wanted, copy, token).ConfigureAwait(false);
            if (!taken)
                copy.Failed.Add(title ?? "");
        }

        report(SyncPhase.Copying, done, plan.Copies.Count, null);
        foreach (var album in plan.Copies.Select(c => c.Track).Where(t => t.Cover && copy.Tracks.ContainsKey(t.Id)).GroupBy(t => (t.Tags.Album, t.Tags.AlbumArtist)))
        {
            await channel.SendAsync(SyncFrame.Want, new(album.First().Id, 0, true), SyncJson.Default.SyncWant, token).ConfigureAwait(false);
            var file = await channel.ReceiveAsync(SyncFrame.File, SyncJson.Default.SyncFile, token).ConfigureAwait(false);
            if (file.Size < 0)
                continue;
            using var picture = new MemoryStream();
            await ReceiveAsync(bytes =>
            {
                if (picture.Length + bytes.Length <= AlbumCoverPublisher.MaxCoverBytes)
                    picture.Write(bytes);
                return true;
            }, token).ConfigureAwait(false);
            if (picture.Length == file.Size)
                await library.CoverAsync(picture.ToArray(), [.. album.Select(t => copy.Tracks[t.Id].Track)], token).ConfigureAwait(false);
        }

        await channel.SendAsync(SyncFrame.End, token).ConfigureAwait(false);
    }

    private async Task<bool> FetchAsync(TrackCopy wanted, Copying copy, CancellationToken token)
    {
        var track = wanted.Track;
        try
        {
            if (!library.HasRoom(peer, track))
            {
                copy.NoSpace = true;
                return false;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        var from = library.Received(peer, track);
        await channel.SendAsync(SyncFrame.Want, new(track.Id, from, false), SyncJson.Default.SyncWant, token).ConfigureAwait(false);
        var file = await channel.ReceiveAsync(SyncFrame.File, SyncJson.Default.SyncFile, token).ConfigureAwait(false);
        if (file.Size < 0)
            return false;
        // Another file stands there by now: its bytes are let through and dropped.
        var fits = file.Size == track.Size && (file.Hash is null || file.Hash == track.Files[0]);
        if (!fits)
            library.Discard(peer, track);
        var path = library.PartOf(peer, track);
        FileStream? part = null;
        try
        {
            if (fits)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                part = new(path, FileMode.Append, FileAccess.Write, FileShare.None);
            }

            await ReceiveAsync(bytes =>
            {
                if (part is null || part.Length + bytes.Length > track.Size)
                    return false;
                part.Write(bytes);
                return true;
            }, token).ConfigureAwait(false);
            if (part is null || part.Length != track.Size)
                return false;
        }
        finally
        {
            if (part is not null)
                await part.DisposeAsync().ConfigureAwait(false);
        }

        try
        {
            var (taken, noSpace, isHidden) = await library.TakeAsync(wanted, file, peer, Shift, token).ConfigureAwait(false);
            copy.NoSpace |= noSpace;
            if (taken is null)
                return isHidden;
            copy.Tracks[track.Id] = taken;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // The bytes go on being read after a failure: the connection stays in step, only this file is lost.
    private async Task ReceiveAsync(Func<byte[], bool> write, CancellationToken token)
    {
        var writes = true;
        while (true)
        {
            var (kind, body) = await channel.ReadAsync(token).ConfigureAwait(false);
            if (kind == SyncFrame.End)
                return;
            if (kind != SyncFrame.Data)
                throw new SyncException(SyncFailure.Unexpected);
            try
            {
                writes = writes && write(body);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                writes = false;
            }
        }
    }

    private async Task ServeAsync(SidePlan plan, CancellationToken token)
    {
        var (done, titles) = (0, plan.Copies.ToDictionary(c => c.Track.Id, c => c.Track.Tags.Title));
        report(SyncPhase.Copying, 0, titles.Count, null);
        var buffer = new byte[SyncChannel.MaxData];
        while (true)
        {
            var (kind, body) = await channel.ReadAsync(token).ConfigureAwait(false);
            if (kind == SyncFrame.End)
                return;
            if (kind != SyncFrame.Want)
                throw new SyncException(SyncFailure.Unexpected);
            var want = SyncChannel.Read(body, SyncJson.Default.SyncWant);
            // Only what the plan gives away can be asked for.
            if (want.From < 0 || !titles.TryGetValue(want.Track, out var title))
                throw new SyncException(SyncFailure.Unexpected);
            if (!want.Cover)
                report(SyncPhase.Copying, Math.Min(done++, titles.Count), titles.Count, title);
            var (file, stream) = await library.OpenAsync(want).ConfigureAwait(false);
            await channel.SendAsync(SyncFrame.File, file, SyncJson.Default.SyncFile, token).ConfigureAwait(false);
            if (stream is null)
                continue;
            await using (stream.ConfigureAwait(false))
            {
                try
                {
                    while (await stream.ReadAsync(buffer, token).ConfigureAwait(false) is > 0 and var read)
                        await channel.WriteAsync(SyncFrame.Data, buffer.AsMemory(0, read), token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // The other side sees that bytes are missing.
                }
            }

            await channel.SendAsync(SyncFrame.End, token).ConfigureAwait(false);
        }
    }
}
