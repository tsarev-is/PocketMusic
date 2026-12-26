using PocketMusic.Core.InternetRadio;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Sync;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Sync;

/// <summary>
/// A phone that controls the player of a paired computer over a real connection.
/// </summary>
public sealed class RemotePlaybackTests
{
    private SyncPair _pair = null!;
    private CancellationTokenSource _over = null!;
    private FakeLocalPlayer _computer = null!;
    private FakeLocalPlayer _phone = null!;
    private RemotePlayback _remote = null!;
    private RemotePlayback _there = null!;
    private AppPresence _presence = null!;
    private AppPresence _presenceThere = null!;
    private List<PlaybackMessage> _messages = null!;
    private string _id = null!;

    // What the player thread of the phone still has to do, while it is busy.
    private List<Action>? _held;

    // The connections the phone has made, and whether it can make another one.
    private List<Stream> _streams = null!;
    private bool _isCut;

    private SyncSide Host => _pair.Host;

    private SyncSide Guest => _pair.Guest;

    [SetUp]
    public async Task SetUp()
    {
        (_pair, _over, _messages, _streams, _held, _isCut) = (await SyncPair.CreateAsync(), new(), [], [], null, false);
        await Host.PutAsync(("One", 1), ("Two", 2), ("Three", 3));
        await _pair.SyncedAsync();
        _ = Host.Device.StayAsync(_over.Token);
        Host.Device.Dismiss();
        Host.Device.Close();
        await SyncPair.UntilAsync(() => Host.Device.Port != 0);
        (_computer, _phone) = (new(), new());
        var gate = new Lock();
        var gateThere = new Lock();
        _presence = new() { IsVisible = true };
        _presenceThere = new() { IsVisible = true };
        _there = new(_computer, () => new(Host.Device, Host.Moments, new(Host.Settings), Host.Podcasts, new FakeNetwork(), _presenceThere, TimeProvider.System),
            new(), action =>
            {
                lock (gateThere)
                    action();
            }, Host.Library.Log.For<RemotePlayback>());
        new RemoteHost(Host.Device, Host.Moments, new(Host.Settings), _computer, _computer.Inner.Catalogue, Host.Library.Log.For<RemoteHost>(), _there).Start();
        _remote = new(_phone, () => new(Guest.Device, Guest.Moments, new(Guest.Settings), Guest.Podcasts, new FakeNetwork(), _presence, TimeProvider.System),
            new(), action =>
            {
                lock (gate)
                {
                    if (_held is { } held)
                        held.Add(action);
                    else
                        action();
                }
            }, Guest.Library.Log.For<RemotePlayback>());
        _remote.Message += (_, message) => _messages.Add(message);
        _id = (await Guest.Device.DevicesAsync())!.Single().Id;
    }

    [TearDown]
    public async Task TearDown()
    {
        _remote.Leave();
        _there.Leave();
        await _over.CancelAsync();
        await _pair.DisposeAsync();
        _over.Dispose();
    }

    private static QueueContext List(params long[] tracks) => new(new("album", "7", "Album"), tracks);

    private string Logs => string.Join('\n', Guest.Library.Log.Entries.Concat(Host.Library.Log.Entries).TakeLast(12));

    private async Task PlayOnComputerAsync()
    {
        await _remote.PlayContext(List(Guest.Track("One"), Guest.Track("Two"), Guest.Track("Three")));
        await _remote.SeekTo(5_000);
        Assert.That(await _remote.ChooseAsync(_id), Is.True, Logs);
        await SyncPair.UntilAsync(() => _remote.State is { IsPlaying: true, Queue.Entries.Length: 3 });
    }

    [Test]
    public async Task TheMusic_GoesOnOnTheComputer_AndComesBackToTheSamePlace()
    {
        await PlayOnComputerAsync();

        Assert.That(_phone.State.IsPlaying, Is.False, "the phone is silent");
        Assert.That((_computer.State.IsPlaying, _computer.State.Queue.Current!.TrackId), Is.EqualTo((true, Host.Track("One"))));
        Assert.That(_computer.PositionMs, Is.EqualTo(5_000));
        var state = _remote.State;
        Assert.That((state.Queue.Current!.TrackId, state.Remote, state.Output.Name), Is.EqualTo((Guest.Track("One"), new RemoteOutput("Computer", true), "Computer")));
        Assert.That(state.Queue.Source, Is.EqualTo(new QueueSource("album", "7", "Album")), "the album that was started here is still the one that plays");

        await _remote.Next();
        await SyncPair.UntilAsync(() => _remote.State.Queue.Current!.TrackId == Guest.Track("Two"));
        await _remote.SeekTo(42_000);
        await SyncPair.UntilAsync(() => _computer.PositionMs == 42_000);

        Assert.That(await _remote.ChooseAsync(null), Is.True);
        Assert.That(_computer.State.IsPlaying, Is.False, "the computer is silent");
        Assert.That((_phone.State.IsPlaying, _phone.State.Queue.Current!.TrackId, _remote.State.Remote), Is.EqualTo((true, Guest.Track("Two"), (RemoteOutput?)null)));
        Assert.That(_phone.PositionMs, Is.InRange(42_000, 50_000));
    }

