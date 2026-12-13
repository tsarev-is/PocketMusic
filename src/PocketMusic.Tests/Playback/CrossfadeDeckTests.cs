using PocketMusic.Core.Playback;

namespace PocketMusic.Tests.Playback;

/// <summary>
/// The handover of the queue between the two players of a crossfade and the release of the old one.
/// </summary>
public sealed class CrossfadeDeckTests
{
    private const long Length = 240_000;

    [Test]
    public void ConsecutiveHandoversKeepTheWholeWindow()
    {
        var (deck, players) = Create([1, 2, 3, 4, 5, 6], current: 2);

        Handover(deck, players);
        var lead = players[1];
        Assert.Multiple(() =>
        {
            Assert.That(deck.LeadIndex, Is.EqualTo(1));
            Assert.That(lead.Items, Is.EqualTo(new long[] { 1, 2, 3, 4, 5, 6 }), "the track that fades out stays in the window");
            Assert.That(lead.CurrentIndex, Is.EqualTo(3));
            Assert.That(deck.LeadEntryId, Is.EqualTo(4));
            Assert.That(deck.LeadNextEntryId, Is.EqualTo(5));
            Assert.That(players[0].Items, Is.EqualTo(new long[] { 1, 2, 3 }), "the old player keeps only its track and what came before");
            Assert.That(players[0].CurrentIndex, Is.EqualTo(2));
            Assert.That(lead.Focus, Is.True, "audio focus moves with the lead");
            Assert.That(players[0].Focus, Is.False);
        });

        deck.ReleaseOutgoing();
        Handover(deck, players);
        lead = players[0];
        Assert.Multiple(() =>
        {
            Assert.That(deck.LeadIndex, Is.EqualTo(0));
            Assert.That(lead.Items, Is.EqualTo(new long[] { 1, 2, 3, 4, 5, 6 }));
            Assert.That(lead.CurrentIndex, Is.EqualTo(4));
            Assert.That(deck.LeadEntryId, Is.EqualTo(5));
            Assert.That(deck.LeadNextEntryId, Is.EqualTo(6));
            Assert.That(players[1].Items, Is.EqualTo(new long[] { 1, 2, 3, 4 }));
        });

        deck.ReleaseOutgoing();
        Handover(deck, players);
        Assert.Multiple(() =>
        {
            Assert.That(players[1].Items, Is.EqualTo(new long[] { 1, 2, 3, 4, 5, 6 }), "into the last track: nothing follows it");
            Assert.That(deck.LeadEntryId, Is.EqualTo(6));
            Assert.That(deck.LeadNextEntryId, Is.Null);
        });
    }

    [Test]
    public void TheRepeatAndPauseModesMoveToTheNewLead()
    {
        var (deck, players) = Create([1, 2, 3], current: 0);
        players[0].PauseAtEnd = true;
        Handover(deck, players);
        Assert.Multiple(() =>
        {
            Assert.That(players[1].PauseAtEnd, Is.True);
            Assert.That(players[0].PauseAtEnd, Is.False, "the old track does not pause at its end");
            Assert.That(players[1].PlayWhenReady, Is.True);
        });
    }

    [Test]
    public void AnOldTrackThatEndedOrFailedIsStillReleased()
    {
        foreach (var failure in new[] { "ended", "error" })
        {
            var (deck, players) = Create([1, 2, 3], current: 0);
            Handover(deck, players);
            var outgoing = players[0];
            if (failure == "ended")
            {
                outgoing.State = DeckPlayerState.Ended;
                deck.OnState(0);
            }
            else
            {
                deck.OnSideError(0);
            }

            Assert.That(deck.OutgoingActive, Is.False, failure);
            Assert.That(outgoing.Volume, Is.Zero, failure);

            deck.ReleaseOutgoing();
            deck.ReleaseOutgoing();
            Assert.Multiple(() =>
            {
                Assert.That(outgoing.Stops, Is.EqualTo(1), failure + ": the decoder is freed once");
                Assert.That(outgoing.Items, Is.Empty, failure);
                Assert.That(players[1].Stops, Is.Zero, failure + ": the lead plays on");
            });

            // The next crossfade can prepare on the freed player.
            deck.PrepareIncoming();
            Assert.That(deck.Incoming, Is.EqualTo(IncomingState.Preparing), failure);
        }
    }

    [Test]
    public void ANextTrackThatFailedIsReleasedOnce()
    {
        var (deck, players) = Create([1, 2, 3], current: 0);
        deck.PrepareIncoming();
        deck.OnSideError(1);
        Assert.That(deck.Incoming, Is.EqualTo(IncomingState.Failed));
        deck.CancelIncoming();
        deck.CancelIncoming();
        Assert.Multiple(() =>
        {
            Assert.That(players[1].Stops, Is.EqualTo(1));
            Assert.That(players[0].Stops, Is.Zero);
            Assert.That(deck.Incoming, Is.EqualTo(IncomingState.None));
        });
    }

