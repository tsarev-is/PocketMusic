using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Desktop.Playback;

namespace PocketMusic.Tests.Desktop;

public sealed class MpvDeckTests
{
    private readonly FakeTimeProvider _clock = new();
    private Core _core = null!;
    private Log _log = null!;
    private MpvDeck _deck = null!;

    [SetUp]
    public void SetUp()
    {
        _core = new Core(_clock);
        _log = new Log();
        _deck = new MpvDeck(_core, action => action(), _clock) { Observer = _log };
    }

    [TearDown]
    public void TearDown()
    {
        _deck.Dispose();
        _core.Dispose();
    }

    [Test]
    public void TheNextItem_IsGivenOnlyOnceTheFirstIsOpen_AndTakesOverWithoutALoad()
    {
        Open(3);
        Assert.That(_core.Next, Is.Null, "a file that cannot be opened must not start the next one");

        _core.Report(MpvEventKind.Loaded, 1);
        _core.Report(MpvEventKind.Restarted, 1);
        Assert.That(_core.Next, Is.EqualTo("/2.flac"));
        Assert.That(_deck.IsPlaying, Is.True);

        _core.Place = new(1, 24_000, 25_000, _clock.GetTimestamp());
        Assert.That(_deck.DurationMs, Is.EqualTo(25_000));
        _core.Report(MpvEventKind.Started, 2);

        Assert.Multiple(() =>
        {
            Assert.That(_core.Loads, Is.EqualTo(new[] { "/1.flac" }), "the transition is made by the player itself");
            Assert.That(_deck.CurrentIndex, Is.EqualTo(1));
            Assert.That(_log.Lines, Does.Contain("advanced 1 25000 2"));
            Assert.That(_deck.PositionMs, Is.Zero);
        });

        _core.Report(MpvEventKind.Loaded, 2);
        Assert.That(_core.Next, Is.EqualTo("/3.flac"));
    }

    [Test]
    public void AChangeOfTheListBehindThePlayingItem_ChangesWhatFollows()
    {
        Playing(3);

        _deck.RemoveItems(1, 2);
        Assert.That(_core.Next, Is.EqualTo("/3.flac"));

        _deck.Insert(1, [new(9, "/9.flac")]);
        Assert.That(_core.Next, Is.EqualTo("/9.flac"));

        _deck.RepeatOne = true;
        Assert.That(_core.Next, Is.EqualTo("/1.flac"));

        _deck.RepeatOne = false;
        _deck.PauseAtEnd = true;
        Assert.That(_core.Next, Is.Null);
    }

    [Test]
    public void AnItemTakenOutInTheMomentItBegins_IsReplacedByTheRightOne()
    {
        Playing(3);
        var stale = _core.NextId!.Value;
        _deck.RemoveItems(1, 2);

        _core.Report(MpvEventKind.Started, stale);

        Assert.That(_core.Loads[^1], Is.EqualTo("/3.flac"));
        Assert.That(_deck.Current!.EntryId, Is.EqualTo(3));
    }

    [Test]
    public void TheEndOfTheList_EndsOnce_AndTheSleepTimerPausesAtTheEnd()
    {
        Playing(1);
        _core.Report(MpvEventKind.Finished, 1);
        Assert.That(_deck.State, Is.EqualTo(DeckPlayerState.Ended));
        Assert.That(_log.Lines.Count(line => line == "ended"), Is.EqualTo(1));

        _deck.PauseAtEnd = true;
        Playing(2);
        _core.Report(MpvEventKind.Finished, _core.LastId);
        Assert.Multiple(() =>
        {
            Assert.That(_deck.PlayWhenReady, Is.False);
            Assert.That(_log.Lines, Does.Contain("paused at end"));
            Assert.That(_deck.CurrentIndex, Is.Zero);
        });

        _deck.PauseAtEnd = false;
        _deck.Play();
        Assert.That(_core.Loads[^1], Is.EqualTo("/2.flac"), "play goes on with the next one");
    }

