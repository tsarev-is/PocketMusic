using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Fragments;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Sources;
using PocketMusic.Tests.Library;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// The night search of «Можно скачать» with fragments: what it asks for, what it chooses, and what is left of a night that ends early.
/// </summary>
public sealed class DiscoverySoundTests
{
    [Test]
    public async Task TheShelfHoldsTheCandidatesThatSoundLikeTheTaste()
    {
        await using var rig = await CreateAsync(neighbours: 40);
        rig.YouTube.Has = _ => true;

        // The last ones of the graph sound right, the first ones do not.
        var ear = rig.Ear;
        ear.Sounds = copy => Number(copy) > 25 ? SoundSeeds.Calm : SoundSeeds.Loud;

        Assert.That(await ear.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Done));

        var view = await ear.ShownAsync();
        Assert.That(view.Offers, Has.Count.EqualTo(DiscoveryShelf.Size));
        Assert.That(view.Offers.Select(o => Number(o.Copy!)), Is.All.GreaterThan(25));
        Assert.That(ear.Heard, Has.Count.EqualTo(40));
        Assert.That(ear.Intents, Is.All.Matches<OutboundIntent>(i => i is { Operation: OutboundOperation.DiscoveryCandidates, WifiOnly: true }));
        var reason = view.Offers[0].Reason!;
        Assert.That(reason.Kind, Is.EqualTo(ExplanationKind.SimilarSound));
        Assert.That(RecommendationTexts.Reason(reason), Does.Match("^Похоже по звучанию на „Любимый \\d“, Любимый$"));
        Assert.That((ear.Cleared, ear.Open), Is.EqualTo((2, 0)), "the cache is cleared before and after, the models are released");
        Assert.That(rig.Taste.Count("SELECT count(*) FROM track WHERE title_norm LIKE '%песня%'") + rig.Taste.Count("SELECT count(*) FROM play_event WHERE started_at_utc > 1772409600000"), Is.Zero,
            "nothing of the candidates is in the collection or the history");