    [Test]
    public async Task EveryButton_IsPressedOnTheComputer()
    {
        await PlayOnComputerAsync();
        var (one, two, three) = (Guest.Track("One"), Guest.Track("Two"), Guest.Track("Three"));

        await _remote.Pause();
        await SyncPair.UntilAsync(() => !_remote.State.IsPlaying);
        Assert.That(_computer.State.IsPlaying, Is.False);
        await _remote.Play();
        await SyncPair.UntilAsync(() => _remote.State.IsPlaying);
        await _remote.SetShuffle(true);
        await _remote.SetShuffle(false);
        await _remote.CycleRepeat();
        await SyncPair.UntilAsync(() => _remote.State.Queue is { Shuffle: false, Repeat: RepeatMode.All });
        await _remote.Move(_remote.State.Queue.Entries[2].EntryId, 0);
        await SyncPair.UntilAsync(() => _remote.State.Queue.Entries.Select(e => e.TrackId).SequenceEqual([one, three, two]));
        await _remote.Remove(_remote.State.Queue.Entries[2].EntryId);
        await SyncPair.UntilAsync(() => _remote.State.Queue.Entries.Length == 2);
        await _remote.Undo(_remote.State.UndoToken!.Value);
        await SyncPair.UntilAsync(() => _remote.State.Queue.Entries.Length == 3);
        await _remote.PlayNext([two], "Two");
        await SyncPair.UntilAsync(() => _remote.State.Queue.Entries.Length == 4 && _remote.State.Queue.Entries[1].TrackId == two);
        await _remote.JumpTo(_remote.State.Queue.Entries[3].EntryId);
        await SyncPair.UntilAsync(() => _remote.State.Queue.CurrentIndex == 3);
        await _remote.SetSleepTimer(SleepChoice.Minutes30);
        await SyncPair.UntilAsync(() => _remote.State.Sleep.Choice == SleepChoice.Minutes30);
        await _remote.SetVolumeAsync(0.4);
        Assert.That((_computer.Volume, _remote.Volume), Is.EqualTo((0.4, 0.4)));
        await _computer.SetVolumeAsync(0.7);
        await SyncPair.UntilAsync(() => Math.Abs(_remote.Volume - 0.7) < 0.001);
        await _remote.PlayContext(List(three, one) with { StartIndex = 1 });
        await SyncPair.UntilAsync(() => _remote.State.Queue.Entries.Length == 2 && _remote.State.Queue.CurrentIndex == 1);

        Assert.That(_phone.Inner.Calls.Count(call => call.StartsWith("PlayContext", StringComparison.Ordinal)), Is.EqualTo(1), "the phone itself plays nothing");
        Assert.That(_messages.Select(m => m.Kind), Has.None.AnyOf(PlaybackMessageKind.RemoteLost, PlaybackMessageKind.RemoteFailed, PlaybackMessageKind.RemoteLacks), Logs);
    }

    [Test]
    public async Task MusicThatPlaysOnTheComputer_IsOnlyControlled()
    {
        await _computer.PlayContext(List(Host.Track("Three"), Host.Track("One")));
        await _phone.PlayContext(List(Guest.Track("Two")));
        await _phone.Pause();

        Assert.That(await _remote.ChooseAsync(_id), Is.True, Logs);

        Assert.That((_computer.State.IsPlaying, _remote.State.IsPlaying, _remote.State.Queue.Current!.TrackId), Is.EqualTo((true, true, Guest.Track("Three"))));
    }

    [Test]
    public async Task MusicThatIsOnlyOnThePhone_GoesToTheComputerFirst()
    {
        await PlayOnComputerAsync();
        await Guest.PutAsync(("New", 9));

        await _remote.PlayContext(List(Guest.Track("New"))).WaitAsync(TimeSpan.FromSeconds(60));

        await SyncPair.UntilAsync(() => _remote.State.Queue.Current!.TrackId == Guest.Track("New"));
        Assert.That(_computer.State.Queue.Current!.TrackId, Is.EqualTo(Host.Track("New")));
        Assert.That(_messages.Select(m => m.Kind), Does.Contain(PlaybackMessageKind.RemoteReceives));
    }

    [Test]
    public async Task ALostConnection_IsShown_AndComesBack_WhileTheComputerPlaysOn()
    {
        var streams = new List<Stream>();
        Guest.Wrap = stream =>
        {
            streams.Add(stream);
            return stream;
        };
        await PlayOnComputerAsync();
        var seen = new List<bool>();
        _remote.StateChanged += (_, state) => seen.Add(state.Remote is { IsReachable: true });

        await streams[^1].DisposeAsync();

        await SyncPair.UntilAsync(() => seen.Contains(false));
        Assert.That((_computer.State.IsPlaying, _phone.State.IsPlaying), Is.EqualTo((true, false)));
        await SyncPair.UntilAsync(() => _remote.IsReachable);
        await _remote.Pause();
        Assert.That(_computer.State.IsPlaying, Is.False);
    }