    [Test]
    public void ThePosition_IsTheAimOfASeek_ThenRunsBetweenTheReports_AndNotPastASecond()
    {
        Playing(1);
        _core.Place = new(1, 5000, 60_000, _clock.GetTimestamp());
        _clock.Advance(TimeSpan.FromMilliseconds(400));
        Assert.That(_deck.PositionMs, Is.EqualTo(5400));

        _clock.Advance(TimeSpan.FromSeconds(30));
        Assert.That(_deck.PositionMs, Is.EqualTo(6000), "a player that reports nothing does not run on");

        _deck.Seek(0, 40_000);
        Assert.That(_deck.PositionMs, Is.EqualTo(40_000));
        Assert.That(_core.Seeks, Is.EqualTo(new[] { 40_000L }));
        Assert.That(_log.Lines, Does.Contain("sought 6000 40000"));
    }

    [Test]
    public void ASeekInTheMomentTheNextItemBegins_StaysInTheItemTheOwnerSees()
    {
        Playing(2);
        _core.Place = new(1, 58_000, 60_000, _clock.GetTimestamp());
        var next = _core.NextId!.Value;
        _core.Playing = next;

        _deck.Seek(0, 20_000);
        _core.Report(MpvEventKind.Started, next);

        Assert.Multiple(() =>
        {
            Assert.That(_core.Seeks, Is.Empty, "the next item is not moved");
            Assert.That(_core.Loads, Is.EqualTo(new[] { "/1.flac", "/1.flac" }));
            Assert.That(_core.LoadOptions["start"], Is.EqualTo("20.000"));
            Assert.That(_deck.CurrentIndex, Is.Zero, "the late report is about an item that is gone");
            Assert.That(_deck.PositionMs, Is.EqualTo(20_000));
            Assert.That(_log.Lines, Does.Contain("sought 58000 20000").And.None.StartsWith("advanced"));
        });
    }

    [Test]
    public void AFailure_NamesTheItem_AndStopsThePlayer()
    {
        Open(2);
        _core.Report(MpvEventKind.Failed, 1, "unknown format");

        Assert.That(_log.Lines, Does.Contain("failed /1.flac unknown format"));
        Assert.That(_deck.State, Is.EqualTo(DeckPlayerState.Idle));
        Assert.That(_core.Stops, Is.EqualTo(1));
    }

    [Test]
    public void ASavedPlaceWithoutSound_OpensTheItemFromItsBeginning_AndOnlyOnce()
    {
        _deck.SetItems([new(1, "/1.flac")], 0, 40_000);
        Assert.That(_core.LoadOptions["start"], Is.EqualTo("40.000"));

        _core.Report(MpvEventKind.Failed, _core.LastId, "no audio or video data played");
        Assert.That(_core.LoadOptions.ContainsKey("start"), Is.False);
        Assert.That(_log.Lines, Has.None.StartsWith("failed"));

        _core.Report(MpvEventKind.Failed, _core.LastId, "unknown format");
        Assert.That(_log.Lines, Has.Some.StartsWith("failed"));
        Assert.That(_core.Loads, Has.Count.EqualTo(2));
    }

    [Test]
    public void AStreamThatBreaks_SoundsAsFarAsItWasRead_AndFailsThere()
    {
        _deck.SetItems([new(1, "pmnet://track/a"), new(2, "/2.flac")], 0, 40_000);
        _deck.Play();
        Assert.That(_core.LoadOptions["cache"], Is.EqualTo("yes"));
        _core.Report(MpvEventKind.Loaded, _core.LastId);
        _core.Report(MpvEventKind.Restarted, _core.LastId);
        Assert.That(_core.Next, Is.EqualTo("/2.flac"));

        _core.Break("pmnet://track/other");
        Assert.That(_core.Next, Is.EqualTo("/2.flac"), "the stream of another item");
        _core.Break("pmnet://track/a");
        Assert.That(_core.Next, Is.Null, "its end is no end of a track");
        Assert.That(_deck.IsPlaying, Is.True);
        Assert.That(_log.Lines, Has.None.StartsWith("failed"));

        _core.Place = new(_core.LastId, 50_000, 200_000, _clock.GetTimestamp());
        _core.Report(MpvEventKind.Finished, _core.LastId);
        Assert.Multiple(() =>
        {
            Assert.That(_log.Lines, Has.Some.StartsWith("failed pmnet://track/a"));
            Assert.That(_log.Lines, Has.None.StartsWith("advanced").And.None.EqualTo("ended"));
            Assert.That(_core.Loads, Has.Count.EqualTo(1), "it does not begin anew by itself");
            Assert.That(_deck.PositionMs, Is.EqualTo(50_000));
        });
    }

