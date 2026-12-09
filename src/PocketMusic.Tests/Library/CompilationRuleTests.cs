using PocketMusic.Core.Library.Indexing;

namespace PocketMusic.Tests.Library;

/// <summary>
/// The pure rule «Сборник без признака».
/// </summary>
public sealed class CompilationRuleTests
{
    private static CompilationMember Track(long id, string artist, int? no, int? year = 2016, int? disc = null, string album = "Majestic Casual - Chapter 3")
    {
        return new CompilationMember(id, album.ToLowerInvariant(), year, artist, disc, no);
    }

    private static List<CompilationMember> FortyArtists()
    {
        return Enumerable.Range(1, 40).Select(n => Track(n, "Artist " + n, n)).ToList();
    }

    [Test]
    public void FortyTracksOfFortyArtists_AreOneCompilation()
    {
        var choices = CompilationRule.Evaluate(FortyArtists());

        Assert.Multiple(() =>
        {
            Assert.That(choices, Has.Count.EqualTo(40));
            Assert.That(choices.Values.All(c => c.IsVarious && c.Name == "Various Artists"), Is.True);
        });
    }

    [Test]
    public void ThreeTracksOfThreeArtists_AreACompilation()
    {
        var members = new[] { Track(1, "A", 1), Track(2, "B", 2), Track(3, "C", 3) };

        Assert.That(CompilationRule.Evaluate(members), Has.Count.EqualTo(3));
    }

    [Test]
    public void TwoTracks_AreNotACompilation()
    {
        var members = new[] { Track(1, "A", 1), Track(2, "B", 2) };

        Assert.That(CompilationRule.Evaluate(members), Is.Empty);
    }

    [Test]
    public void ManyTracksOfTwoArtists_AreNotACompilation()
    {
        var members = Enumerable.Range(1, 10).Select(n => Track(n, n % 2 == 0 ? "A" : "B", n)).ToList();

        Assert.That(CompilationRule.Evaluate(members), Is.Empty);
    }

    [Test]
    public void AnArtistWithMoreThanHalfOfTheTracks_IsAnAlbumOfTheirs()
    {
        var members = new[] { Track(1, "A", 1), Track(2, "A", 2), Track(3, "A", 3), Track(4, "A", 4), Track(5, "B", 5), Track(6, "C", 6) };

        Assert.That(CompilationRule.Evaluate(members), Is.Empty);
    }

    [Test]
    public void AnArtistWithExactlyHalfOfTheTracks_DoesNotPrevail()
    {
        var members = new[] { Track(1, "A", 1), Track(2, "A", 2), Track(3, "A", 3), Track(4, "B", 4), Track(5, "C", 5), Track(6, "D", 6) };

        Assert.That(CompilationRule.Evaluate(members), Has.Count.EqualTo(6));
    }

    [Test]
    public void AlbumWithGuests_IsNotACompilation_AndGuestsJoinTheArtist()
    {
        var members = Enumerable.Range(1, 7).Select(n => Track(n, "ODESZA", n)).ToList();
        members.Add(Track(8, "ODESZA feat. Madelyn Grant", 8));
        members.Add(Track(9, "ODESZA & RY X", 9));
        members.Add(Track(10, "ODESZA x Naomi Wild", 10));

        var choices = CompilationRule.Evaluate(members);

        Assert.Multiple(() =>
        {
            Assert.That(choices.Values.Any(c => c.IsVarious), Is.False);
            Assert.That(choices.Keys, Is.EquivalentTo(new long[] { 8, 9, 10 }));
            Assert.That(choices.Values.All(c => c.Name == "ODESZA"), Is.True);
        });
    }

    [TestCase("ODESZA feat. Madelyn Grant", "odesza")]
    [TestCase("ODESZA ft. RY X", "odesza")]
    [TestCase("ODESZA ft RY X", "odesza")]
    [TestCase("ODESZA featuring RY X", "odesza")]
    [TestCase("ODESZA & RY X", "odesza")]
    [TestCase("ODESZA x Naomi Wild", "odesza")]
    [TestCase("ODESZA, Naomi Wild", "odesza")]
    [TestCase("ODESZA (feat. Naomi Wild)", "odesza")]
    [TestCase("  Кино ", "кино")]
    [TestCase("Ёлка", "елка")]
    [TestCase("Max", "max")]
    [TestCase("Maxwell", "maxwell")]
    [TestCase("Alex", "alex")]
    public void MainArtist_CutsTheGuests(string artist, string expected)
    {
        Assert.That(CompilationRule.MainArtist(artist), Is.EqualTo(expected));
    }

    [Test]
    public void GuestsOfOneArtist_CountAsThatArtist()
    {
        // Three «artists» by name, but one main artist: not a compilation.
        var members = new[] { Track(1, "A", 1), Track(2, "A feat. B", 2), Track(3, "A & C", 3), Track(4, "A x D", 4) };

        Assert.That(CompilationRule.Evaluate(members).Values.Any(c => c.IsVarious), Is.False);
    }

    [Test]
    public void SameTitleOfThreeArtists_WithRepeatedNumbers_IsNotACompilation()
    {
        var members = new List<CompilationMember>();
        long id = 1;
        foreach (var artist in new[] { "A", "B", "C" })
        {
            for (var n = 1; n <= 12; n++)
            {
                members.Add(Track(id++, artist, n, 2000, album: "Greatest Hits"));
            }
        }

        Assert.That(CompilationRule.Evaluate(members), Is.Empty);
    }

    [Test]
    public void SameNumberOnDifferentDiscs_IsStillACompilation()
    {
        var members = new[] { Track(1, "A", 1, disc: 1), Track(2, "B", 1, disc: 2), Track(3, "C", 2, disc: 1) };

        Assert.That(CompilationRule.Evaluate(members), Has.Count.EqualTo(3));
    }

    [Test]
    public void SameNumberOnTheSameDisc_BreaksTheCompilation()
    {
        var members = new[] { Track(1, "A", 1), Track(2, "B", 1), Track(3, "C", 2) };

        Assert.That(CompilationRule.Evaluate(members), Is.Empty);
    }

    [Test]
    public void TracksWithoutNumbers_DoNotRepeat()
    {
        var members = new[] { Track(1, "A", null), Track(2, "B", null), Track(3, "C", null) };

        Assert.That(CompilationRule.Evaluate(members), Has.Count.EqualTo(3));
    }

    [Test]
    public void YearMissingOnSomeTracks_SplitsTheGroup()
    {
        var members = new[] { Track(1, "A", 1), Track(2, "B", 2), Track(3, "C", 3, year: null) };

        Assert.That(CompilationRule.Evaluate(members), Is.Empty);
    }

    [Test]
    public void YearMissingOnAllTracks_IsOneGroup()
    {
        var members = new[] { Track(1, "A", 1, year: null), Track(2, "B", 2, year: null), Track(3, "C", 3, year: null) };

        Assert.That(CompilationRule.Evaluate(members), Has.Count.EqualTo(3));
    }

    [Test]
    public void DifferentYears_AreDifferentAlbums()
    {
        var members = new[] { Track(1, "A", 1, 2015), Track(2, "B", 2, 2016), Track(3, "C", 3, 2017) };

        Assert.That(CompilationRule.Evaluate(members), Is.Empty);
    }

    [Test]
    public void TheDecisionDoesNotDependOnTheOrder()
    {
        var members = FortyArtists();
        var shuffled = members.OrderBy(m => (m.Id * 7919) % 41).ToList();

        Assert.That(CompilationRule.Evaluate(shuffled).Keys, Is.EquivalentTo(CompilationRule.Evaluate(members).Keys));
    }
}