    [Test]
    public async Task AComputerThatIsOff_LeavesTheMusicOnThePhone()
    {
        await _remote.PlayContext(List(Guest.Track("One")));
        await _over.CancelAsync();
        Host.Device.Dispose();

        Assert.That(await _remote.ChooseAsync(_id).WaitAsync(TimeSpan.FromSeconds(20)), Is.False);

        Assert.That((_phone.State.IsPlaying, _remote.State.Remote, _remote.Asked), Is.EqualTo((true, (RemoteOutput?)null, (SyncDevice?)null)));
        Assert.That(_messages.Single(m => m.Kind == PlaybackMessageKind.RemoteLost).Title, Is.EqualTo("Computer"));
    }

    [Test]
    public async Task AStation_PlaysThereAndComesBackToo()
    {
        await PlayOnComputerAsync();
        await _remote.StartRadio(new(RadioSource.Url, null, "Station", "https://radio.example/live") { Codec = "MP3" });
        await SyncPair.UntilAsync(() => _remote.State.Radio is not null);

        Assert.That((_remote.State.Radio!.Station.Name, _computer.State.Radio!.Station.Codec, _phone.State.Radio), Is.EqualTo(("Station", "MP3", (RadioInfo?)null)));
        Assert.That(await _remote.ChooseAsync(null), Is.True);
        Assert.That((_phone.State.Radio?.Station.Name, _computer.State.Radio?.Wanted), Is.EqualTo(("Station", (bool?)false)));
    }

    [Test]
    public async Task AForgottenComputer_IsNotControlledAnyMore()
    {
        await PlayOnComputerAsync();

        await Guest.Device.ForgetAsync(_id);

        await SyncPair.UntilAsync(() => _remote.Chosen is null);
        Assert.That(_remote.State, Is.SameAs(_phone.State));
        Assert.That(_computer.State.IsPlaying, Is.True);
    }

    /// <summary>
    /// The queue engine of the app with everything a device has around it.
    /// </summary>
    private async Task<string> OfferedAsync()
    {
        new RemoteHost(Guest.Device, Guest.Moments, new(Guest.Settings), _phone, _phone.Inner.Catalogue, Guest.Library.Log.For<RemoteHost>(), _remote).Start();
        _ = new RemoteOffers(Guest.Device, _remote, _presence, new FakeNetwork(), TimeProvider.System, Guest.Library.Log.For<RemoteOffers>()).RunAsync(_over.Token);
        var phone = (await _there.DevicesAsync()).Single();
        await SyncPair.UntilAsync(() => _there.CanReach(phone));
        return phone.Id;
    }

    [Test]
    public async Task TheComputer_GivesTheMusicToThePhone_ControlsIt_AndTakesItBack()
    {
        var phone = await OfferedAsync();
        await _computer.PlayContext(List(Host.Track("One"), Host.Track("Two"), Host.Track("Three")));
        await _computer.SeekTo(7_000);

        Assert.That(await _there.ChooseAsync(phone), Is.True, Logs);
        Assert.That((_computer.State.IsPlaying, _phone.State.IsPlaying, _phone.State.Queue.Current!.TrackId), Is.EqualTo((false, true, Guest.Track("One"))));
        Assert.That(_phone.PositionMs, Is.EqualTo(7_000));
        Assert.That(_there.Chosen!.IsComputer, Is.False);
        await _there.Next();
        await SyncPair.UntilAsync(() => _there.State.Queue.Current!.TrackId == Host.Track("Two"));
        await _there.SetVolumeAsync(0.3);
        Assert.That(_phone.Volume, Is.EqualTo(0.3));

        Assert.That(await _there.ChooseAsync(null), Is.True);
        Assert.That((_computer.State.IsPlaying, _computer.State.Queue.Current!.TrackId, _phone.State.IsPlaying), Is.EqualTo((true, Host.Track("Two"), false)));
        await SyncPair.UntilAsync(() => Host.Device.IsOffered(phone));
    }

    [Test]
    public async Task TheComputer_TakesThePhoneThatControlsIt()
    {
        var phone = await OfferedAsync();
        await PlayOnComputerAsync();

        Assert.That(await _there.ChooseAsync(phone), Is.True, Logs);

        await SyncPair.UntilAsync(() => _remote.Chosen is null);
        Assert.That((_phone.State.IsPlaying, _computer.State.IsPlaying, _there.State.IsPlaying), Is.EqualTo((true, false, true)));
        Assert.That(await _remote.ChooseAsync(_id), Is.True, "and back again from the phone");
        await SyncPair.UntilAsync(() => _there.Chosen is null);
        Assert.That((_phone.State.IsPlaying, _computer.State.IsPlaying), Is.EqualTo((false, true)));
    }

    [Test]
    public async Task ThePhoneNobodyUses_IsNotWithinReach_AndTracksOnlyTheComputerHasAreBroughtToIt()
    {
        var phone = await OfferedAsync();
        _presence.IsVisible = false;
        await SyncPair.UntilAsync(() => !Host.Device.IsOffered(phone));
        _presence.IsVisible = true;
        await SyncPair.UntilAsync(() => Host.Device.IsOffered(phone));

        await Host.PutAsync(("New", 4));
        await _computer.PlayContext(List(Host.Track("New")));
        Assert.That(await _there.ChooseAsync(phone), Is.True, Logs);
        Assert.That((_phone.State.IsPlaying, _phone.State.Queue.Current!.TrackId), Is.EqualTo((true, Guest.Track("New"))));
    }