    [Test]
    public void TheGain_IsAFilterOfItsItem_WithALimiterOnlyWhereItIsNeeded()
    {
        Assert.That(MpvDeck.Filter(new(LoudnessBasis.Track)), Is.Empty);
        Assert.That(MpvDeck.Filter(new(LoudnessBasis.Track, -6.5)), Is.EqualTo("lavfi=[volume=-6.50dB]"));
        Assert.That(MpvDeck.Filter(new(LoudnessBasis.Track, 6, .9)), Does.StartWith("lavfi=[volume=6.00dB,alimiter=limit="));

        _deck.SetGains(new Dictionary<long, LoudnessInfo> { [1] = new(LoudnessBasis.Track, -3) });
        Playing(2);
        Assert.That(_core.LoadOptions["af"], Is.EqualTo("lavfi=[volume=-3.00dB]"));
        _deck.SetVolume(.125f);
        Assert.That(_core.Properties["volume"], Is.EqualTo("50"));
    }

    private void Open(int count)
    {
        _deck.SetItems(Enumerable.Range(1, count).Select(i => new DeckItem(i, $"/{i}.flac")), 0, 0);
        _deck.Play();
    }

    private void Playing(int count)
    {
        Open(count);
        _core.Report(MpvEventKind.Loaded, _core.LastId);
        _core.Report(MpvEventKind.Restarted, _core.LastId);
    }

    private sealed class Core(TimeProvider clock) : IMpvCore
    {
        private long _id;

        public event Action<MpvEvent>? Reported;

        public MpvPlace? Place { get; set; }
        public List<string> Loads { get; } = [];
        public List<long> Seeks { get; } = [];
        public Dictionary<string, string> Properties { get; } = [];
        public IReadOnlyDictionary<string, string> LoadOptions { get; private set; } = new Dictionary<string, string>();
        public string? Next { get; private set; }
        public long? NextId { get; private set; }
        public long LastId { get; private set; }
        public int Stops { get; private set; }

        /// <summary>
        /// The entry the player is in, when its report is still on the way.
        /// </summary>
        public long? Playing { get; set; }

        public long Load(string address, IReadOnlyDictionary<string, string> options)
        {
            Loads.Add(address);
            LoadOptions = options;
            (Next, NextId) = (null, null);
            Place = new(++_id, 0, null, clock.GetTimestamp());
            return LastId = _id;
        }

        public long? Follow(string? address, IReadOnlyDictionary<string, string> options)
        {
            Next = address;
            return NextId = address is null ? null : ++_id;
        }

        public bool Seek(long id, long positionMs)
        {
            if (Playing is { } playing && playing != id)
                return false;
            Seeks.Add(positionMs);
            return true;
        }

        public void Stop() => Stops++;

        public void Set(string name, string value) => Properties[name] = value;

        public void Report(MpvEventKind kind, long id, string? error = null) => Reported?.Invoke(new(kind, id, error));

        public void Break(string address) => Reported?.Invoke(new(MpvEventKind.Broken, 0, Address: address));

        public void Dispose()
        {
        }
    }

    private sealed class Log : IDeckObserver
    {
        public List<string> Lines { get; } = [];

        public void StateChanged(PauseReason? pause) => Lines.Add($"state {pause}");
        public void Advanced(long? from, long fromPositionMs, long? to) => Lines.Add($"advanced {from} {fromPositionMs} {to}");
        public void Sought(long? entry, long fromPositionMs, long toPositionMs) => Lines.Add($"sought {fromPositionMs} {toPositionMs}");
        public void Ended() => Lines.Add("ended");
        public void PausedAtEnd() => Lines.Add("paused at end");
        public void Failed(DeckItem item, string? error) => Lines.Add($"failed {item.Address} {error}");
    }
}
