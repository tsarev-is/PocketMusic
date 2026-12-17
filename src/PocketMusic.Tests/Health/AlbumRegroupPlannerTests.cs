using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.MusicBrainz;

namespace PocketMusic.Tests.Health;

/// <summary>
/// Which tracks are one album, and in which edition: the decisions without files and without a library.
/// </summary>
public sealed class AlbumRegroupPlannerTests
{
    private const string Artist = "Brad Sucks";

    private static long _file;

    internal static MbMedium Disc(int position, params (string Recording, string Title)[] tracks) => new(position, tracks.Length,
        [.. tracks.Select((t, i) => new MbTrack($"{position}-{i + 1}", i + 1, t.Title, LengthOf(t.Recording), t.Recording, [new MbCredit(Artist, "artist", "")]))]);

    // Each recording has a length of its own.
    private static long LengthOf(string recording) => 100_000 + 20_000L * int.Parse(new string(recording.Where(char.IsDigit).ToArray()), System.Globalization.CultureInfo.InvariantCulture);

    private static (string, string)[] Songs(int from, int to) => [.. Enumerable.Range(from, to - from + 1).Select(i => ($"rec{i}", $"Song number {Word(i)}"))];

    private static string Word(int i) => new[] { "zero", "alpha", "bravo", "charlie", "delta", "echo", "foxtrot", "golf", "hotel", "india", "juliet", "kilo", "lima", "mike",
        "november", "oscar", "papa", "quebec", "romeo", "sierra", "tango" }[i];

    private static MbRelease Edition(string id, string title = "Out of It", string? date = "2008-09-01", string? country = "US", string status = "Official", params MbMedium[] discs) =>
        new(id, title, status, date, country, null, [new MbCredit(Artist, "artist", "")], discs);

    private static MbReleaseGroup Group(string id = "group", string title = "Out of It", string type = "Album", string? date = "2008", params string[] secondary) =>
        new(id, title, type, secondary, date);

    private static RegroupTrack Heard(int song, string? album = null, int? number = null, int? disc = null, string? path = null, int? year = null) =>
        new(++_file, _file, path ?? $"/m/Library/x/{_file}.mp3", new TagSnapshot
        {
            Title = $"Song number {Word(song)}", Artists = [Artist], Album = album, TrackNumber = number, DiscNumber = disc, Year = year, DurationMs = LengthOf($"rec{song}"),
        })
        {
            Recording = $"rec{song}", Heard = true, DurationMs = LengthOf($"rec{song}"),
        };

    private static RegroupDecision? Decide(IReadOnlyList<RegroupTrack> tracks, params MbRelease[] editions) =>
        AlbumRegroupPlanner.Decide([(Group(), editions)], tracks);

    private static (int, int)[] Places(RegroupPlan plan) => [.. plan.Matches.Select(m => (m.Disc.Position, m.Slot.Position))];

    [Test]
    public void APartOfAnAlbumKeepsItsRealPlaces()
    {
        var decision = Decide([Heard(9), Heard(2), Heard(5)], Edition("e", discs: Disc(1, Songs(1, 12))))!;

        Assert.Multiple(() =>
        {
            Assert.That(decision.Sure);
            Assert.That(Places(decision.Best), Is.EqualTo(new[] { (1, 2), (1, 5), (1, 9) }));
            Assert.That((decision.Best.Matched, decision.Best.Total), Is.EqualTo((3, 12)));
        });
    }

    [Test]
    public void OneSongIsNoAlbumAndTwoCopiesOfItAreStillOneSong()
    {
        var edition = Edition("e", discs: Disc(1, Songs(1, 12)));
        Assert.That(Decide([Heard(3)], edition), Is.Null);
        Assert.That(Decide([Heard(3), Heard(3)], edition), Is.Null);
    }

    [Test]
    public void OneSongThatNamesItsEditionIsEnough()
    {
        var track = Heard(3);
        var edition = Edition("e", discs: Disc(1, Songs(1, 12)));
        Assert.That(Decide([track with { Tags = track.Tags with { ReleaseMbid = "e" } }], edition)?.Sure, Is.True);

        var wrong = Heard(15);
        Assert.That(Decide([wrong with { Tags = wrong.Tags with { ReleaseMbid = "e" } }], edition), Is.Null, "the edition the file names does not have its song");
    }