    [Test]
    public void ATransientLossOfFocusSilencesTheOldTrackAtOnce()
    {
        var (deck, players) = Create([1, 2, 3], current: 0);
        Handover(deck, players);
        deck.SetMix(0.6f, 0.8f);
        Assert.That(players[0].Volume, Is.EqualTo(0.8f));

        players[1].Suppressed = true;
        deck.OnState(1);
        Assert.Multiple(() =>
        {
            Assert.That(players[1].PlayWhenReady, Is.True, "this is not a pause");
            Assert.That(deck.LeadSuppressed, Is.True);
            Assert.That(players[0].Volume, Is.Zero, "the old track does not sound on");
            Assert.That(deck.OutgoingActive, Is.False);
        });

        deck.SetMix(0.7f, 0.7f);
        Assert.That(players[0].Volume, Is.Zero, "it stays silent until it is released");
    }

    [Test]
    public void APauseSilencesTheOldTrackAtOnce()
    {
        var (deck, players) = Create([1, 2, 3], current: 0);
        Handover(deck, players);
        deck.SetMix(0.6f, 0.8f);

        players[1].Pause();
        deck.OnState(1);
        Assert.Multiple(() =>
        {
            Assert.That(deck.LeadPlaying, Is.False);
            Assert.That(deck.LeadSuppressed, Is.False);
            Assert.That(players[0].Volume, Is.Zero);
            Assert.That(deck.OutgoingActive, Is.False);
        });
    }

    [Test]
    public void TheVolumeOfTheServiceScalesBothGains()
    {
        var (deck, players) = Create([1, 2, 3], current: 0);
        Handover(deck, players);
        deck.SetVolume(0.5f);
        deck.SetMix(0.6f, 0.8f);
        Assert.That(players[1].Volume, Is.EqualTo(0.3f).Within(1e-6));
        Assert.That(players[0].Volume, Is.EqualTo(0.4f).Within(1e-6));
    }

    private static (CrossfadeDeck Deck, FakePlayer[] Players) Create(long[] items, int current)
    {
        FakePlayer[] players = [new(), new()];
        players[0].Items.AddRange(items);
        players[0].CurrentIndex = current;
        players[0].State = DeckPlayerState.Ready;
        players[0].Play();
        return (new(players[0], players[1]), players);
    }

    // Prepares the next track on the other player, reports it ready and starts the overlap.
    private static void Handover(CrossfadeDeck deck, FakePlayer[] players)
    {
        var other = 1 - deck.LeadIndex;
        deck.PrepareIncoming();
        Assert.That(deck.Incoming, Is.EqualTo(IncomingState.Preparing));
        players[other].State = DeckPlayerState.Ready;
        deck.OnState(other);
        Assert.That(deck.Incoming, Is.EqualTo(IncomingState.Ready));
        Assert.That(deck.IncomingDurationMs, Is.EqualTo(Length));
        deck.StartIncoming();
        Assert.That(deck.LeadIndex, Is.EqualTo(other));
    }

    private sealed class FakePlayer : IDeckPlayer
    {
        public List<long> Items { get; } = [];
        public int ItemCount => Items.Count;
        public int CurrentIndex { get; set; }
        public long PositionMs { get; set; }
        public long? DurationMs => Items.Count == 0 ? null : Length;
        public bool PlayWhenReady { get; private set; }
        public DeckPlayerState State { get; set; }
        public bool Suppressed { get; set; }
        public bool RepeatOne { get; set; }
        public bool PauseAtEnd { get; set; }
        public float Volume { get; private set; } = 1;
        public bool Focus { get; private set; }
        public int Stops { get; private set; }

        public long? EntryAt(int index) => Items[index];
        public void SetVolume(float volume) => Volume = volume;
        public void Play() => PlayWhenReady = true;
        public void Pause() => PlayWhenReady = false;

        public void PrepareFrom(IDeckPlayer source, int index, long positionMs)
        {
            Items.Clear();
            Items.Add(source.EntryAt(index)!.Value);
            CurrentIndex = 0;
            PositionMs = positionMs;
            PlayWhenReady = false;
            State = DeckPlayerState.Buffering;
        }

        public void InsertFrom(int at, IDeckPlayer source, int start, int end)
        {
            var items = Enumerable.Range(start, end - start).Select(index => source.EntryAt(index)!.Value).ToArray();
            Items.InsertRange(at, items);
            // Like Media3: the item that plays stays the same.
            if (at <= CurrentIndex && Items.Count > items.Length)
                CurrentIndex += items.Length;
        }

        public void RemoveItems(int start, int end)
        {
            Assert.That(CurrentIndex, Is.LessThan(start).Or.GreaterThanOrEqualTo(end), "the item that plays is never removed");
            Items.RemoveRange(start, end - start);
            if (CurrentIndex >= end)
                CurrentIndex -= end - start;
        }

        public void StopAndClear()
        {
            Stops++;
            Items.Clear();
            CurrentIndex = 0;
            State = DeckPlayerState.Idle;
        }

        public void HandleAudioFocus(bool enabled) => Focus = enabled;
    }

    [Test]
    public void TheIncomingTrackIsPreparedAtItsFirstSoundAndKeepsThatPosition()
    {
        var (deck, players) = Create([1, 2, 3], current: 0);
        deck.PrepareIncoming(2000);
        Assert.That(players[1].PositionMs, Is.EqualTo(2000));
        players[1].State = DeckPlayerState.Ready;
        deck.OnState(1);
        deck.StartIncoming();
        Assert.That(deck.LeadPositionMs, Is.EqualTo(2000));
    }
}