    // Both devices are in use, as one player.
    private async Task<string> TogetherAsync()
    {
        foreach (var (side, remote, presence) in new[] { (Host, _there, _presenceThere), (Guest, _remote, _presence) })
        {
            var link = new DeviceLink(side.Device, side.Moments, new(side.Settings), remote, remote, new PlaybackSnapshotStore(side.Library.Writer, side.Time,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PlaybackSnapshotStore>.Instance), new(side.Library.Writer), side.Playing, presence, new FakeNetwork(), side.Time,
                side.Library.Log.For<DeviceLink>());
            _ = new RemoteFollow(side.Device, remote, link, new(side.Settings), presence, TimeProvider.System, side.Library.Log.For<RemoteFollow>()).RunAsync(_over.Token);
        }

        return await OfferedAsync();
    }

    [Test]
    public async Task ThePhone_ShowsAndControlsTheComputerThatPlays_InsteadOfItsOwnQueue()
    {
        await _phone.PlayContext(List(Guest.Track("Three")));
        await _phone.Pause();
        await _computer.PlayContext(List(Host.Track("One"), Host.Track("Two")));

        await TogetherAsync();

        await SyncPair.UntilAsync(() => _remote.Chosen?.Id == _id);
        Assert.That((_remote.IsFollowing, _remote.State.IsPlaying, _remote.State.Queue.Current!.TrackId), Is.EqualTo((true, true, Guest.Track("One"))));
        await _remote.Next();
        Assert.That((_computer.State.Queue.Current!.TrackId, _computer.State.IsPlaying, _phone.State.IsPlaying), Is.EqualTo((Host.Track("Two"), true, false)));

        // What is paused from here goes on there, also a little later.
        await _remote.Pause();
        await Task.Delay(TimeSpan.FromSeconds(4));
        await _remote.Play();
        await SyncPair.UntilAsync(() => _remote.State.IsPlaying);
        Assert.That((_computer.State.IsPlaying, _phone.State.IsPlaying), Is.EqualTo((true, false)));

        Assert.That(await _remote.ChooseAsync(null), Is.True);
        Assert.That((_phone.State.IsPlaying, _phone.State.Queue.Current!.TrackId, _computer.State.IsPlaying), Is.EqualTo((true, Guest.Track("Two"), false)));
        await SyncPair.UntilAsync(() => _there.IsFollowing);
        Assert.That((_there.State.IsPlaying, _there.State.Queue.Current!.TrackId, _remote.Chosen), Is.EqualTo((true, Host.Track("Two"), (SyncDevice?)null)));
        Assert.That(_messages, Is.Empty, Logs);
    }

    [Test]
    public async Task MusicThatIsPausedOnTheComputer_GoesOnFromTheSamePlace_WhereItIsStarted()
    {
        await _phone.PlayContext(List(Guest.Track("Three")));
        await _phone.Pause();
        await TogetherAsync();
        await _computer.PlayContext(List(Host.Track("One"), Host.Track("Two")));
        await SyncPair.UntilAsync(() => _remote.IsFollowing);
        await _computer.SeekTo(33_000);
        await _computer.Next();
        await _computer.SeekTo(21_000);

        await _computer.Pause();
        await SyncPair.UntilAsync(() => _remote.Chosen is null);

        Assert.That((_phone.State.IsPlaying, _phone.State.Queue.Current!.TrackId, _phone.PositionMs), Is.EqualTo((false, Guest.Track("Two"), 21_000L)));
        await _remote.Play();
        Assert.That((_phone.State.IsPlaying, _computer.State.IsPlaying), Is.EqualTo((true, false)));
        await SyncPair.UntilAsync(() => _there.IsFollowing);
    }

    [Test]
    public async Task TwoDevices_NeverPlayAtOnce_TheLaterStartCounts()
    {
        _presence.IsVisible = false;
        await _phone.PlayContext(List(Guest.Track("Three")));
        _presence.IsVisible = true;
        _presenceThere.IsVisible = false;
        await TogetherAsync();
        await Task.Delay(300);
        Assert.That((_phone.State.IsPlaying, _there.Chosen), Is.EqualTo((true, (SyncDevice?)null)), "a hidden window does not follow");

        await _computer.PlayContext(List(Host.Track("One")));

        await SyncPair.UntilAsync(() => !_phone.State.IsPlaying);
        Assert.That(_computer.State.IsPlaying, Is.True);
        await SyncPair.UntilAsync(() => _remote.IsFollowing);
        Assert.That(_remote.State.Queue.Current!.TrackId, Is.EqualTo(Guest.Track("One")));

        // The phone was put away; the computer goes on, and a new start on the phone ends it.
        _remote.Leave();
        await _phone.Play();
        await SyncPair.UntilAsync(() => !_computer.State.IsPlaying);
        Assert.That(_phone.State.IsPlaying, Is.True);
    }