    [Test]
    public void AWholeStandardEditionIsNotTakenForAPartOfTheDeluxeOne()
    {
        var standard = Edition("standard", discs: Disc(1, Songs(1, 10)));
        var deluxe = Edition("deluxe", "Out of It (Deluxe)", "2010", discs: Disc(1, Songs(1, 14)));

        var whole = Decide([.. Enumerable.Range(1, 10).Select(i => Heard(i))], deluxe, standard)!;
        Assert.That((whole.Sure, whole.Best.Edition.Id), Is.EqualTo((true, "standard")));

        var bonus = Decide([Heard(1), Heard(2), Heard(13)], deluxe, standard)!;
        Assert.That((bonus.Sure, bonus.Best.Edition.Id), Is.EqualTo((true, "deluxe")), "a song only the deluxe edition has");
    }

    [Test]
    public void EditionsThatFitAPartEquallyAreTheChoiceOfTheOwner()
    {
        var standard = Edition("standard", discs: Disc(1, Songs(1, 10)));
        var deluxe = Edition("deluxe", date: "2010", discs: Disc(1, Songs(1, 14)));
        var tracks = new[] { Heard(1), Heard(2), Heard(3) };

        var decision = Decide(tracks, deluxe, standard)!;
        Assert.That(decision.Sure, Is.False);
        Assert.That(decision.Choices.Select(c => c.Edition.Id), Is.EqualTo(new[] { "standard", "deluxe" }));

        var chosen = AlbumRegroupPlanner.Decide([(Group(), [standard, deluxe])], tracks, "deluxe")!;
        Assert.That((chosen.Sure, chosen.Best.Edition.Id), Is.EqualTo((true, "deluxe")));
    }

    [Test]
    public void TheEditionTheFilesAreGatheredInAlreadyStays()
    {
        var standard = Edition("standard", discs: Disc(1, Songs(1, 10)));
        var deluxe = Edition("deluxe", date: "2010", discs: Disc(1, Songs(1, 14)));
        var late = Heard(4);
        RegroupTrack Known(int song) => Heard(song, "Out of It", song) is var t ? t with { InCohort = false, Tags = t.Tags with { ReleaseMbid = "deluxe" } } : null!;

        var decision = Decide([late, Known(1), Known(2)], standard, deluxe)!;

        Assert.That((decision.Sure, decision.Best.Edition.Id, decision.Best.Matched), Is.EqualTo((true, "deluxe", 3)));
    }

    [Test]
    public void TheEditionTheFilesNameGoesBeforeALargerOne()
    {
        var standard = Edition("standard", discs: Disc(1, Songs(1, 10)));
        var deluxe = Edition("deluxe", "Out of It (Deluxe)", "2010", discs: Disc(1, Songs(1, 14)));
        RegroupTrack Named(int song) => Heard(song, "Out of It", song) is var t ? t with { Tags = t.Tags with { ReleaseMbid = "standard" } } : null!;

        var decision = Decide([Named(1), Named(2), Heard(13)], deluxe, standard)!;

        Assert.That((decision.Sure, decision.Best.Edition.Id), Is.EqualTo((true, "standard")));
    }

    [Test]
    public void EditionsWithOtherRecordingsUnderTheSameTitlesAreTheChoiceOfTheOwner()
    {
        var studio = Edition("studio", discs: Disc(1, Songs(1, 4)));
        var rerecorded = Edition("rerecorded", date: "2018", discs: Disc(1, [.. Songs(1, 2), ("rec13", "Song number charlie"), ("rec14", "Song number delta")]));

        var decision = Decide([Heard(1), Heard(2)], studio, rerecorded)!;

        Assert.That(decision.Choices.Select(c => c.Edition.Id), Is.EqualTo(new[] { "studio", "rerecorded" }));
    }

