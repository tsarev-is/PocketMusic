using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.InternetRadio;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.Recommendations.Control;

namespace PocketMusic.Core.Sync;

/// <summary>
/// What a remote control needs of the rest of the app. It is asked for at the first use: those parts need the player themselves.
/// </summary>
public sealed record RemoteParts(DeviceSync Sync, SyncMoments Moments, SyncSwitches Switches, PodcastStore Podcasts, INetworkStatus Network, AppPresence Presence, TimeProvider Time);

/// <summary>
/// The player of the app: its own one or, when the owner chose so, the one of a paired device. Every part of the app that plays something plays it there.
/// </summary>
/// <remarks>
/// The other device, called the computer below, has the queue and does everything with it. Here is the picture of it that it tells, with the numbers of the tracks of this
/// library. When the connection ends the picture stays, the computer plays on, and the connection is tried again. From a computer it is the same with a phone.
/// </remarks>
public sealed class RemotePlayback : ILocalPlayer
{
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan PictureLimit = TimeSpan.FromSeconds(1);

    // How long a command waits for a connection that is being made again.
    private static readonly TimeSpan ReturnLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan[] Pauses = [TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(20)];

    // With the app closed the connection is not looked for all day.
    private static readonly TimeSpan HiddenLimit = TimeSpan.FromMinutes(10);

    // The computer writes down what a sync has brought for a while after the phone is done.
    private static readonly TimeSpan ReceivedLimit = TimeSpan.FromMinutes(2);

    // Music that is still not there so long after a sync does not come.
    private static readonly TimeSpan SettledLimit = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ReceivedAsk = TimeSpan.FromSeconds(2);

    // A track that is not in the library here is shown as a preview with such a name.
    private const string Unknown = "remote:";

    private readonly ILocalPlayer _local;
    private readonly Lazy<RemoteParts> _parts;
    private readonly PlaybackChoices _choices;
    private readonly Action<Action> _post;
    private readonly ILogger<RemotePlayback> _logger;
    private readonly SemaphoreSlim _choosing = new(1, 1);
    private CancellationTokenSource _choice = new();
    private Session? _session;
    private (string Type, string? Title, string Id)? _list;

    // The address of a preview is known only to the screen that started it.
    private PreviewItem? _preview;

    /// <summary>
    /// Initializes a new instance of the <see cref="RemotePlayback"/> class.
    /// </summary>
    /// <param name="local">
    /// The player of the phone.
    /// </param>
    /// <param name="parts">
    /// The parts it needs once a computer is chosen.
    /// </param>
    /// <param name="choices">
    /// The order of what the owner chooses to play.
    /// </param>
    /// <param name="post">
    /// Runs something on the thread of the player: at once when it is called there.
    /// </param>
    /// <param name="logger">
    /// Logger.
    /// </param>
    public RemotePlayback(ILocalPlayer local, Func<RemoteParts> parts, PlaybackChoices choices, Action<Action> post, ILogger<RemotePlayback> logger)
    {
        (_local, _choices, _post, _logger) = (local, choices, post, logger);
        _parts = new(() => Connect(parts()));
        local.StateChanged += (_, state) =>
        {
            if (_session is null)
                StateChanged?.Invoke(this, state);
        };
        local.Message += (_, message) => Message?.Invoke(this, message);
    }

    /// <inheritdoc/>
    public event EventHandler<PlaybackState>? StateChanged;

    /// <inheritdoc/>
    public event EventHandler<PlaybackMessage>? Message;

    /// <summary>
    /// Raised on the thread of the player when another device was chosen, answers or does not, or has another volume.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Raised on the thread of the player when a paired device can be reached now or cannot any more.
    /// </summary>
    public event Action? DevicesChanged;

    /// <summary>
    /// Raised on the thread of the player when the chosen device plays from another place, in milliseconds.
    /// </summary>
    public event Action<long>? Sought;

    /// <summary>
    /// Gets the player of the phone itself.
    /// </summary>
    public ILocalPlayer Local => _local;

    /// <summary>
    /// Gets the computer that plays; <see langword="null"/> while the phone does.
    /// </summary>
    public SyncDevice? Chosen => _session?.Device;

    /// <summary>
    /// Gets the computer that was asked and has not taken the music yet.
    /// </summary>
    public SyncDevice? Asked { get; private set; }

    /// <summary>
    /// Gets whether the chosen computer answers.
    /// </summary>
    public bool IsReachable => _session?.Channel is not null;

    /// <summary>
    /// Gets whether the other device was not chosen by the owner, but is shown and controlled because it plays.
    /// </summary>
    public bool IsFollowing => _session is { IsFollowed: true };

    /// <summary>
    /// Gets when the chosen device was given a command from here, by the clock of the app; zero for never.
    /// </summary>
    internal long CommandedAt => _session?.CommandedAt ?? 0;

    /// <summary>
    /// Gets the volume of the chosen computer, from 0 to 1.
    /// </summary>
    public double Volume => _session?.Volume ?? 0;

    /// <inheritdoc/>
    public PlaybackState State => _session?.State ?? _local.State;

    /// <inheritdoc/>
    public long PositionMs => _session?.PositionMs ?? _local.PositionMs;

    /// <summary>
    /// Reads the devices that can play instead of this one: for a phone its computers, for a computer its phones.
    /// </summary>
    /// <returns>
    /// The devices.
    /// </returns>
    public async Task<IReadOnlyList<SyncDevice>> DevicesAsync() => await _parts.Value.Sync.DevicesAsync().ConfigureAwait(false) ?? [];

    /// <summary>
    /// Tells whether a device may answer. A computer is called when it is chosen; a phone must have called first.
    /// </summary>
    /// <param name="device">
    /// The device.
    /// </param>
    /// <returns>
    /// Whether it is worth a try.
    /// </returns>
    public bool CanReach(SyncDevice device) => device.IsComputer || (Chosen?.Id == device.Id ? IsReachable : _parts.Value.Sync.IsOffered(device.Id));

    private RemoteParts Connect(RemoteParts parts)
    {
        parts.Sync.OffersChanged += () => _post(() => DevicesChanged?.Invoke());
        return parts;
    }

    /// <summary>
    /// Moves the music to another device: it goes on there at the same place.
    /// </summary>
    /// <param name="id">
    /// The computer, or <see langword="null"/> for the phone itself.
    /// </param>
    /// <param name="goesOn">
    /// Whether music that comes back to the phone goes on sounding there.
    /// </param>
    /// <returns>
    /// Whether that device is the player now. When it is not, the former one goes on.
    /// </returns>
    public async Task<bool> ChooseAsync(string? id, bool goesOn = true)
    {
        // The last word counts: one that still waits for its computer gives up.
        CancellationTokenSource mine = new();
        await Interlocked.Exchange(ref _choice, mine).CancelAsync().ConfigureAwait(false);
        await _choosing.WaitAsync().ConfigureAwait(false);
        try
        {
            if (id == _session?.Device.Id)
            {
                // Now it is the word of the owner.
                _session?.IsFollowed = false;
                return true;
            }

            var isThere = id is not null ? await GoAsync(id, _session, mine.Token).ConfigureAwait(false)
                : _session is not { } former || await BackAsync(former, goesOn).ConfigureAwait(false);
            // Whoever asked finds the device in its place.
            await SettledAsync().ConfigureAwait(false);
            return isThere;
        }
        catch (OperationCanceledException) when (mine.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            Ask(null);
            _choosing.Release();
        }
    }