        var asked = rig.Asked.Count;
        rig.At(3, 3, 0, 10);
        Assert.That(await ear.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Done));
        Assert.That((rig.Asked.Count, ear.Heard.Count), Is.EqualTo((asked, 40)), "once a week");
    }

    [Test]
    public async Task WhatSoundsLikeTheRefusedStandsLower()
    {
        await using var rig = await CreateAsync(neighbours: 30);
        rig.YouTube.Has = _ => true;
        float[] near = [1, 0, 0.5f, 0.1f];
        var refused = await rig.Taste.Taste.TrackAsync("Не то", "Нелюбимый");
        await rig.Taste.Taste.HearAsync(refused, near);
        await rig.Taste.Taste.Reactions.ReactAsync(refused, Core.Recommendations.Control.TasteReaction.LessLike, "test");
        rig.Ear.Sounds = copy => Number(copy) % 2 == 0 ? SoundSeeds.Calm : near;

        await rig.Ear.Shelf.RunAsync(default);

        Assert.That((await rig.Ear.ShownAsync()).Offers.Select(o => Number(o.Copy!) % 2), Is.All.Zero);
    }

    [Test]
    public async Task AHundredFragmentsAndThreeHundredSearchesAreTheMost()
    {
        await using var rig = await CreateAsync(neighbours: 130);
        rig.SoundCloud.Has = _ => true;
        rig.Ear.Sounds = _ => SoundSeeds.Calm;

        await rig.Ear.Shelf.RunAsync(default);

        Assert.That(rig.Asked.Count + rig.Styles.Asked.Count, Is.LessThanOrEqualTo(DiscoveryShelf.SoundBudget).And.GreaterThan(290), "three sources for each candidate");
        Assert.That(rig.Asked.GroupBy(a => a).Select(g => g.Count()), Is.All.LessThanOrEqualTo(DiscoveryShelf.PerCandidate));
        Assert.That(rig.Ear.Heard, Has.Count.InRange(99, DiscoveryShelf.Fragments));

        // The week is not over, but its fragments are spent.
        await rig.Taste.Writer.ExecuteAsync(c => c.Execute("UPDATE discovery_shelf SET done_at = NULL, fragments = 100; UPDATE discovery_candidate SET state = 'found'; DELETE FROM release_offer"));
        rig.Ear.Heard.Clear();
        rig.At(3, 3, 0, 10);
        Assert.That(await rig.Ear.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Done));
        Assert.That(rig.Ear.Heard, Is.Empty);
        Assert.That((await rig.Ear.ShownAsync()).Offers, Has.Count.EqualTo(DiscoveryShelf.Size), "the rest goes by the graph");
    }

    [Test]
    public async Task ACandidateWithoutAFragmentIsJudgedByTheGraph()
    {
        await using var rig = await CreateAsync(neighbours: 30);
        rig.YouTube.Has = _ => true;
        rig.Ear.Sounds = copy => Number(copy) is 1 or 30 ? null : SoundSeeds.Calm;

        Assert.That(await rig.Ear.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Done));

        var offers = (await rig.Ear.ShownAsync()).Offers;
        Assert.That(offers.Select(o => Number(o.Copy!)), Does.Contain(1).And.Not.Contain(30), "the first of the graph is above the rest there, the last is not");
        Assert.That(offers.Single(o => Number(o.Copy!) == 1).Reason!.Kind, Is.Not.EqualTo(ExplanationKind.SimilarSound));
    }

    [Test]
    public async Task AtFourTheShelfIsMadeOfWhatIsKnown()
    {
        await using var rig = await CreateAsync(neighbours: 40);
        rig.YouTube.Has = _ => true;
        rig.Ear.Sounds = copy => Number(copy) % 2 == 0 ? SoundSeeds.Calm : SoundSeeds.Loud;
        rig.Ear.Answered = count =>
        {
            if (count == 20)
            {
                // The models answer after the end of the night, deaf to the request to stop.
                rig.Ear.Deaf = true;
                rig.At(3, 2, 4);
            }
        };

        Assert.That(await rig.Ear.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Done));

        var late = rig.Ear.Heard[^1];
        Assert.That(rig.Taste.Count("SELECT count(*) FROM discovery_candidate WHERE state = 'heard'"), Is.EqualTo(19));
        Assert.That(rig.Taste.Count($"SELECT count(*) FROM discovery_candidate WHERE state = 'found' AND preview_vec IS NULL AND attempts = 0 AND json_extract(offer_json, '$.Artist') = '{late}'"), Is.EqualTo(1));
        var view = await rig.Ear.Shelf.LoadAsync();
        Assert.That((view.State, view.Week, view.Offers.Count), Is.EqualTo((ShelfState.Ready, new DateOnly(2026, 3, 2), DiscoveryShelf.Size)));
        Assert.That(rig.Ear.Heard, Has.Count.EqualTo(20));
    }

    [Test]
    public async Task ACandidateHeardAfterFourKeepsItsPlaceByTheGraph()
    {
        // Four candidates: every one is on the shelf, so that the score of the late one can be read.
        await using var rig = await CreateAsync(neighbours: 4);
        rig.YouTube.Has = _ => true;
        rig.Ear.Sounds = _ => SoundSeeds.Calm;
        rig.Ear.Answered = count =>
        {
            if (count == 2)
            {
                rig.Ear.Deaf = true;
                rig.At(3, 2, 4);
            }
        };

        Assert.That(await rig.Ear.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Done));

        var offers = (await rig.Ear.Shelf.LoadAsync()).Offers;
        Assert.That(offers, Has.Count.EqualTo(4));
        Assert.That(offers.Where(o => o.Reason!.Kind == ExplanationKind.SimilarSound).Select(o => o.Artist), Is.EqualTo(new[] { rig.Ear.Heard[0] }));
        var late = offers.Single(o => o.Artist == rig.Ear.Heard[1]);
        Assert.That(late.Score, Is.EqualTo(0.75), "the second of four by the graph alone");
    }

    [Test]
    public async Task TheLastFragmentOfTheWeekIsNotAskedForTwice()
    {
        await using var rig = await CreateAsync(neighbours: 12);
        rig.YouTube.Has = _ => true;
        rig.Ear.Sounds = _ => SoundSeeds.Calm;
        rig.Ear.Expires = true;
        await rig.Taste.Writer.ExecuteAsync(c => c.Execute("INSERT INTO discovery_shelf (week, fragments) VALUES ('2026-03-02', @spent)", ("@spent", DiscoveryShelf.Fragments - 3)));

        Assert.That(await rig.Ear.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Done));

        // The first candidate takes two of the three, the second has none left for its new address, the third is not asked for.
        Assert.That(rig.Ear.Reserved, Is.EqualTo(3));
        Assert.That(rig.Ear.Heard, Has.Count.EqualTo(2));
        Assert.That(rig.Taste.Count("SELECT fragments FROM discovery_shelf"), Is.EqualTo(DiscoveryShelf.Fragments));
        Assert.That(rig.Taste.Count("SELECT count(*) FROM discovery_candidate WHERE state = 'heard'"), Is.EqualTo(1));
        Assert.That(rig.Taste.Count("SELECT count(*) FROM discovery_candidate WHERE state = 'unheard'"), Is.EqualTo(1));
        Assert.That((await rig.Ear.ShownAsync()).Offers, Has.Count.EqualTo(DiscoveryShelf.Size));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task WhatRunsWhenTheNightOrTheWifiEndsIsStopped(bool wifi)
    {
        await using var rig = await CreateAsync(neighbours: 12);
        rig.YouTube.Has = _ => true;
        rig.Ear.Sounds = _ => SoundSeeds.Calm;
        OutboundIntent? intent = null;
        rig.Ear.Resolve = async token =>
        {
            // The extractor runs, and nobody asks it anything before it ends by itself.
            intent = rig.Ear.Intents[^1];
            Assert.That(intent.MayDispatch!(), Is.True);
            if (wifi)
            {
                rig.Network.IsUnmetered = false;
                rig.Network.Raise();
            }
            else
            {
                rig.At(3, 2, 4);
            }

            await Task.Delay(TimeSpan.FromMinutes(5), token);
        };

        Assert.That(await rig.Ear.Shelf.RunAsync(default).WaitAsync(TimeSpan.FromSeconds(30)), Is.EqualTo(wifi ? GraphRefreshOutcome.Deferred : GraphRefreshOutcome.Done));

        Assert.That(rig.Ear.Heard, Has.Count.EqualTo(1));
        Assert.That(intent!.MayDispatch!(), Is.False, "no process and no request starts any more");
        Assert.That(rig.Taste.Count("SELECT count(*) FROM discovery_candidate WHERE state IN ('heard', 'unheard') OR attempts > 0"), Is.Zero, "no fault of the candidate");
        Assert.That(rig.Taste.Count("SELECT fragments FROM discovery_shelf"), Is.EqualTo(1), "its bytes may have come");
    }

    [Test]
    public async Task AnAlbumThatTheGraphAndAStyleBothFoundStandsOnce()
    {
        await using var rig = await CreateAsync(neighbours: 3);
        rig.YouTube.Has = _ => true;
        rig.YouTube.Album = artist => artist == "Чужой 1" ? "Общий альбом" : null;
        rig.Styles.Releases =
        [
            new StyleRelease("a1", "Общий Альбом", "Чужой 1", "https://a.bandcamp.com/album/1", "2026-02-27",
                new RawResult(RawKind.Track, SourceIds.Bandcamp, "t1", "Другая песня", ["Чужой 1"], null, 200_000, 1)),
            new StyleRelease("a2", "Другой альбом", "Чужой 2", "https://a.bandcamp.com/album/2", "2026-02-27",
                new RawResult(RawKind.Track, SourceIds.Bandcamp, "t2", "Другая песня", ["Чужой 2"], "Другой альбом", 200_000, 1)),
        ];
        rig.Ear.Sounds = _ => SoundSeeds.Calm;

        await rig.Ear.Shelf.RunAsync(default);

        Assert.That(rig.Taste.Count("SELECT count(*) FROM discovery_candidate WHERE state = 'heard'"), Is.EqualTo(5));
        var offers = (await rig.Ear.ShownAsync()).Offers;
        Assert.That(offers.Select(o => o.Artist), Is.EquivalentTo(new[] { "Чужой 1", "Чужой 2", "Чужой 2", "Чужой 3" }));
    }

    [Test]
    public async Task ARunTheSystemStoppedGoesOnWithTheCandidatesNobodyHeard()
    {
        await using var rig = await CreateAsync(neighbours: 30);
        rig.YouTube.Has = _ => true;
        rig.Ear.Sounds = _ => SoundSeeds.Calm;
        using var stopped = new CancellationTokenSource();
        rig.Ear.Answered = count =>
        {
            if (count == 12)
            {
                stopped.Cancel();
            }
        };
        Assert.ThrowsAsync(Is.InstanceOf<OperationCanceledException>(), () => rig.Ear.Shelf.RunAsync(stopped.Token));
        Assert.That(rig.Ear.Cleared, Is.EqualTo(2), "also a stopped run leaves no fragments");
        Assert.That((await rig.Ear.Shelf.LoadAsync(new DateOnly(2026, 3, 2))).State, Is.EqualTo(ShelfState.Waiting), "the night is not over");
        var first = rig.Ear.Heard.ToArray();

        // The process comes back with everything new but the database.
        var next = new FakeEar(rig) { Sounds = _ => SoundSeeds.Calm };
        rig.At(3, 2, 1);
        Assert.That(await next.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Done));

        Assert.That(next.Heard.Intersect(first.Take(11)), Is.Empty);
        Assert.That(first.Union(next.Heard), Has.Exactly(30).Items);
        Assert.That(rig.Asked, Has.Count.EqualTo(30), "no copy is searched for twice");
    }

    [Test]
    public async Task ANightThatWasCutShortStillGivesAShelfInTheMorning()
    {
        await using var rig = await CreateAsync(neighbours: 30);
        rig.YouTube.Has = _ => true;
        rig.Ear.Sounds = _ => SoundSeeds.Calm;
        rig.Ear.Answered = _ => rig.Playing.Play(1);
        Assert.That(await rig.Ear.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Deferred), "music plays");
        Assert.That(rig.Ear.Heard, Has.Count.EqualTo(1));

        var view = await rig.Ear.ShownAsync();

        Assert.That((view.State, view.Offers.Count), Is.EqualTo((ShelfState.Ready, DiscoveryShelf.Size)), "ten copies were found before the first fragment");
    }

    [Test]
    public async Task OnAMobileNetworkNothingGoesOutAndTheSwitchTakesTheShelfAway()
    {
        await using var rig = await CreateAsync(neighbours: 5);
        rig.YouTube.Has = _ => true;
        rig.Network.IsUnmetered = false;
        Assert.That(await rig.Ear.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Deferred));
        Assert.That((rig.Asked.Count, rig.Styles.Asked.Count, rig.Ear.Heard.Count), Is.EqualTo((0, 0, 0)));
        Assert.That((await rig.Ear.ShownAsync()).State, Is.EqualTo(ShelfState.Waiting));

        rig.Network.IsUnmetered = true;
        rig.At(3, 3, 0, 30);
        rig.Taste.Taste.Services.SetDiscoveryCandidatesEnabled(false);
        Assert.That(await rig.Ear.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Disabled));
        Assert.That((rig.Asked.Count, rig.Ear.Heard.Count), Is.EqualTo((0, 0)));
        Assert.That((await rig.Ear.ShownAsync()).State, Is.EqualTo(ShelfState.Off));

        rig.Taste.Taste.Services.SetDiscoveryCandidatesEnabled(true);
        rig.At(3, 4, 0, 30);
        rig.Ear.Answered = _ => rig.Taste.Taste.Services.SetDiscoveryCandidatesEnabled(false);
        rig.Ear.Sounds = _ => null;
        Assert.That(await rig.Ear.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Disabled));
        Assert.That(rig.Ear.Heard, Has.Count.EqualTo(1), "nothing after the switch");
    }

    [Test]
    public async Task AWarmPhoneAndADayWait()
    {
        await using var rig = await CreateAsync(neighbours: 5);
        rig.YouTube.Has = _ => true;
        rig.Ear.IsHot = true;
        Assert.That(await rig.Ear.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Deferred));
        rig.Ear.IsHot = false;
        rig.At(3, 2, 4, 30);
        Assert.That(await rig.Ear.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Deferred));
        Assert.That(rig.Asked, Is.Empty);
    }

    [Test]
    public async Task WithoutAModelOrWithoutASoundOfTheTasteTheShelfIsThatOfTheGraph()
    {
        await using var rig = await CreateAsync(neighbours: 20);
        rig.YouTube.Has = _ => true;
        rig.Ear.IsReady = false;
        Assert.That(await rig.Ear.Shelf.HearsAsync(), Is.False);
        Assert.That(await rig.Ear.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Deferred), "the search of M4 begins at three");
        rig.Ear.IsReady = true;
        await rig.Taste.Writer.ExecuteAsync(c => c.Execute("UPDATE track_vec SET model = 'older'"));
        Assert.That(await rig.Ear.Shelf.HearsAsync(), Is.False, "vectors of two versions are never compared");

        rig.At(3, 2, 3, 10);
        Assert.That(await rig.Ear.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Done));
        Assert.That(rig.Asked, Has.Count.EqualTo(DiscoveryShelf.Size));
        Assert.That(rig.Ear.Heard, Is.Empty);
        Assert.That((await rig.Ear.ShownAsync()).Offers, Has.Count.EqualTo(DiscoveryShelf.Size));
    }

    [Test]
    public async Task AModelThatIsDeletedInTheMiddleLeavesTheShelfOfTheGraph()
    {
        await using var rig = await CreateAsync(neighbours: 40);
        rig.YouTube.Has = _ => true;
        rig.Ear.Sounds = _ => SoundSeeds.Calm;
        rig.Ear.Answered = count => rig.Ear.IsReady = count < 3;

        Assert.That(await rig.Ear.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Done));

        Assert.That(rig.Asked, Has.Count.EqualTo(DiscoveryShelf.Size), "more copies serve nobody");
        Assert.That((await rig.Ear.ShownAsync()).Offers, Has.Count.EqualTo(DiscoveryShelf.Size));
    }

    [Test]
    public async Task NewReleasesOfTheStylesAreHeardTooAndAnArtistStandsAtMostTwice()
    {
        await using var rig = await CreateAsync(neighbours: 0);
        rig.Styles.Releases = [.. Enumerable.Range(1, 8).Select(i => new StyleRelease("a" + i, "Альбом " + i, "Новичок " + i, "https://a.bandcamp.com/album/" + i, "2026-02-27",
            new RawResult(RawKind.Track, SourceIds.Bandcamp, "t" + i, "Песня", ["Новичок " + i], "Альбом " + i, 200_000, 1)))];
        rig.Ear.Sounds = copy => Number(copy) <= 4 ? SoundSeeds.Loud : SoundSeeds.Calm;

        await rig.Ear.Shelf.RunAsync(default);

        var offers = (await rig.Ear.ShownAsync()).Offers;
        Assert.That(offers, Has.Count.EqualTo(8));
        Assert.That(offers.Take(4).Select(o => Number(o.Copy!)), Is.EquivalentTo(new[] { 5, 6, 7, 8 }));
        Assert.That(offers[0].Url, Is.Not.Null);
        Assert.That(rig.Asked, Is.Empty, "they come with a copy");
    }

    [Test]
    public async Task AnUpgradeKeepsTheShelfOfTheWeekAndTheCandidatesArePrivate()
    {
        await using var library = TempLibrary.CreateUnmigrated();
        await library.Writer.MigrateAsync(new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Name != "discovery_by_sound").ToArray()));
        await library.Writer.ExecuteAsync(c => c.Execute(
            "INSERT INTO discovery_shelf (week, searches, done_at) VALUES ('2026-03-02', 7, 5); INSERT INTO release_offer (list, key, kind, artist, week, created_at) VALUES ('discoveries', 'mbid:x', 'artist', 'X', '2026-03-02', 1)"));

        await library.Writer.MigrateAsync(new MigrationRunner());

        Assert.That(library.Read(MigrationRunner.GetVersion), Is.EqualTo(new MigrationRunner().LatestVersion));
        Assert.That(library.Count("SELECT count(*) FROM discovery_shelf WHERE searches = 7 AND done_at = 5 AND fragments = 0 AND listed_at IS NULL"), Is.EqualTo(1));
        Assert.That(library.Count("SELECT count(*) FROM release_offer"), Is.EqualTo(1));
        Assert.That(library.Read(TableClasses.FindUnclassified), Is.Empty);
        Assert.That(TableClasses.Classify("discovery_candidate"), Is.EqualTo(TableClass.Private));
    }

    private static int Number(RawResult copy) => int.Parse(copy.Artists[0].Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The rig of the shelf of M4 in the first hour of Monday, with a taste whose sound is known.
    /// </summary>
    private static async Task<SoundRigOfShelf> CreateAsync(int neighbours)
    {
        var shelf = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours, hour: 0);
        var loved = new List<long>();
        foreach (var id in shelf.Taste.Taste.Library.Read(c => c.Query("SELECT id FROM track", r => r.GetInt64(0))))
        {
            loved.Add(id);
        }

        await shelf.Taste.Taste.CalmAsync(loved);
        return new SoundRigOfShelf(shelf);
    }

    private sealed class SoundRigOfShelf : IAsyncDisposable
    {
        private readonly DiscoveryShelfTests.ShelfRig _rig;

        internal SoundRigOfShelf(DiscoveryShelfTests.ShelfRig rig)
        {
            _rig = rig;
            Ear = new FakeEar(this);
        }

        internal FakeEar Ear { get; }

        internal EditionRig Taste => _rig.Taste;

        internal DiscoveryShelfTests.FakeSource YouTube => _rig.YouTube;

        internal DiscoveryShelfTests.FakeSource SoundCloud => _rig.SoundCloud;

        internal DiscoveryShelfTests.FakeStyles Styles => _rig.Styles;

        internal Acquisition.FakeNetwork Network => _rig.Network;

        internal Metadata.FakePlaying Playing => _rig.Playing;

        internal List<string> Asked => _rig.Asked;

        internal void At(int month, int day, int hour, int minute = 0) => _rig.At(month, day, hour, minute);

        internal DiscoveryShelf Over(ICandidateSound sound) => new(Taste.Writer, Taste.Store, Taste.Taste.Affinities, Taste.Taste.Graph, Taste.Taste.Services,
            [_rig.YouTube, _rig.Bandcamp, _rig.SoundCloud], Network, Taste.Taste.Library.Time, NullLogger<DiscoveryShelf>.Instance, Styles, Playing, sound);

        public ValueTask DisposeAsync() => _rig.DisposeAsync();
    }

    /// <summary>
    /// The fragments and the models: it answers from the copy.
    /// </summary>
    private sealed class FakeEar : ICandidateSound, ICandidateEar
    {
        private readonly SoundRigOfShelf _rig;

        internal FakeEar(SoundRigOfShelf rig)
        {
            _rig = rig;
            Shelf = rig.Over(this);
        }

        internal DiscoveryShelf Shelf { get; }

        internal Func<RawResult, float[]?> Sounds { get; set; } = _ => null;

        internal Action<int>? Answered { get; set; }

        /// <summary>
        /// The models go on after the request to stop.
        /// </summary>
        internal bool Deaf { get; set; }

        /// <summary>
        /// Every address has expired when its first bytes are read.
        /// </summary>
        internal bool Expires { get; set; }

        /// <summary>
        /// The search for the address of a fragment.
        /// </summary>
        internal Func<CancellationToken, Task>? Resolve { get; set; }

        internal int Reserved { get; private set; }

        internal List<string> Heard { get; } = [];

        internal List<OutboundIntent> Intents { get; } = [];

        internal int Cleared { get; private set; }

        internal int Open { get; private set; }

        public string Model => SoundSeeds.Model;

        public bool IsReady { get; set; } = true;

        public bool IsHot { get; set; }

        public void Clear() => Cleared++;

        public ICandidateEar Begin()
        {
            Open++;
            return this;
        }

        public void Dispose() => Open--;

        public async Task<(HearOutcome, float[]?, IReadOnlyList<Core.Analysis.Sound.SoundStyle>?)> HearAsync(RawResult copy, OutboundIntent intent, Func<CancellationToken, Task<bool>> reserve,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!IsReady)
            {
                return (HearOutcome.NoModel, null, null);
            }

            if (!await reserve(token))
            {
                return (HearOutcome.Refused, null, null);
            }

            Reserved++;
            Heard.Add(copy.Artists[0]);
            Intents.Add(intent);
            if (Resolve is { } resolve)
            {
                await resolve(token);
            }

            if (Expires && !await reserve(token))
            {
                return (HearOutcome.NoFragment, null, null);
            }

            Reserved += Expires ? 1 : 0;
            Answered?.Invoke(Heard.Count);
            if (!Deaf)
            {
                token.ThrowIfCancellationRequested();
            }

            var vector = Sounds(copy);
            return (vector is null ? HearOutcome.NoFragment : HearOutcome.Heard, vector, null);
        }

        /// <summary>
        /// The shelf as the owner sees it after the night.
        /// </summary>
        internal async Task<ShelfView> ShownAsync()
        {
            var now = _rig.Taste.Taste.Library.Time.GetLocalNow();
            if (now.Hour < 12)
            {
                _rig.At(now.Month, now.Day, 12);
            }

            return await Shelf.LoadAsync();
        }
    }
}