    [Test]
    public void RecordingsThatOnlyTheTagsNameAreOfferedUnlessTheTagsAgreeInEverything()
    {
        var edition = Edition("e", discs: Disc(1, Songs(1, 10)));
        RegroupTrack Tagged(int song, int? number = null, string? release = null) =>
            Heard(song, release is null ? null : "Out of It", number) is var t ? t with { Heard = false, Tags = t.Tags with { ReleaseMbid = release } } : null!;

        Assert.That(Decide([Tagged(1), Tagged(2)], edition), Is.Not.Null.And.Property(nameof(RegroupDecision.Sure)).False, "stale tags prove nothing");
        Assert.That(Decide([Heard(1), Tagged(2)], edition)!.Sure, Is.False, "one song is on many albums");
        Assert.That(Decide([Heard(1), Heard(2), Tagged(3)], edition)!.Sure, Is.True);
        Assert.That(Decide([Tagged(1, 1, "e"), Tagged(2, 2, "e")], edition)!.Sure, Is.True, "the edition, the number, the title and the length agree");
        Assert.That(Decide([Tagged(1, 1, "e"), Tagged(2, 5, "e")], edition)!.Sure, Is.False, "a number does not");

        var stranger = Heard(3, number: 3) is var t ? t with { Recording = null, Heard = false, Contradicted = true } : null!;
        Assert.That(Decide([Heard(1), Heard(2), stranger], edition)!.Best.Matches.Select(m => m.Track), Does.Not.Contain(stranger), "its sound is another recording");
    }

    private static RegroupTrack Copied(int song, string release, int? number = null) =>
        Heard(song, "Out of It", number) is var t ? t with { Heard = false, Tags = t.Tags with { ReleaseMbid = release } } : null!;

    [Test]
    public void AnEditionOnlyTheTagsNameDoesNotGoBeforeTheOthersUntilTheFilesAgree()
    {
        var standard = Edition("standard", discs: Disc(1, Songs(1, 10)));
        var other = Edition("other", discs: Disc(1, [.. Songs(1, 9), ("rec11", "Song number kilo")]));

        // The number of the copied tags is wrong, so they prove nothing about the edition they name.
        var doubtful = Decide([Heard(1), Heard(2), Copied(3, "other", 7)], standard, other)!;
        Assert.That(doubtful.Sure, Is.False);
        Assert.That(doubtful.Choices.Select(c => c.Edition.Id), Is.EquivalentTo(new[] { "standard", "other" }));

        var agreed = Decide([Heard(1), Heard(2), Copied(3, "other", 3)], standard, other)!;
        Assert.That((agreed.Sure, agreed.Best.Edition.Id), Is.EqualTo((true, "other")));
    }

    [Test]
    public void OnlyTracksWithAProofOfTheirOwnAreGatheredWithoutTheOwner()
    {
        var edition = Edition("e", discs: Disc(1, Songs(1, 10)));
        var (first, second) = (Heard(1), Heard(2));
        var (copied, agreed) = (Copied(3, "", 7), Copied(4, "", 4));

        var decision = Decide([first, second, copied, agreed], edition)!;

        Assert.That(decision.Sure);
        Assert.That(decision.Best.Matches.Select(m => m.Track), Is.EqualTo(new[] { first, second, agreed }));
        var chosen = AlbumRegroupPlanner.Decide([(Group(), [edition])], [first, second, copied, agreed], "e")!;
        Assert.That(chosen.Best.Matches.Select(m => m.Track), Is.EqualTo(new[] { first, second, copied, agreed }), "the owner sees them all and chooses");
    }

    [Test]
    public void TheBetterCopyOfAGatheredTrackIsOneThatIsGatheredToo()
    {
        var heard = Heard(1);
        var copied = Copied(1, "", 7) with { Lossless = true };

        var decision = Decide([heard, Heard(2), copied], Edition("e", discs: Disc(1, Songs(1, 10))))!;

        Assert.That(decision.Best.Matches.Select(m => (m.Track.FileId == copied.FileId, m.LesserOf)), Is.All.EqualTo((false, (long?)null)));
    }