    [Test]
    public async Task DevicesThatDoNotGoOnWithEachOther_StayTwoPlayers()
    {
        await Guest.Settings.SetAsync(SyncSwitches.Playback(_id), false);
        await TogetherAsync();
        await _phone.PlayContext(List(Guest.Track("Three")));
        await _computer.PlayContext(List(Host.Track("One")));

        await Task.Delay(1_000);

        Assert.That((_phone.State.IsPlaying, _computer.State.IsPlaying, _remote.Chosen, _there.Chosen), Is.EqualTo((true, true, (SyncDevice?)null, (SyncDevice?)null)));
    }

    // From now on the connections of the phone can be broken, and stay so when it is wanted.
    private void Watch() => Guest.Wrap = stream =>
    {
        if (_isCut)
            throw new IOException("There is no network.");
        _streams.Add(stream);
        return stream;
    };

    private async Task CutAsync(bool forGood)
    {
        _isCut = forGood;
        await _streams[^1].DisposeAsync();
    }

    private static long[] TracksOf(FakeLocalPlayer player) => [.. player.State.Queue.Entries.Select(entry => entry.TrackId)];

    [Test]
    public async Task WhatTheOwnerAddedByHand_GoesAlong_AlsoWhenOnlyThePhoneHasIt()
    {
        await Guest.PutAsync(("New", 9));
        await _remote.PlayContext(List(Guest.Track("One")));
        await _remote.AddToEnd([Guest.Track("New")]);

        Assert.That(await _remote.ChooseAsync(_id).WaitAsync(TimeSpan.FromSeconds(60)), Is.True, Logs);
        Assert.That(TracksOf(_computer), Is.EqualTo(new[] { Host.Track("One"), Host.Track("New") }));

        Assert.That(await _remote.ChooseAsync(null), Is.True);
        Assert.That(TracksOf(_phone), Is.EqualTo(new[] { Guest.Track("One"), Guest.Track("New") }));
    }

    [Test]
    public async Task WhatCannotBeBroughtToTheComputer_IsBackInTheQueueOnThePhone()
    {
        await Guest.Settings.SetAsync(SyncSwitches.Music(_id), false);
        await Guest.PutAsync(("New", 9));
        await _remote.PlayContext(List(Guest.Track("One"), Guest.Track("Two")));
        await _remote.PlayNext([Guest.Track("New")]);

        Assert.That(await _remote.ChooseAsync(_id), Is.True, Logs);
        Assert.That((_computer.State.IsPlaying, TracksOf(_computer).Length), Is.EqualTo((true, 2)));

        Assert.That(await _remote.ChooseAsync(null), Is.True);
        Assert.That(TracksOf(_phone), Is.EqualTo(new[] { Guest.Track("One"), Guest.Track("New"), Guest.Track("Two") }));
        Assert.That(_phone.State.Queue.Current!.TrackId, Is.EqualTo(Guest.Track("One")));
    }

    [Test]
    public async Task AnEpisodeThatEndedThere_StaysPlayedHere()
    {
        foreach (var (side, player) in new[] { (Host, _computer), (Guest, _phone) })
        {
            await side.Podcasts.ImportAsync([new("Show", new Uri("https://example.com/feed"))]);
            await side.DoAsync($"""
                INSERT INTO podcast_episode(id, podcast_id, guid, title, published_at, duration_ms, enclosure_url, mime, size, description, explicit)
                SELECT '{side.Name}', id, 'one', 'Episode', 1, 240000, 'https://example.com/one.mp3', 'audio/mpeg', 1, '', 0 FROM podcast
                """);
            player.Podcasts = player.Inner.Engine.Podcasts = side.Podcasts;
        }

        await PlayOnComputerAsync();
        await _remote.StartEpisode("Phone", PodcastSegment.New);
        await SyncPair.UntilAsync(() => _remote.State is { Episode.Id: "Phone", IsPlaying: true });
        _computer.Inner.Engine.OnEnded();
        await SyncPair.UntilAsync(() => _remote.State is { Episode: not null, IsPlaying: false });
        await Guest.Moments.ProgressAsync("https://example.com/feed", "one", 240_000, true);
        await Task.Delay(20);

        Assert.That(await _remote.ChooseAsync(null), Is.True);

        Assert.That(Guest.Library.Count("SELECT played FROM podcast_progress"), Is.EqualTo(1));
    }