    /// <summary>
    /// Shows and controls the player of a device that plays while this one is silent. No music moves, and nothing is said when it does not succeed.
    /// </summary>
    /// <param name="id">
    /// The device.
    /// </param>
    /// <param name="token">
    /// Gives it up.
    /// </param>
    /// <returns>
    /// Whether it is controlled from here now.
    /// </returns>
    internal async Task<bool> FollowAsync(string id, CancellationToken token)
    {
        // A choice of the owner goes first.
        if (!await _choosing.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
            return false;
        var mine = CancellationTokenSource.CreateLinkedTokenSource(token);
        Interlocked.Exchange(ref _choice, mine);
        try
        {
            if (_session is not null || (await DevicesAsync().ConfigureAwait(false)).FirstOrDefault(device => device.Id == id) is not { } device)
                return false;
            var session = new Session(device, _parts.Value.Time, _local.State) { IsFollowed = true };
            _ = RunAsync(session);
            var isTaken = false;
            try
            {
                await session.Told.Task.WaitAsync(ConnectLimit, mine.Token).ConfigureAwait(false);
                isTaken = Sounds(session.State) && !Sounds(_local.State);
            }
            finally
            {
                if (!isTaken)
                    await session.Over.CancelAsync().ConfigureAwait(false);
            }

            if (!isTaken)
                return false;
            _logger.LogInformation("The other device plays: it is shown here.");
            Take(session);
            await SettledAsync().ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            return false;
        }
        finally
        {
            _choosing.Release();
        }
    }

    /// <summary>
    /// Returns to the player of this device, which stays silent. The other device goes on with what it does.
    /// </summary>
    /// <param name="keep">
    /// Puts the queue of the other device, which has the name given, into the player here.
    /// </param>
    /// <returns>
    /// A task that ends when this device is shown.
    /// </returns>
    internal async Task ReturnAsync(Func<PlaybackSnapshot, string, Task> keep)
    {
        if (!await _choosing.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
            return;
        try
        {
            if (_session is not { } session)
                return;
            if (session.State.Queue.Current is not null && !Sounds(_local.State))
                await keep(WholeOf(session), session.Device.Name).ConfigureAwait(false);
            End(session);
            await SettledAsync().ConfigureAwait(false);
        }
        finally
        {
            _choosing.Release();
        }
    }

    /// <summary>
    /// Ends the remote control at once. The computer plays on; nothing changes here.
    /// </summary>
    public void Leave()
    {
        if (_session is { } session)
            End(session);
    }

    /// <summary>
    /// Sets the volume of the chosen computer.
    /// </summary>
    /// <param name="volume">
    /// From 0 to 1.
    /// </param>
    /// <returns>
    /// A task that ends when the computer has it.
    /// </returns>
    public async Task SetVolumeAsync(double volume)
    {
        if (_session is not { } session)
            return;
        var wanted = session.Volume = Math.Clamp(volume, 0, 1);
        _post(() => Changed?.Invoke());
        if (await SendAsync(session, new(0, RemoteAct.Volume) { Volume = wanted }).ConfigureAwait(false) == RemoteOutcome.Done)
            return;
        // The slider goes back to where the volume really is, unless it was moved again.
        _post(() =>
        {
            if (!session.Volume.Equals(wanted))
                return;
            session.Volume = session.ToldVolume;
            Changed?.Invoke();
        });
    }

    private Task SettledAsync()
    {
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _post(settled.SetResult);
        return settled.Task;
    }

    private void Ask(SyncDevice? device) => _post(() =>
    {
        if (Asked == device)
            return;
        Asked = device;
        Changed?.Invoke();
    });

    private void Say(PlaybackMessageKind kind, Session session) => _post(() => Message?.Invoke(this, new(kind, session.Device.Name)));

    // From one device to another the former one is let go of only when the new one has the music.
    private async Task<bool> GoAsync(string id, Session? former, CancellationToken token)
    {
        if ((await DevicesAsync().ConfigureAwait(false)).FirstOrDefault(device => device.Id == id) is not { } device)
            return false;
        Ask(device);
        var session = new Session(device, _parts.Value.Time, _local.State);
        _ = RunAsync(session);
        var isTaken = false;
        try
        {
            return isTaken = await HandOverAsync(session, former, token).ConfigureAwait(false);
        }
        finally
        {
            if ((isTaken ? former : session) is { } ended)
                await ended.Over.CancelAsync().ConfigureAwait(false);
        }
    }

    private async Task<bool> HandOverAsync(Session session, Session? former, CancellationToken token)
    {
        try
        {
            await session.Told.Task.WaitAsync(ConnectLimit, token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Say(PlaybackMessageKind.RemoteLost, session);
            return false;
        }

        if (former is null)
            return await HandOverAsync(session, null, Sounds(_local.State), token).ConfigureAwait(false);

        var carried = new Carried(former.State, former.PositionMs);
        var sounded = Sounds(carried.State);
        if (sounded && IsOnlyThere(carried.State))
        {
            Say(PlaybackMessageKind.RemoteOnly, former);
            return false;
        }

        // Two devices never sound at once: when the former one does not say that it is silent, the music waits on the new one for a press.
        var isSilent = await SilenceAsync(former).ConfigureAwait(false);
        if (!isSilent)
            Say(PlaybackMessageKind.RemoteLost, former);
        var isTaken = false;
        try
        {
            return isTaken = await HandOverAsync(session, HasMusic(carried.State) ? carried : null, sounded && isSilent, token).ConfigureAwait(false);
        }
        finally
        {
            if (!isTaken && sounded && isSilent && session.Unsure is null)
                await ResumeAsync(former).ConfigureAwait(false);
        }
    }

    private async Task<bool> HandOverAsync(Session session, Carried? carried, bool plays, CancellationToken token)
    {
        var here = carried?.State ?? _local.State;
        // Music that sounds there while nothing does here is what the owner wants to control. Otherwise it goes on there where it is here.
        if (plays || !Sounds(session.State) && HasMusic(here))
        {
            var outcome = await GiveAsync(session, carried, plays, token).ConfigureAwait(false);
            if (outcome == RemoteOutcome.Lost && session.Unsure is { } broken)
                outcome = await FindOutAsync(session, broken).ConfigureAwait(false);
            if (outcome != RemoteOutcome.Done)
            {
                // It may sound there by now, and nobody can tell: here it stops, with the queue in its place.
                if (session.Unsure is not null)
                    await _local.Pause().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                Say(MessageOf(outcome), session);
                return false;
            }

            // The computer has the music now: a choice made meanwhile starts from there.
            await _local.RestAsync().ConfigureAwait(false);
            // What the computer told before it took the queue must not be shown for a moment.
            var begun = _parts.Value.Time.GetTimestamp();
            while ((plays && !Sounds(session.State) || !Shows(session, session.State, here)) && _parts.Value.Time.GetElapsedTime(begun) < PictureLimit)
                await Task.Delay(10).ConfigureAwait(false);
        }

        _logger.LogInformation($"The music goes on on a {(session.Device.IsComputer ? "computer" : "phone")}.");
        Take(session);
        return true;
    }

    // The command left and its answer did not come. A device that sounds when it is back is taken for one that has the music: two never sound at once.
    private async Task<RemoteOutcome> FindOutAsync(Session session, SyncChannel broken)
    {
        var time = _parts.Value.Time;
        var begun = time.GetTimestamp();
        long? back = null;
        while (true)
        {
            if (session.Channel is { } channel && channel != broken)
            {
                if (Sounds(session.State))
                    return RemoteOutcome.Done;
                back ??= time.GetTimestamp();
                if (time.GetElapsedTime(back.Value) > PictureLimit)
                {
                    session.Unsure = null;
                    return RemoteOutcome.Lost;
                }
            }
            else if (time.GetElapsedTime(begun) > ConnectLimit)
            {
                return RemoteOutcome.Lost;
            }

            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    // Whether the other device is silent for sure. One that was paused and does not answer now has nothing to end.
    private async Task<bool> SilenceAsync(Session session)
    {
        var sounds = Sounds(session.State);
        return session.Channel is null && !sounds || await SendAsync(session, new(0, RemoteAct.Pause)).ConfigureAwait(false) == RemoteOutcome.Done || !sounds;
    }

    // The music could not leave the other device: it goes on there.
    private async Task ResumeAsync(Session session)
    {
        await SendAsync(session, new(0, RemoteAct.Play)).ConfigureAwait(false);
        // A choice made right after this one asks whether it sounds.
        var begun = _parts.Value.Time.GetTimestamp();
        while (!Sounds(session.State) && _parts.Value.Time.GetElapsedTime(begun) < PictureLimit)
            await Task.Delay(10).ConfigureAwait(false);
    }

    private void Take(Session session) => _post(() =>
    {
        _session = session;
        Changed?.Invoke();
        StateChanged?.Invoke(this, session.State);
    });

    private static bool Shows(Session session, PlaybackState there, PlaybackState here) => here.Radio is { Wanted: true } ? there.Radio is not null
        : here is { Episode: not null, IsPlaying: true } ? there.Episode is not null
        : here.Preview is not null && Sounds(here) ? there.Preview is not null
        : there.Queue.Current?.TrackId == here.Queue.Current?.TrackId && there.Queue.Entries.Length == here.Queue.Entries.Length - (session.Left?.Entries.Count ?? 0);

    // Music this device has no way to go on with: a track or an episode only the other one has.
    private static bool IsOnlyThere(PlaybackState state) => state.Radio is null &&
        (state.Episode is { } episode ? episode.Id.Length == 0 : state.Preview?.Ref.StartsWith(Unknown, StringComparison.Ordinal) == true);

    // A station that is still being reached counts too.
    internal static bool Sounds(PlaybackState state) => state.IsPlaying || state.IsLoading || state.Radio is { Wanted: true };

    internal static bool HasMusic(PlaybackState state) => state.Queue.Current is not null || state.Radio is not null || state.Episode is not null;

    // The queue of the phone, or of the device that was controlled so far, goes to the computer, and with it the station, the episode or the preview over it.
    private async Task<RemoteOutcome> GiveAsync(Session session, Carried? carried, bool plays, CancellationToken token)
    {
        var moments = _parts.Value.Moments;
        var first = carried?.State ?? _local.State;
        // What is on its way from another device was paused there; the phone plays on meanwhile.
        bool IsOn(PlaybackState state) => carried is null ? Sounds(state) : plays;
        // Without its address a preview cannot be opened there.
        if (first.Preview is { } sounding && IsOn(first) && _preview?.Ref != sounding.Ref)
            return RemoteOutcome.Failed;
        _list = first.Queue.Source is { Id: { } list } source ? (source.Type, source.Title, list) : _list;
        if (first.Queue.Current is not null)
        {
            var sent = first.Queue;
            long[] told = [];
            var left = new HashSet<long>();
            async Task<RemoteCommand?> MakeAsync()
            {
                // The place is the one of this moment.
                var state = carried?.State ?? _local.State;
                var position = !state.IsQueueActive ? state.QueuePositionMs : carried?.PositionMs ?? await PositionAsync().ConfigureAwait(false);
                sent = state.Queue;
                if (await moments.TellAsync(new(Without(sent, left), position)).ConfigureAwait(false) is not { } words)
                    return null;
                told = words.Entries;
                return new(0, RemoteAct.GoOn)
                {
                    Queue = words.Queue, Outside = words.Outside, IsOn = state.IsQueueActive && IsOn(state),
                };
            }

            long[] Lacking() => [.. (session.Missing ?? []).Where(i => i >= 0 && i < told.Length).Select(i => told[i])];

            // Only a track of the library here can be brought there: nobody waits for the rest.
            var outcome = await BringAsync(session, MakeAsync, token, () =>
            {
                var lacking = Lacking().ToHashSet();
                return lacking.Count == 0 ? Task.FromResult(true) : moments.CanBringAsync([.. sent.Entries.Where(entry => lacking.Contains(entry.EntryId)).Select(entry => entry.TrackId)]);
            }).ConfigureAwait(false);
            if (outcome == RemoteOutcome.Lacks && Lacking() is { Length: > 0 } still && sent.Current is { } current && !still.Contains(current.EntryId))
            {
                left.UnionWith(still);
                outcome = await MakeAsync().ConfigureAwait(false) is { } rest ? await SendAsync(session, rest).ConfigureAwait(false) : RemoteOutcome.Lacks;
            }

            // What stays behind is kept for the way back; also when the answer got lost and the queue is there all the same.
            var gone = told.ToHashSet();
            left = [.. sent.Entries.Select(entry => entry.EntryId).Where(id => !gone.Contains(id))];
            session.Left = left.Count == 0 ? null : (sent, left);
            if (outcome != RemoteOutcome.Done)
                return outcome;
        }

        var now = carried?.State ?? _local.State;
        if (!IsOn(now))
            return RemoteOutcome.Done;
        if (now.Radio is { Wanted: true } radio)
            return await SendAsync(session, new(0, RemoteAct.StartRadio) { Station = radio.Station, IsOn = true }).ConfigureAwait(false);
        if (now.Episode is { } episode && now.IsPlaying)
        {
            var position = carried?.PositionMs ?? await PositionAsync().ConfigureAwait(false);
            return await StartEpisodeAsync(session, RemoteAct.StartEpisode, episode.Id, PodcastSegment.Continue, position, StaysPlayed(episode, position, true)).ConfigureAwait(false);
        }

        if (now.Preview is null)
            return RemoteOutcome.Done;
        return _preview is { } preview && preview.Ref == now.Preview.Ref
            ? await SendAsync(session, new(0, RemoteAct.StartPreview) { Preview = preview with { Choice = null } }).ConfigureAwait(false) : RemoteOutcome.Failed;
    }

    // An episode that was played before stays so, except for its last minutes: it would begin anew instead of going on there.
    private static bool StaysPlayed(Episode episode, long position, bool plays) =>
        episode.Played && !(plays && (episode.Duration <= 0 || position >= episode.Duration * .95));

    private static PlaybackQueue Without(PlaybackQueue queue, HashSet<long> entries) => entries.Count == 0 ? queue : queue with
    {
        Entries = [.. queue.Entries.Where(entry => !entries.Contains(entry.EntryId))], CurrentIndex = queue.History.Count(entry => !entries.Contains(entry.EntryId)),
    };

    // The queue of the other device with what it did not have: that takes its place again behind the entry it followed.
    private static PlaybackSnapshot WholeOf(Session session)
    {
        var state = session.State;
        var queue = state.Queue;
        var position = state.IsQueueActive ? session.PositionMs : state.QueuePositionMs;
        // Once the owner has cleared the queue there, that is his word for the rest too.
        if (session.Left is not { } left || queue.Current is null || queue.StopAfterCurrent)
            return new(queue, position);
        var given = left.Queue;
        var isSame = queue.Source?.Type == given.Source?.Type && queue.Source?.Title == given.Source?.Title;
        var entries = queue.Entries.ToList();
        var (current, last) = (queue.CurrentIndex, queue.LastEntryId);
        for (var i = 0; i < given.Entries.Length; i++)
        {
            var entry = given.Entries[i];
            var isAhead = i > given.CurrentIndex;
            // As in one player, another list takes the place of the former one, but not of what the owner added by hand.
            if (!left.Entries.Contains(entry.EntryId) || !isSame && !(isAhead && entry.Part == QueuePart.Manual))
                continue;
            var place = -1;
            for (var before = i - 1; before >= 0 && place < 0; before--)
                place = entries.FindLastIndex(e => e.TrackId == given.Entries[before].TrackId && e.Part == given.Entries[before].Part);
            // What was still to be played is not left behind by the tracks that played there meanwhile.
            if (isAhead && (place < 0 || entry.Part == QueuePart.Manual))
                place = Math.Max(place, current);
            entries.Insert(place + 1, entry with { EntryId = ++last });
            if (place < current)
                current++;
        }

        return new(queue with { Entries = [.. entries], CurrentIndex = current, LastEntryId = last }, position);
    }

    private Task<long> PositionAsync()
    {
        var position = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        _post(() => position.TrySetResult(_local.PositionMs));
        return position.Task;
    }

    // The music comes back to the phone at the place where the computer is.
    private async Task<bool> BackAsync(Session session, bool goesOn)
    {
        var (state, position, whole) = (session.State, session.PositionMs, WholeOf(session));
        var sounds = Sounds(state);
        if (goesOn && sounds && IsOnlyThere(state))
        {
            Say(PlaybackMessageKind.RemoteOnly, session);
            return false;
        }

        // Two devices never sound at once: when the other one does not say that it is silent, the music waits here for a press.
        var isSilent = await SilenceAsync(session).ConfigureAwait(false);
        var plays = goesOn && sounds && isSilent;
        if (state.Queue.Current is not null && !await _local.GoOnAsync(whole, plays && state.IsQueueActive).ConfigureAwait(false) && plays && state.IsQueueActive)
        {
            // Its file is out of reach here.
            await ResumeAsync(session).ConfigureAwait(false);
            Say(PlaybackMessageKind.RemoteOnly, session);
            return false;
        }

        // One that stands at its beginning has just ended or has not begun: there is no place to be remembered, and its end is not undone.
        if (state.Episode is { Id.Length: > 0 } episode && (sounds || position > 0) && await _parts.Value.Moments.EpisodeNameAsync(episode.Id).ConfigureAwait(false) is { } name)
            await _parts.Value.Moments.ProgressAsync(name.Feed, name.Guid, position, StaysPlayed(episode, position, plays)).ConfigureAwait(false);
        End(session);
        if (!isSilent)
            Say(PlaybackMessageKind.RemoteLost, session);
        if (plays && state.Radio is { Wanted: true } radio)
            await _local.StartRadio(radio.Station).ConfigureAwait(false);
        else if (plays && state.Episode is { Id.Length: > 0 } here)
            await _local.StartEpisode(here.Id, PodcastSegment.Continue).ConfigureAwait(false);
        return true;
    }

    private void End(Session session)
    {
        session.Over.Cancel();
        _post(() =>
        {
            if (_session != session)
                return;
            _session = null;
            Changed?.Invoke();
            StateChanged?.Invoke(this, _local.State);
        });
    }

    private async Task RunAsync(Session session)
    {
        var (sync, network, presence, time) = (_parts.Value.Sync, _parts.Value.Network, _parts.Value.Presence, _parts.Value.Time);
        var token = session.Over.Token;
        void Visible() => session.Wake();
        void Network(object? sender, EventArgs e)
        {
            // The connection of a network that is gone would be found out only by its silence.
            if (!network.IsConnected)
                session.Drop();
            session.Wake();
        }

        presence.Changed += Visible;
        sync.OffersChanged += Visible;
        network.Changed += Network;
        try
        {
            var lost = time.GetTimestamp();
            for (var tries = 0; !token.IsCancellationRequested; tries++)
            {
                var wasThere = false;
                using (var drop = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    session.Dropping = drop;
                    var failure = await sync.ControlAsync(session.Device.Id, async (channel, peer, stop) =>
                    {
                        wasThere = true;
                        await TalkAsync(session, channel, peer.Id, stop).ConfigureAwait(false);
                    }, drop.Token).ConfigureAwait(false);
                    session.Dropping = null;
                    session.Lose();
                    if (failure == SyncFailure.NotPaired)
                    {
                        End(session);
                        return;
                    }
                }

                if (wasThere)
                {
                    (tries, lost) = (0, time.GetTimestamp());
                    Tell(session);
                }

                var isUsed = presence.IsVisible || time.GetElapsedTime(lost) < HiddenLimit;
                await session.WaitAsync(isUsed ? Pauses[Math.Min(tries, Pauses.Length - 1)] : Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Another device was chosen.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The remote control failed.");
            End(session);
        }
        finally
        {
            presence.Changed -= Visible;
            sync.OffersChanged -= Visible;
            network.Changed -= Network;
            session.Lose();
        }
    }

    // The screens learn that the computer does not answer any more, or does again.
    private void Tell(Session session) => _post(() =>
    {
        session.State = session.State with { Remote = new(session.Device.Name, session.Channel is not null) };
        if (_session != session)
            return;
        Changed?.Invoke();
        StateChanged?.Invoke(this, session.State);
    });

    private async Task TalkAsync(Session session, SyncChannel channel, string peer, CancellationToken token)
    {
        session.Begin(channel);
        while (true)
        {
            var (kind, body) = await channel.ReadAsync(token).ConfigureAwait(false);
            switch (kind)
            {
                case SyncFrame.Sounding:
                    // The phone said it before it learned that it is controlled now.
                    break;
                case SyncFrame.Playing:
                    await HearAsync(session, channel, peer, SyncChannel.Read(body, SyncJson.Default.RemoteState)).ConfigureAwait(false);
                    break;
                case SyncFrame.Answer:
                    var answer = SyncChannel.Read(body, SyncJson.Default.RemoteAnswer);
                    if (session.Waiting.TryRemove(answer.Number, out var waiting))
                    {
                        session.Missing = answer.Missing ?? session.Missing;
                        waiting.TrySetResult(answer.Outcome);
                    }

                    break;
                case SyncFrame.Message:
                    var message = SyncChannel.Read(body, SyncJson.Default.RemoteMessage);
                    // What the computer says about its own screen is not for the phone.
                    if (Enum.IsDefined((PlaybackMessageKind)message.Kind) && (PlaybackMessageKind)message.Kind != PlaybackMessageKind.OutputSwitcherUnavailable)
                    {
                        _post(() =>
                        {
                            if (_session == session)
                                Message?.Invoke(this, new((PlaybackMessageKind)message.Kind, message.Title, UndoToken: message.Undo, Count: message.Count));
                        });
                    }

                    break;
                default:
                    throw new SyncException(SyncFailure.Unexpected);
            }
        }
    }

    // The picture of the player there, in the numbers of this library.
    private async Task HearAsync(Session session, SyncChannel channel, string peer, RemoteState told)
    {
        var came = session.Now;
        var moments = _parts.Value.Moments;
        if (told.Queue is { } queue)
        {
            var numbers = await moments.NumbersAsync(peer, [.. queue.Entries.Select(entry => new RemoteTrack(entry.Uid, entry.Net))], queue.Outside).ConfigureAwait(false);
            var id = await moments.SourceAsync(peer, queue.SourceType, queue.SourceId).ConfigureAwait(false);
            // An album or an artist has another number there; the one that was started from here is known by its title.
            if (id is null && _list is { } list && list.Type == queue.SourceType && list.Title == queue.SourceTitle)
                id = list.Id;
            session.Source = queue.SourceType is { } type ? new(type, id, queue.SourceTitle) : null;
            session.Entries = [.. queue.Entries.Zip(numbers).Where(pair => pair.Second is not null).Select(pair => new QueueEntry(pair.First.Id, pair.Second!.Value,
                Enum.IsDefined((QueuePart)pair.First.Part) ? (QueuePart)pair.First.Part : QueuePart.Source, pair.First.SourceIndex,
                new(pair.First.Surface, pair.First.OfSource ? session.Source?.Id : null, pair.First.ByUser ? PlaybackInitiator.User : PlaybackInitiator.Auto)))];
            session.LastEntry = queue.Entries.Select(entry => entry.Id).DefaultIfEmpty(0).Max();
        }

        var entries = session.Entries;
        var place = -1;
        for (var i = 0; i < entries.Length && place < 0; i++)
        {
            if (entries[i].EntryId == told.Current)
                place = i;
        }

        var issues = told.Broken.Zip(told.Issues).Where(pair => Enum.IsDefined((PlaybackIssue)pair.Second)).ToImmutableDictionary(pair => pair.First, pair => (PlaybackIssue)pair.Second);
        var episode = told.Episode is { } there ? await EpisodeAsync(there).ConfigureAwait(false) : null;
        // A track that is not on the phone plays there all the same: it is shown by its words.
        var isUnknown = place < 0 && told.Current != 0 && told is { Radio: null, Episode: null, Preview: null };
        var local = _local.State;
        var state = new PlaybackState(
            new PlaybackQueue
            {
                Entries = entries, CurrentIndex = place, LastEntryId = session.LastEntry, Source = session.Source, Shuffle = told.Shuffle,
                Repeat = Enum.IsDefined((RepeatMode)told.Repeat) ? (RepeatMode)told.Repeat : RepeatMode.Off, StopAfterCurrent = told.StopsAfter, Autoplay = told.Autoplay,
            },
            told.IsPlaying, told.Position, told.FilesMissing, issues,
            Enum.IsDefined((SleepChoice)told.Sleep) ? new((SleepChoice)told.Sleep, told.SleepLeft is { } left ? TimeSpan.FromMinutes(left) : null) : SleepState.Off,
            local.LoudnessMode, local.Loudness, new(OutputKind.Other, session.Device.Name), told.Undo)
        {
            PassedOver = [.. told.Passed], Skips = told.Skips, LyricsOffsetMs = told.LyricsOffset, IsLoading = told.IsLoading, Episode = episode,
            Radio = told.Radio is { } radio ? new(radio.Station, Enum.IsDefined((RadioStatus)radio.Status) ? (RadioStatus)radio.Status : RadioStatus.OnAir,
                radio.Title is { } title ? new IcyTitle(radio.Artist, title) : null, radio.CanSkip, radio.Wanted) : null,
            QueuePositionMs = told.QueuePosition,
            Preview = told.Preview ?? (isUnknown ? new($"{Unknown}{told.Current}", told.Title ?? "", told.Artist, told.Length > 0 ? told.Length : null) : null),
            Remote = new(session.Device.Name, true),
        };
        _post(() =>
        {
            var wasThere = session.Channel == channel;
            var volume = session.Volume;
            var isMoved = wasThere && state.Queue.Current?.EntryId == session.State.Queue.Current?.EntryId && Math.Abs(told.Position - session.PositionMs) > 1_500;
            // The connection may have ended while this waited for its turn.
            if (!session.Arrive(channel, state, told.Position, came))
                return;
            session.ToldVolume = told.Volume;
            // A volume that was asked for last is not taken back by an older answer.
            if (session.Waiting.IsEmpty)
                session.Volume = told.Volume;
            session.Told.TrySetResult();
            if (_session != session)
                return;
            if (!wasThere || volume != session.Volume)
                Changed?.Invoke();
            StateChanged?.Invoke(this, state);
            if (isMoved)
                Sought?.Invoke(told.Position);
        });
    }

    private async Task<Episode> EpisodeAsync(RemoteEpisode told)
    {
        var parts = _parts.Value;
        if (await parts.Moments.EpisodeAsync(told.Feed, told.Guid).ConfigureAwait(false) is { } id
            && (await parts.Podcasts.EpisodesAsync().ConfigureAwait(false)).FirstOrDefault(episode => episode.Id == id) is { } known)
            return known with { Speed = told.Speed, Played = told.Played ?? known.Played };
        return new("", 0, told.Show, told.Title, 0, told.Duration, new("https://invalid.invalid/"), "", 0, 0, told.Played ?? false, told.Speed, null, false);
    }

    // The music of a command may be only here: then it goes there first, by an ordinary sync, and the command is given again.
    private async Task<RemoteOutcome> BringAsync(Session session, Func<Task<RemoteCommand?>> make, CancellationToken token, Func<Task<bool>>? canCome = null)
    {
        if (await make().ConfigureAwait(false) is not { } command)
            return RemoteOutcome.Lacks;
        var outcome = await SendAsync(session, command).ConfigureAwait(false);
        var (sync, switches, time) = (_parts.Value.Sync, _parts.Value.Switches, _parts.Value.Time);
        if (outcome is not (RemoteOutcome.Lacks or RemoteOutcome.Receives))
            return outcome;
        if (!switches.IsOn(SyncSwitches.Auto(session.Device.Id)) || !switches.IsOn(SyncSwitches.Music(session.Device.Id))
            || canCome is not null && !await canCome().ConfigureAwait(false))
            return RemoteOutcome.Lacks;
        Say(PlaybackMessageKind.RemoteReceives, session);
        var begun = time.GetTimestamp();
        // A phone is asked to begin the sync itself.
        if (!session.Device.IsComputer)
        {
            if (await SendAsync(session, new(0, RemoteAct.Sync)).ConfigureAwait(false) != RemoteOutcome.Done)
                return RemoteOutcome.Lacks;
        }
        else
        {
            SyncFailure failure;
            while ((failure = await sync.QuietAsync(session.Device.Id, token).ConfigureAwait(false)) == SyncFailure.Busy && time.GetElapsedTime(begun) < ReceivedLimit)
                await Task.Delay(ReceivedAsk, time, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (failure != SyncFailure.None)
                return RemoteOutcome.Lacks;
        }

        var quiet = time.GetTimestamp();
        while (outcome is RemoteOutcome.Lacks or RemoteOutcome.Receives && time.GetElapsedTime(quiet) < SettledLimit)
        {
            if (await make().ConfigureAwait(false) is not { } again)
                break;
            outcome = await SendAsync(session, again).ConfigureAwait(false);
            if (outcome == RemoteOutcome.Receives)
                quiet = time.GetTimestamp();
            if (outcome is RemoteOutcome.Lacks or RemoteOutcome.Receives)
                await Task.Delay(ReceivedAsk, time, token).ConfigureAwait(false);
        }

        return outcome == RemoteOutcome.Receives ? RemoteOutcome.Lacks : outcome;
    }

    // Gives a command and waits until it is done there.
    private async Task<RemoteOutcome> SendAsync(Session session, RemoteCommand command)
    {
        session.CommandedAt = session.Now;
        session.Unsure = null;
        if (command.Act == RemoteAct.GoOn)
            session.Missing = null;
        if (session.Channel is null)
        {
            session.Wake();
            await Task.WhenAny(session.Arrival, Task.Delay(ReturnLimit)).ConfigureAwait(false);
        }

        if (session.Channel is not { } channel)
            return RemoteOutcome.Lost;
        // Whether music has begun there can be unknown only after a command that begins it.
        var begins = command is { Act: RemoteAct.GoOn, IsOn: true } or { Act: RemoteAct.StartRadio or RemoteAct.StartEpisode or RemoteAct.StartPreview };
        var outcome = RemoteOutcome.Lost;
        var number = session.Next();
        var answer = new TaskCompletionSource<RemoteOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Waiting[number] = answer;
        try
        {
            await channel.SendAsync(SyncFrame.Command, command with { Number = number }, SyncJson.Default.RemoteCommand, session.Over.Token).ConfigureAwait(false);
            return outcome = await answer.Task.WaitAsync(AnswerLimit).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SyncException or TimeoutException or OperationCanceledException or ObjectDisposedException)
        {
            // One that does not answer is as good as gone: the connection is made anew.
            session.Drop();
            return RemoteOutcome.Lost;
        }
        finally
        {
            session.Waiting.TryRemove(number, out _);
            if (begins && outcome == RemoteOutcome.Lost)
                session.Unsure = channel;
        }
    }

    // A command of the owner: one that did not reach the computer is told.
    private async Task DoAsync(RemoteCommand command) => Report(await SendAsync(_session!, command).ConfigureAwait(false));

    private void Report(RemoteOutcome outcome)
    {
        if (_session is { } session && outcome != RemoteOutcome.Done)
            Say(MessageOf(outcome), session);
    }

    private static PlaybackMessageKind MessageOf(RemoteOutcome outcome) => outcome switch
    {
        RemoteOutcome.Lacks => PlaybackMessageKind.RemoteLacks, RemoteOutcome.Lost => PlaybackMessageKind.RemoteLost, _ => PlaybackMessageKind.RemoteFailed,
    };

    private Task On(Func<Task> local, RemoteAct act, long entry = 0, long value = 0, bool isOn = false, string? text = null) => _session is null ? local()
        : DoAsync(new(0, act) { Entry = entry, Value = value, IsOn = isOn, Text = text });

    private async Task StartAsync(RemoteAct act, QueueContext context)
    {
        var choice = context.Choice ?? _choices.Take();
        if (_choices.IsLate(choice) || _session is not { } session)
            return;
        _list = context.Source.Id is { } id ? (context.Source.Type, context.Source.Title, id) : _list;
        var moments = _parts.Value.Moments;
        var (names, outside) = await moments.NamesAsync(context.TrackIds).ConfigureAwait(false);
        var command = new RemoteCommand(0, act)
        {
            Tracks = names, Outside = outside,
            Context = new(context.Source.Type, await moments.TellSourceAsync(context.Source.Type, context.Source.Id).ConfigureAwait(false), context.Source.Title, context.StartIndex,
                context.Shuffle, context.StartPositionMs, (int)context.Order, context.AsWhole)
            {
                Surface = context.OriginSurface, Indices = context.SourceIndices?.ToArray(), Inserts = context.Inserts?.ToArray(),
            },
        };
        using var later = new CancellationTokenSource();
        void Taken() => later.Cancel();
        _choices.Taken += Taken;
        try
        {
            if (_choices.IsLate(choice))
                return;
            Report(await BringAsync(session, () => Task.FromResult<RemoteCommand?>(command), later.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Something else was chosen meanwhile.
        }
        finally
        {
            _choices.Taken -= Taken;
        }
    }

    private async Task InsertAsync(RemoteAct act, IReadOnlyList<long> trackIds, string? title)
    {
        if (_session is not { } session)
            return;
        var (names, outside) = await _parts.Value.Moments.NamesAsync(trackIds).ConfigureAwait(false);
        Report(await BringAsync(session, () => Task.FromResult<RemoteCommand?>(new(0, act) { Tracks = names, Outside = outside, Text = title }), session.Over.Token).ConfigureAwait(false));
    }

    private async Task<RemoteOutcome> StartEpisodeAsync(Session session, RemoteAct act, string id, PodcastSegment segment, long position, bool isPlayed = false) =>
        await _parts.Value.Moments.EpisodeNameAsync(id).ConfigureAwait(false) is not { } name ? RemoteOutcome.Lacks
            : await SendAsync(session, new(0, act) { Text = name.Feed, Tracks = [new(name.Guid, null)], Entry = position, Value = (long)segment, IsPlayed = isPlayed }).ConfigureAwait(false);

    /// <inheritdoc/>
    public Task PlayContext(QueueContext context) => _session is null ? _local.PlayContext(context) : StartAsync(RemoteAct.Start, context);

    /// <inheritdoc/>
    public Task ReplaceQueue(QueueContext context) => _session is null ? _local.ReplaceQueue(context) : StartAsync(RemoteAct.Replace, context);

    /// <inheritdoc/>
    public Task PlayNext(IReadOnlyList<long> trackIds, string? title = null) => _session is null ? _local.PlayNext(trackIds, title) : InsertAsync(RemoteAct.PlayNext, trackIds, title);

    /// <inheritdoc/>
    public Task AddToEnd(IReadOnlyList<long> trackIds) => _session is null ? _local.AddToEnd(trackIds) : InsertAsync(RemoteAct.AddToEnd, trackIds, null);

    /// <inheritdoc/>
    public Task Remove(long entryId) => On(() => _local.Remove(entryId), RemoteAct.Remove, entryId);

    /// <inheritdoc/>
    public Task MoveUp(long entryId) => On(() => _local.MoveUp(entryId), RemoteAct.MoveUp, entryId);

    /// <inheritdoc/>
    public Task MoveDown(long entryId) => On(() => _local.MoveDown(entryId), RemoteAct.MoveDown, entryId);

    /// <inheritdoc/>
    public Task Move(long entryId, int upcomingIndex)
    {
        if (_session is not { } session)
            return _local.Move(entryId, upcomingIndex);
        var queue = session.State.Queue;
        var place = queue.CurrentIndex + 1 + upcomingIndex;
        return place <= queue.CurrentIndex || place >= queue.Entries.Length ? Task.CompletedTask
            : DoAsync(new(0, RemoteAct.Move) { Entry = entryId, Value = queue.Entries[place].EntryId });
    }

    /// <inheritdoc/>
    public Task Clear() => On(_local.Clear, RemoteAct.Clear);

    /// <inheritdoc/>
    public Task Refill(QueueRefill refill)
    {
        if (_session is null)
            return _local.Refill(refill);
        // The computer goes on with its queue by itself.
        return refill.NextSource is { } next ? DoAsync(new(0, RemoteAct.NextSource) { Context = new(next.Type, next.Id, next.Title, 0, false, 0, 0, false) }) : Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task SetAutoplay(bool enabled) => On(() => _local.SetAutoplay(enabled), RemoteAct.Autoplay, isOn: enabled);

    /// <inheritdoc/>
    public Task JumpTo(long entryId)
    {
        if (_session is not null)
            _choices.Take();
        return On(() => _local.JumpTo(entryId), RemoteAct.Jump, entryId);
    }

    /// <inheritdoc/>
    public Task Next() => On(_local.Next, RemoteAct.Next);

    /// <inheritdoc/>
    public Task SkipForReaction(long entryId) => On(() => _local.SkipForReaction(entryId), RemoteAct.SkipForReaction, entryId);

    /// <inheritdoc/>
    public Task Previous() => On(_local.Previous, RemoteAct.Previous);

    /// <inheritdoc/>
    public Task SeekTo(long positionMs)
    {
        // The bar stays where the finger left it until the computer says so too.
        if (_session is { } session)
        {
            session.Seek(positionMs);
            Sought?.Invoke(session.PositionMs);
        }

        return On(() => _local.SeekTo(positionMs), RemoteAct.Seek, value: positionMs);
    }

    /// <inheritdoc/>
    public Task Play() => On(_local.Play, RemoteAct.Play);

    /// <inheritdoc/>
    public Task Pause() => On(_local.Pause, RemoteAct.Pause);

    /// <inheritdoc/>
    public Task SetShuffle(bool enabled) => On(() => _local.SetShuffle(enabled), RemoteAct.Shuffle, isOn: enabled);

    /// <inheritdoc/>
    public Task CycleRepeat() => On(_local.CycleRepeat, RemoteAct.Repeat);

    /// <summary>
    /// Sets what the chosen device repeats. It knows only the button, which goes from one mode to the next.
    /// </summary>
    /// <param name="mode">
    /// What is repeated.
    /// </param>
    /// <returns>
    /// A task that ends when it is done.
    /// </returns>
    public async Task SetRepeatAsync(RepeatMode mode)
    {
        if (!Enum.IsDefined(mode))
            return;
        for (var queue = State.Queue; queue.Repeat != mode; queue = queue with { Repeat = queue.NextRepeat() })
            await CycleRepeat().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The loudness is a setting of each device.
    /// </remarks>
    public Task SetLoudness(LoudnessMode mode, double preampDb = 0) => _local.SetLoudness(mode, preampDb);

    /// <inheritdoc/>
    public Task SetSleepTimer(SleepChoice choice) => On(() => _local.SetSleepTimer(choice), RemoteAct.Timer, value: (long)choice);

    /// <inheritdoc/>
    public Task CancelSleepTimer() => SetSleepTimer(SleepChoice.Off);

    /// <inheritdoc/>
    public Task ShowOutputSwitcher() => _local.ShowOutputSwitcher();

    /// <inheritdoc/>
    public Task Undo(Guid token) => On(() => _local.Undo(token), RemoteAct.Undo, text: token.ToString());

    /// <inheritdoc/>
    public Task SaveQueueAsPlaylist(string name) => On(() => _local.SaveQueueAsPlaylist(name), RemoteAct.Save, text: name);

    /// <inheritdoc/>
    public Task Rescan() => _local.Rescan();

    /// <inheritdoc/>
    public Task StartPreview(PreviewItem item)
    {
        _preview = item;
        if (_session is null)
            return _local.StartPreview(item);
        var choice = item.Choice ?? _choices.Take();
        return _choices.IsLate(choice) ? Task.CompletedTask : PreviewAsync(new(0, RemoteAct.StartPreview) { Preview = item });
    }

    /// <inheritdoc/>
    public Task ReplacePreviewStream(PreviewItem item)
    {
        _preview = item;
        return _session is null ? _local.ReplacePreviewStream(item) : PreviewAsync(new(0, RemoteAct.ReplacePreview) { Preview = item });
    }

    // The screen that started the preview waits for its end or its failure.
    private async Task PreviewAsync(RemoteCommand command)
    {
        var outcome = await SendAsync(_session!, command).ConfigureAwait(false);
        Report(outcome);
        if (outcome != RemoteOutcome.Done)
            _post(() => Message?.Invoke(this, new(PlaybackMessageKind.PreviewFailed, command.Preview!.Title)));
    }

    /// <inheritdoc/>
    public Task EndPreview(bool restore = true) => On(() => _local.EndPreview(restore), RemoteAct.EndPreview, isOn: restore);

    /// <inheritdoc/>
    public Task StartRadio(RadioStation station)
    {
        if (_session is null)
            return _local.StartRadio(station);
        _choices.Take();
        return DoAsync(new(0, RemoteAct.StartRadio) { Station = station });
    }

    /// <inheritdoc/>
    public Task EndRadio() => On(_local.EndRadio, RemoteAct.EndRadio);

    /// <inheritdoc/>
    public async Task StartEpisode(string id, PodcastSegment segment)
    {
        if (_session is not { } session)
        {
            await _local.StartEpisode(id, segment).ConfigureAwait(false);
            return;
        }

        _choices.Take();
        Report(await StartEpisodeAsync(session, RemoteAct.StartEpisode, id, segment, -1).ConfigureAwait(false));
    }

    /// <inheritdoc/>
    public Task EpisodeSpeed(int tenths) => On(() => _local.EpisodeSpeed(tenths), RemoteAct.EpisodeSpeed, value: tenths);

    /// <inheritdoc/>
    public async Task ResetEpisode(string id)
    {
        await _local.ResetEpisode(id).ConfigureAwait(false);
        if (_session is { } session && session.State.Episode?.Id == id)
            await StartEpisodeAsync(session, RemoteAct.ResetEpisode, id, PodcastSegment.Continue, -1).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The queue of the computer is not one to be replaced by what the devices tell each other.
    /// </remarks>
    public Task<bool> TakeOverAsync(PlaybackSnapshot queue) => _session is null ? _local.TakeOverAsync(queue) : Task.FromResult(false);

    /// <inheritdoc/>
    public Task StopAndClearQueueAsync()
    {
        Leave();
        return _local.StopAndClearQueueAsync();
    }

    /// <inheritdoc/>
    public Task RestAsync() => _local.RestAsync();

    /// <inheritdoc/>
    public Task<bool> GoOnAsync(PlaybackSnapshot queue, bool play) => _local.GoOnAsync(queue, play);

    /// <summary>
    /// What the device that was controlled so far did, on its way to another one.
    /// </summary>
    private sealed record Carried(PlaybackState State, long PositionMs);

    /// <summary>
    /// A chosen computer.
    /// </summary>
    private sealed class Session(SyncDevice device, TimeProvider time, PlaybackState first)
    {
        private readonly SemaphoreSlim _wake = new(0, 1);
        private readonly Lock _gate = new();
        private TaskCompletionSource _arrival = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _number;

        // The connection that is read now; a picture of another one comes too late.
        private SyncChannel? _talking;

        public SyncDevice Device => device;

        public CancellationTokenSource Over { get; } = new();

        // It is controlled because it plays, not because the owner chose it.
        public bool IsFollowed { get; set; }

        public long CommandedAt { get; set; }

        // The first word of the computer.
        public TaskCompletionSource Told { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentDictionary<long, TaskCompletionSource<RemoteOutcome>> Waiting { get; } = [];

        // While the computer answers.
        public volatile SyncChannel? Channel;

        public CancellationTokenSource? Dropping { get; set; }

        public PlaybackState State { get; set; } = PlaybackState.Empty with { LoudnessMode = first.LoudnessMode };

        public ImmutableArray<QueueEntry> Entries { get; set; } = [];

        public QueueSource? Source { get; set; }

        public long LastEntry { get; set; }

        public double Volume { get; set; }

        // The volume the device told last.
        public double ToldVolume { get; set; }

        // What of the last queue the device does not have, by the places in it.
        public int[]? Missing { get; set; }

        // The queue that was given to it and what of it stayed behind.
        public (PlaybackQueue Queue, HashSet<long> Entries)? Left { get; set; }

        // The connection that broke before the device answered whether it plays.
        public SyncChannel? Unsure { get; set; }

        // The position and when it was told.
        public long Place { get; set; }

        public long ToldAt { get; set; }

        public long Now => time.GetTimestamp();

        public long PositionMs => State is { IsPlaying: true, IsLoading: false, Radio: null }
            ? Place + (long)(time.GetElapsedTime(ToldAt).TotalMilliseconds * (State.Episode is { Speed: > 0 } episode ? episode.Speed / 10.0 : 1)) : Place;

        // Completed while the computer answers.
        public Task Arrival
        {
            get
            {
                lock (_gate)
                    return _arrival.Task;
            }
        }

        public long Next() => Interlocked.Increment(ref _number);

        public void Seek(long position)
        {
            (Place, ToldAt) = (Math.Max(0, position), Now);
            State = State with { PositionMs = Place };
        }

        public void Begin(SyncChannel channel)
        {
            lock (_gate)
                _talking = channel;
        }

        // A picture counts only while its connection lives: nothing would tell afterwards that the device is gone.
        public bool Arrive(SyncChannel channel, PlaybackState state, long place, long came)
        {
            lock (_gate)
            {
                if (_talking != channel)
                    return false;
                (State, Place, ToldAt, Channel) = (state, place, came, channel);
                _arrival.TrySetResult();
                return true;
            }
        }

        public void Lose()
        {
            lock (_gate)
            {
                (_talking, Channel) = (null, null);
                if (_arrival.Task.IsCompleted)
                    _arrival = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            foreach (var number in Waiting.Keys)
            {
                if (Waiting.TryRemove(number, out var waiting))
                    waiting.TrySetResult(RemoteOutcome.Lost);
            }
        }

        public void Drop()
        {
            try
            {
                Dropping?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // It has just ended.
            }
        }

        public void Wake()
        {
            lock (_gate)
            {
                if (_wake.CurrentCount == 0)
                    _wake.Release();
            }
        }

        public Task WaitAsync(TimeSpan pause, CancellationToken token) => _wake.WaitAsync(pause, token);
    }
}