    [Test]
    public void AnAlbumThatWinsOnlyByTracksWithoutAProofIsOffered()
    {
        var album = (Group("album"), (IReadOnlyList<MbRelease>)[Edition("album-e", discs: Disc(1, Songs(1, 10)))]);
        var other = (Group("other", "Night"), (IReadOnlyList<MbRelease>)[Edition("other-e", "Night", discs: Disc(1, [.. Songs(1, 2), .. Songs(5, 9)]))]);

        Assert.That(AlbumRegroupPlanner.Decide([album, other], [Heard(1), Heard(2), Copied(3, "", 7)])!.Sure, Is.False);
        Assert.That(AlbumRegroupPlanner.Decide([album, other], [Heard(1), Heard(2), Heard(3)])!.Sure, Is.True);
    }

    [Test]
    public void ATrackOfAnotherEditionOfTheLibraryIsNotPulledOutOfIt()
    {
        var other = Heard(4, "Out of It") is var t ? t with { InCohort = false, Tags = t.Tags with { ReleaseMbid = "remaster" } } : null!;
        var decision = Decide([Heard(1), Heard(2), other], Edition("e", discs: Disc(1, Songs(1, 10))))!;
        Assert.That(decision.Best.Matches.Select(m => m.Track), Does.Not.Contain(other));
    }

    [Test]
    public void OneTracklistInOtherCountriesIsOneEditionAndOnOtherDiscsItIsNot()
    {
        var vinyl = Edition("vinyl", date: "2007", discs: [Disc(1, Songs(1, 5)), Disc(2, Songs(6, 10))]);
        var japan = Edition("japan", date: "2009", country: "JP", discs: Disc(1, Songs(1, 10)));
        var first = Edition("first", date: "2008", discs: Disc(1, Songs(1, 10)));

        var untagged = Decide([Heard(1), Heard(7)], vinyl, japan, first)!;
        Assert.That(untagged.Choices.Select(c => c.Edition.Id), Is.EqualTo(new[] { "vinyl", "first" }), "two discs or one: the owner knows");
        Assert.That(Decide([Heard(1), Heard(7)], japan, first) is { Sure: true, Best.Edition.Id: "first" }, "the same recordings in the same places");

        var year = Decide([Heard(1, year: 2009), Heard(7, year: 2009)], vinyl, japan, first)!;
        Assert.That((year.Sure, year.Best.Edition.Id), Is.EqualTo((true, "japan")), "the year of the tags decides");

        var sides = Decide([Heard(1, number: 1, disc: 1), Heard(7, number: 2, disc: 2)], vinyl, japan, first)!;
        Assert.That((sides.Sure, sides.Best.Edition.Id), Is.EqualTo((true, "vinyl")), "and so do the numbers");
    }

    [Test]
    public void AnAlbumGoesBeforeACompilationWithTheSameSongs()
    {
        var album = (Group("album"), (IReadOnlyList<MbRelease>)[Edition("album-e", discs: Disc(1, Songs(1, 10)))]);
        var best = (Group("best", "Best of Brad", secondary: "Compilation"), (IReadOnlyList<MbRelease>)[Edition("best-e", "Best of Brad", "2005", discs: Disc(1, Songs(1, 12)))]);

        Assert.That(AlbumRegroupPlanner.Decide([best, album], [Heard(1), Heard(2), Heard(3)])!.Best.Group.Id, Is.EqualTo("album"));

        var tagged = AlbumRegroupPlanner.Decide([best, album], [Heard(1, "Best of Brad"), Heard(2, "Best of Brad"), Heard(3)])!;
        Assert.That((tagged.Sure, tagged.Best.Group.Id), Is.EqualTo((true, "best")), "the tags name the compilation");
    }