    [Test]
    public async Task TakenBackWithoutAConnection_ThePhoneWaitsForAPress()
    {
        Watch();
        await PlayOnComputerAsync();
        await CutAsync(forGood: true);
        await SyncPair.UntilAsync(() => !_remote.IsReachable);

        Assert.That(await _remote.ChooseAsync(null), Is.True);

        Assert.That((_phone.State.IsPlaying, _computer.State.IsPlaying, _phone.State.Queue.Entries.Length), Is.EqualTo((false, true, 3)));
        Assert.That(_messages.Select(m => m.Kind), Does.Contain(PlaybackMessageKind.RemoteLost));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AnAnswerThatIsLost_LeavesOneDevicePlaying(bool forGood)
    {
        Watch();
        await _remote.PlayContext(List(Guest.Track("One"), Guest.Track("Two")));
        _computer.HasGoneOn = () =>
        {
            _computer.HasGoneOn = null;
            return CutAsync(forGood);
        };

        Assert.That(await _remote.ChooseAsync(_id), Is.EqualTo(!forGood), Logs);

        Assert.That((_computer.State.IsPlaying, _phone.State.IsPlaying, _phone.State.Queue.Entries.Length), Is.EqualTo((true, false, 2)));
    }

    [Test]
    public async Task MusicOnlyTheComputerHas_GoesOnThere_WhenThePhoneIsChosen()
    {
        await Host.PutAsync(("Only", 4));
        await _computer.PlayContext(List(Host.Track("Only")));
        Assert.That(await _remote.ChooseAsync(_id), Is.True, Logs);

        Assert.That(await _remote.ChooseAsync(null), Is.False);

        Assert.That((_computer.State.IsPlaying, _phone.State.IsPlaying, _remote.Chosen?.Id), Is.EqualTo((true, false, _id)));
        Assert.That(_messages.Select(m => m.Kind), Is.EqualTo(new[] { PlaybackMessageKind.RemoteOnly }));
    }

    [Test]
    public async Task AFileThatIsGone_KeepsTheMusicWhereItPlays()
    {
        _computer.Inner.Catalogue.Missing.Add(Host.Track("One"));
        await _remote.PlayContext(List(Guest.Track("One"), Guest.Track("Two")));

        Assert.That(await _remote.ChooseAsync(_id), Is.False);
        Assert.That((_phone.State.IsPlaying, _computer.State.IsPlaying, _remote.Chosen), Is.EqualTo((true, false, (SyncDevice?)null)));

        _computer.Inner.Catalogue.Missing.Clear();
        Assert.That(await _remote.ChooseAsync(_id), Is.True, Logs);
        _phone.Inner.Catalogue.Missing.Add(Guest.Track("One"));
        Assert.That(await _remote.ChooseAsync(null), Is.False);
        Assert.That((_phone.State.IsPlaying, _computer.State.IsPlaying, _remote.Chosen?.Id), Is.EqualTo((false, true, _id)));
    }

    [Test]
    public async Task TheTrackUnderAStation_KeepsItsPlace_BothWays()
    {
        await _remote.PlayContext(List(Guest.Track("One")));
        await _remote.SeekTo(120_000);
        await _remote.StartRadio(new(RadioSource.Url, null, "Station", "https://radio.example/live"));

        Assert.That(await _remote.ChooseAsync(_id), Is.True, Logs);
        Assert.That((_computer.State.Radio?.Wanted, _computer.State.QueuePositionMs), Is.EqualTo(((bool?)true, 120_000L)));
        await SyncPair.UntilAsync(() => _remote.State.Radio is not null);
        Assert.That(await _remote.ChooseAsync(null), Is.True);
        await _phone.EndRadio();

        Assert.That(_phone.PositionMs, Is.EqualTo(120_000));
    }

    [Test]
    public async Task TheQueueOfTheComputer_IsKept_AlsoWhileTheAppStillShowsItAsPlaying()
    {
        await _phone.PlayContext(List(Guest.Track("Three")));
        await _phone.Pause();
        await TogetherAsync();
        await _computer.PlayContext(List(Host.Track("One"), Host.Track("Two")));
        await SyncPair.UntilAsync(() => _remote.IsFollowing);
        Guest.Playing.Play(Guest.Track("One"));

        await _computer.Pause();
        await SyncPair.UntilAsync(() => _remote.Chosen is null);

        Assert.That(TracksOf(_phone), Is.EqualTo(new[] { Guest.Track("One"), Guest.Track("Two") }));
    }

    [Test]
    public async Task APhoneThatIsNotSyncedByItself_IsNotSyncedByTheComputerEither()
    {
        var phone = await OfferedAsync();
        await Guest.Settings.SetAsync(SyncSwitches.Auto(_id), false);
        await Host.PutAsync(("New", 4));
        await _computer.PlayContext(List(Host.Track("New")));

        Assert.That(await _there.ChooseAsync(phone), Is.False);

        Assert.That((_computer.State.IsPlaying, _phone.State.IsPlaying, Guest.Track("New")), Is.EqualTo((true, false, 0L)));
    }

    [Test]
    public async Task ATrackTheComputerDoesNotHave_IsNotReplacedByAnotherOneAtItsPlace()
    {
        await Guest.Settings.SetAsync(SyncSwitches.Music(_id), false);
        await Guest.PutAsync(("New", 9));
        await PlayOnComputerAsync();

        await _remote.PlayContext(List(Guest.Track("Two"), Guest.Track("New")) with { StartIndex = 1, StartPositionMs = 60_000, AsWhole = true });

        Assert.That((_computer.State.Queue.Current!.TrackId, _computer.State.Queue.Entries.Length), Is.EqualTo((Host.Track("One"), 3)));
        Assert.That(_messages.Select(m => m.Kind), Does.Contain(PlaybackMessageKind.RemoteLacks));
    }

    [Test]
    public async Task AComputerThatTakesNoCommand_IsNotShownAsIfItDid()
    {
        await PlayOnComputerAsync();
        await _remote.Pause();
        _computer.IsDeaf = true;

        await _remote.Play();
        await _remote.SetVolumeAsync(0.2);

        Assert.That(_messages.Select(m => m.Kind), Does.Contain(PlaybackMessageKind.RemoteFailed));
        Assert.That(_remote.Volume, Is.EqualTo(1));
    }

    [Test]
    public async Task AnotherDeviceThatIsOff_LeavesTheMusicWhereItIs()
    {
        await using var other = await SyncSide.CreateAsync("Other");
        await SyncPair.Of(other, Guest).SyncedAsync();
        other.Device.Dispose();
        await PlayOnComputerAsync();

        Assert.That(await _remote.ChooseAsync((await _remote.DevicesAsync()).Single(d => d.Id != _id).Id).WaitAsync(TimeSpan.FromSeconds(30)), Is.False);

        Assert.That((_computer.State.IsPlaying, _remote.Chosen?.Id, _remote.State.IsPlaying), Is.EqualTo((true, _id, true)));
    }

    [Test]
    public async Task AStation_GoesFromOneComputerToAnother()
    {
        await using var other = await SyncSide.CreateAsync("Other");
        await SyncPair.Of(other, Guest).SyncedAsync();
        _ = other.Device.StayAsync(_over.Token);
        other.Device.Dismiss();
        other.Device.Close();
        await SyncPair.UntilAsync(() => other.Device.Port != 0);
        var player = new FakeLocalPlayer();
        new RemoteHost(other.Device, other.Moments, new(other.Settings), player, player.Inner.Catalogue, other.Library.Log.For<RemoteHost>()).Start();
        await PlayOnComputerAsync();
        await _remote.StartRadio(new(RadioSource.Url, null, "Station", "https://radio.example/live"));
        await SyncPair.UntilAsync(() => _remote.State.Radio is not null);

        Assert.That(await _remote.ChooseAsync((await _remote.DevicesAsync()).Single(d => d.Id != _id).Id), Is.True, Logs);

        Assert.That((player.State.Radio?.Station.Name, player.State.Radio?.Wanted, _computer.State.Radio?.Wanted), Is.EqualTo(("Station", (bool?)true, (bool?)false)));
        Assert.That(player.State.Queue.Entries, Has.Length.EqualTo(3));
    }

    [Test]
    public async Task APictureThatWaitedForItsTurn_DoesNotReviveALostConnection()
    {
        Watch();
        await PlayOnComputerAsync();
        var held = _held = [];
        await _computer.SetVolumeAsync(0.5);
        await SyncPair.UntilAsync(() => held.Count > 0);
        await CutAsync(forGood: true);
        await SyncPair.UntilAsync(() => !_remote.IsReachable);
        _held = null;

        foreach (var action in held.ToArray())
            action();

        // The word of the loss may come only after them.
        await SyncPair.UntilAsync(() => _remote.State.Remote is { IsReachable: false });
        Assert.That(_remote.IsReachable, Is.False);
    }

    [Test]
    public async Task TwoStartsAtTheSameMoment_LeaveOneDevicePlaying()
    {
        Guest.Wrap = stream => new SlowStream(stream);
        await TogetherAsync();
        await Task.Delay(500);

        await Task.WhenAll(_phone.PlayContext(List(Guest.Track("Three"))), _computer.PlayContext(List(Host.Track("One"))));
        await Task.Delay(TimeSpan.FromSeconds(2));

        Assert.That(_phone.State.IsPlaying ^ _computer.State.IsPlaying, Is.True, $"phone {_phone.State.IsPlaying}, computer {_computer.State.IsPlaying}");
    }

    [Test]
    public async Task AQueueThatStopsAfterItsTrack_StopsThereToo()
    {
        await _remote.PlayContext(List(Guest.Track("One"), Guest.Track("Two")));
        await _remote.CycleRepeat();
        await _remote.Clear();

        Assert.That(await _remote.ChooseAsync(_id), Is.True, Logs);

        Assert.That(_computer.State.Queue, Has.Property(nameof(PlaybackQueue.StopAfterCurrent)).True);
    }

    [Test]
    public async Task APreview_GoesOnOnTheComputer()
    {
        await _remote.StartPreview(new("preview", "https://example.com/sound", new Dictionary<string, string>(), "Preview", null, 60_000));

        Assert.That(await _remote.ChooseAsync(_id), Is.True, Logs);

        Assert.That((_computer.State.Preview?.Ref, _computer.State.IsPlaying, _phone.State.IsPlaying), Is.EqualTo(("preview", true, false)));
    }

    [Test]
    public async Task TheRepeatThatIsAskedFor_IsSet_AndAStopLeavesTheQueueOnThePhone()
    {
        await PlayOnComputerAsync();

        await _remote.SetRepeatAsync(RepeatMode.One);
        Assert.That(_computer.State.Queue.Repeat, Is.EqualTo(RepeatMode.One));

        Assert.That(await _remote.ChooseAsync(null, goesOn: false), Is.True);
        Assert.That((_computer.State.IsPlaying, _phone.State.IsPlaying, _phone.State.Queue.Entries.Length), Is.EqualTo((false, false, 3)));
    }

    // A network that takes its time in both directions.
    private sealed class SlowStream(Stream inner) : Stream
    {
        private static readonly TimeSpan Transit = TimeSpan.FromMilliseconds(100);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            await Task.Delay(Transit, cancellationToken);
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Transit, cancellationToken);
            await inner.WriteAsync(buffer, cancellationToken);
        }