    [Test]
    public void ACompilationWithoutAWordOfTheTagsIsOfferedOrLeftAlone()
    {
        var best = (Group("best", "Best of Brad", secondary: "Compilation"), (IReadOnlyList<MbRelease>)[Edition("best-e", "Best of Brad", "2005", discs: Disc(1, Songs(1, 10)))]);

        Assert.That(AlbumRegroupPlanner.Decide([best], [Heard(1), Heard(2)]), Is.Null, "two songs of it");
        Assert.That(AlbumRegroupPlanner.Decide([best], [.. Enumerable.Range(1, 6).Select(i => Heard(i))])!.Sure, Is.False, "more than half of it");
        Assert.That(AlbumRegroupPlanner.Decide([best], [.. Enumerable.Range(1, 9).Select(i => Heard(i))])!.Sure, Is.True, "nearly all of it");
    }

    [Test]
    public void ARepeatedRecordingStandsWhereItsNumberSays()
    {
        (string, string)[] songs = [("rec1", "Intro"), ("rec2", "Two"), ("rec3", "Three"), ("rec1", "Intro (reprise)")];
        var edition = Edition("e", discs: Disc(1, songs));

        Assert.That(Places(Decide([Heard(1, number: 4), Heard(2)], edition)!.Best), Is.EqualTo(new[] { (1, 2), (1, 4) }));
        Assert.That(Places(Decide([Heard(1, path: "/m/Library/x/04 - intro.mp3"), Heard(2)], edition)!.Best), Is.EqualTo(new[] { (1, 2), (1, 4) }));
        Assert.That(Places(Decide([Heard(1), Heard(2)], edition)!.Best), Is.EqualTo(new[] { (1, 1), (1, 2) }), "nothing says where");
        Assert.That(Places(Decide([Heard(1, number: 1), Heard(1, number: 4), Heard(2)], edition)!.Best), Is.EqualTo(new[] { (1, 1), (1, 2), (1, 4) }));
    }

    [Test]
    public void AnotherLengthIsAnotherVersion()
    {
        var edition = Edition("e", discs: Disc(1, Songs(1, 10)));
        var longer = Heard(3) is var t ? t with { DurationMs = t.DurationMs + 7_001 } : null!;
        var close = Heard(4) is var u ? u with { DurationMs = u.DurationMs + 6_999 } : null!;

        var plan = Decide([Heard(1), Heard(2), longer, close], edition)!.Best;

        Assert.That(Places(plan), Is.EqualTo(new[] { (1, 1), (1, 2), (1, 4) }));
    }

    [Test]
    public void AnUnrecognizedTrackNeedsItsNumberItsTitleAndItsLength()
    {
        var edition = Edition("e", discs: Disc(1, Songs(1, 10)));
        RegroupTrack Unknown(int song, int? number, long shift = 0, bool cohort = true) =>
            Heard(song, number: number) is var t ? t with { Recording = null, DurationMs = t.DurationMs + shift, InCohort = cohort } : null!;

        Assert.That(Places(Decide([Heard(1), Heard(2), Unknown(3, 3)], edition)!.Best), Is.EqualTo(new[] { (1, 1), (1, 2), (1, 3) }));
        foreach (var (track, why) in new[]
        {
            (Unknown(3, null), "no number"), (Unknown(3, 4), "the number of another song"), (Unknown(3, 3, shift: 9_000), "another length"),
            (Unknown(3, 3, cohort: false), "it did not come with the album"), (Unknown(2, 2), "the place is taken"),
        })
        {
            Assert.That(Places(Decide([Heard(1), Heard(2), track], edition)!.Best), Is.EqualTo(new[] { (1, 1), (1, 2) }), why);
        }
    }

    [Test]
    public void ATrackOfAnotherAlbumStaysThere()
    {
        var live = Heard(3, "Live in Ottawa");
        var plan = Decide([Heard(1), Heard(2, "OUT OF IT"), live], Edition("e", discs: Disc(1, Songs(1, 10))))!.Best;
        Assert.That(plan.Matches.Select(m => m.Track), Does.Not.Contain(live));
        Assert.That(plan.Matched, Is.EqualTo(2));
    }