        protected override void Dispose(bool disposing) => inner.Dispose();
    }

    internal sealed class FakeLocalPlayer : IControlledPlayer
    {
        public CoordinatorPlayback Inner { get; } = new();

        // Runs when a queue from another device is here, before that is answered.
        public Func<Task>? HasGoneOn { get; set; }

        // The system does not let the app play or change the volume.
        public bool IsDeaf { get; set; }

        public Core.Podcasts.PodcastStore? Podcasts { get; set; }

        public event EventHandler<PlaybackState>? StateChanged
        {
            add => Inner.StateChanged += value;
            remove => Inner.StateChanged -= value;
        }

        public event EventHandler<PlaybackMessage>? Message
        {
            add => Inner.Message += value;
            remove => Inner.Message -= value;
        }

        public event Action? Moved;

        public PlaybackState State => Inner.State;

        public long PositionMs => Inner.PositionMs;

        public double Volume { get; private set; } = 1;

        public Task SetVolumeAsync(double volume)
        {
            if (IsDeaf)
                throw new InvalidOperationException("The system did not take the volume.");
            Volume = volume;
            Moved?.Invoke();
            return Task.CompletedTask;
        }

        public Task<(PlaybackState State, long PositionMs)> ReadAsync() => Task.FromResult((Inner.State, Inner.PositionMs));

        public Task RestAsync()
        {
            Inner.Engine.Rest();
            return Task.CompletedTask;
        }

        public async Task<bool> GoOnAsync(PlaybackSnapshot queue, bool play)
        {
            var isTaken = Inner.Engine.GoOn(queue, play);
            if (HasGoneOn is { } act)
                await act();
            return isTaken;
        }

        public Task<bool> TakeOverAsync(PlaybackSnapshot queue) => Task.FromResult(Inner.Engine.TakeOver(queue));

        public Task StopAndClearQueueAsync()
        {
            Inner.Engine.Reset();
            return Task.CompletedTask;
        }

        public Task SeekTo(long positionMs)
        {
            Inner.SeekTo(positionMs);
            Moved?.Invoke();
            return Task.CompletedTask;
        }

        public Task PlayContext(QueueContext context) => Inner.PlayContext(context);

        public Task ReplaceQueue(QueueContext context) => Inner.ReplaceQueue(context);

        public Task PlayNext(IReadOnlyList<long> trackIds, string? title = null) => Inner.PlayNext(trackIds, title);

        public Task AddToEnd(IReadOnlyList<long> trackIds) => Inner.AddToEnd(trackIds);

        public Task Remove(long entryId) => Inner.Remove(entryId);

        public Task MoveUp(long entryId) => Inner.MoveUp(entryId);

        public Task MoveDown(long entryId) => Inner.MoveDown(entryId);

        public Task Move(long entryId, int upcomingIndex) => Inner.Move(entryId, upcomingIndex);

        public Task Clear() => Inner.Clear();

        public Task Refill(QueueRefill refill) => Inner.Refill(refill);

        public Task SetAutoplay(bool enabled) => Inner.SetAutoplay(enabled);

        public Task JumpTo(long entryId) => Inner.JumpTo(entryId);

        public Task Next() => Inner.Next();

        public Task SkipForReaction(long entryId) => Inner.SkipForReaction(entryId);

        public Task Previous() => Inner.Previous();

        public Task Play() => IsDeaf ? Task.CompletedTask : Inner.Play();

        public Task Pause() => Inner.Pause();

        public Task SetShuffle(bool enabled) => Inner.SetShuffle(enabled);

        public Task CycleRepeat() => Inner.CycleRepeat();

        public Task SetLoudness(LoudnessMode mode, double preampDb = 0) => Inner.SetLoudness(mode, preampDb);

        public Task SetSleepTimer(SleepChoice choice) => Inner.SetSleepTimer(choice);

        public Task CancelSleepTimer() => Inner.CancelSleepTimer();

        public Task ShowOutputSwitcher() => Inner.ShowOutputSwitcher();

        public Task Undo(Guid token) => Inner.Undo(token);

        public Task SaveQueueAsPlaylist(string name) => Inner.SaveQueueAsPlaylist(name);

        public Task Rescan() => Inner.Rescan();

        public Task StartPreview(PreviewItem item) => Inner.StartPreview(item);

        public Task ReplacePreviewStream(PreviewItem item) => Inner.ReplacePreviewStream(item);

        public Task EndPreview(bool restore = true) => Inner.EndPreview(restore);

        public Task StartRadio(RadioStation station) => Inner.StartRadio(station);

        public Task EndRadio() => Inner.EndRadio();

        public async Task StartEpisode(string id, PodcastSegment segment)
        {
            await Inner.StartEpisode(id, segment);
            if (Podcasts is { } store)
                Inner.Engine.StartEpisode((await store.EpisodesAsync()).Single(episode => episode.Id == id));
        }

        public Task ResetEpisode(string id) => Inner.ResetEpisode(id);

        public Task EpisodeSpeed(int tenths) => Inner.EpisodeSpeed(tenths);
    }
}