    [TestCase(null)]
    [TestCase("CD1")]
    [TestCase("Unknown Album")]
    [TestCase("Out Of It [2008]")]
    [TestCase("Brad Sucks")]
    [TestCase("Brad Sucks - Out of It")]
    public void AnAlbumTagThatSaysNothingOrTheSameDoesNotKeepATrackOut(string? album) =>
        Assert.That(Decide([Heard(1), Heard(2, album)], Edition("e", discs: Disc(1, Songs(1, 10))))?.Best.Matched, Is.EqualTo(2));

    [TestCase("Группа крови", "Gruppa krovi", true)]
    [TestCase("Dark Side of the Moon", "The Dark Side of the Moon", true)]
    [TestCase("Greatest Hits 1", "Greatest Hits 2", false)]
    [TestCase("It", "Out of It", false)]
    [TestCase("Out of It", "Into It", false)]
    public void AlbumNamesAgreeAcrossScriptsButNotAcrossVolumes(string tag, string title, bool agree) =>
        Assert.That(AlbumRegroupPlanner.AlbumAgrees(tag, title), Is.EqualTo(agree));

    [Test]
    public void OfTwoCopiesTheOneWithoutLossIsTheBetter()
    {
        var mp3 = Heard(1);
        var flac = Heard(1) with { Lossless = true };
        var plan = Decide([mp3, flac, Heard(2)], Edition("e", discs: Disc(1, Songs(1, 10))))!.Best;

        Assert.That(plan.Matched, Is.EqualTo(2));
        Assert.That(plan.Matches.Single(m => m.Track == mp3).LesserOf, Is.EqualTo(flac.FileId));
        Assert.That(plan.Matches.Single(m => m.Track == flac).LesserOf, Is.Null);
    }

    [Test]
    public void WhatTheOwnerKeepsIsNoProof()
    {
        var edition = Edition("e", discs: Disc(1, Songs(1, 10)));
        Assert.That(Decide([Heard(1) with { Protected = true }, Heard(2)], edition), Is.Null);
        Assert.That(Decide([Heard(1) with { Protected = true }, Heard(2), Heard(3)], edition)!.Best.Matched, Is.EqualTo(3));
    }

    [Test]
    public void ATracklistThatIsNotWholeIsNotUsed()
    {
        var cut = Edition("e", discs: new MbMedium(1, 10, Disc(1, Songs(1, 4)).Tracks));
        Assert.That(Decide([Heard(1), Heard(2)], cut), Is.Null);
    }

    [Test]
    public void TheTagsOfAnAlbumLeaveTheSongAlone()
    {
        var edition = Edition("e", discs: [Disc(1, Songs(1, 5)), Disc(2, Songs(6, 9))]);
        var track = Heard(7, number: 44);
        var plan = Decide([track, Heard(1)], edition)!.Best;

        var edit = RegroupTags.Of(plan, plan.Matches.Single(m => m.Track == track));

        Assert.Multiple(() =>
        {
            Assert.That((edit.DiscNumber, edit.DiscTotal, edit.TrackNumber, edit.TrackTotal), Is.EqualTo(((int?)2, (int?)2, (int?)2, (int?)4)), "the total is the one of the disc");
            Assert.That((edit.Album, edit.AlbumArtist, edit.Date, edit.ReleaseMbid), Is.EqualTo(("Out of It", Artist, "2008-09-01", "e")));
            Assert.That((edit.Title, edit.Artist, edit.Genre, edit.Comment), Is.EqualTo(((string?)null, (string?)null, (string?)null, (string?)null)));
            Assert.That(edit.Compilation, Is.False);
        });
    }

    [Test]
    public void VariousArtistsMakeACompilation()
    {
        var edition = Edition("e", discs: Disc(1, Songs(1, 3))) with { Credits = [new MbCredit("Various Artists", AlbumRegroupPlanner.VariousArtistsMbid, "")] };
        var plan = AlbumRegroupPlanner.Decide([(Group(secondary: "Compilation"), [edition])], [Heard(1), Heard(2), Heard(3)])!.Best;
        var edit = RegroupTags.Of(plan, plan.Matches[0]);
        Assert.That((edit.Compilation, edit.AlbumArtist, edit.Artist), Is.EqualTo(((bool?)true, "Various Artists", (string?)null)));
    }
}
