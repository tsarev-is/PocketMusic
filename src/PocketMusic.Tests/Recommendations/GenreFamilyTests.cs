using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// The family of a recording: from its tags, then from what the model heard, then from its artist.
/// </summary>
public sealed class GenreFamilyTests
{
    [TestCase("Hip Hop---Trap", nameof(GenreFamily.HipHop))]
    [TestCase("Electronic---Dubstep", nameof(GenreFamily.Electronic))]
    [TestCase("Electronic---Grime", nameof(GenreFamily.HipHop))]
    [TestCase("Hip Hop---Grime", nameof(GenreFamily.HipHop))]
    [TestCase("Hip Hop---Trip Hop", nameof(GenreFamily.Electronic))]
    [TestCase("Classical---Choral", nameof(GenreFamily.Classical))]
    [TestCase("Rock---Shoegaze", nameof(GenreFamily.Rock))]
    [TestCase("Folk, World, & Country---Celtic", nameof(GenreFamily.Folk))]
    [TestCase("Something---Else", nameof(GenreFamily.Unknown))]
    public void TheWholeLabelOfTheModelIsMatchedBeforeItsParent(string label, string family) =>
        Assert.That(GenreFamilies.OfLabel(label), Is.EqualTo(Enum.Parse<GenreFamily>(family)));

    [TestCase("Рэп", nameof(GenreFamily.HipHop), true)]
    [TestCase("Хип-хоп", nameof(GenreFamily.HipHop), false)]
    [TestCase("Русский рэп", nameof(GenreFamily.HipHop), true)]
    [TestCase("Дабстеп", nameof(GenreFamily.Electronic), true)]
    [TestCase("Melodic Dubstep", nameof(GenreFamily.Electronic), true)]
    [TestCase("Классическая музыка", nameof(GenreFamily.Classical), false)]
    [TestCase("Electronic", nameof(GenreFamily.Electronic), false)]
    [TestCase("Pop Rap", nameof(GenreFamily.HipHop), true)]
    [TestCase("Indie Rock", nameof(GenreFamily.Rock), true)]
    [TestCase("Hip Hop---Trap", nameof(GenreFamily.HipHop), true)]
    [TestCase("Grime", nameof(GenreFamily.HipHop), true)]
    public void ATagNamesItsFamily(string tag, string family, bool specific) =>
        Assert.That(GenreFamilies.OfTag(TextNormalizer.Normalize(tag)), Is.EqualTo((Enum.Parse<GenreFamily>(family), specific)));

    [TestCase("Electro")]
    [TestCase("Industrial")]
    [TestCase("Мои любимые")]
    [TestCase("Instrumental")]
    [TestCase("Vocal")]
    [TestCase("Soundtrack")]
    [TestCase("Саундтрек")]
    [TestCase("Experimental")]
    public void ATagOfSeveralFamiliesOrOfNoneNamesNothing(string tag) => Assert.That(GenreFamilies.OfTag(TextNormalizer.Normalize(tag)), Is.Null);

    [Test]
    public void AWordThatTellsHowItSoundsNamesAFamilyOnlyInTheWholeLabel()
    {
        static string[] Tags(params string[] tags) => [.. tags.Select(TextNormalizer.Normalize)];
        SoundStyle[] classical = [new("Classical---Modern", 0.5), new("Hip Hop---Instrumental", 0.05)];

        Assert.That(GenreFamilies.OfRecording(Tags("Classical", "Instrumental"), classical), Is.EqualTo(GenreFamily.Classical), "instrumental music is not hip hop");
        Assert.That(GenreFamilies.OfRecording(Tags("Classical", "Instrumental"), null), Is.EqualTo(GenreFamily.Classical));
        Assert.That(GenreFamilies.OfRecording(Tags("Instrumental"), null), Is.Null);
        Assert.That(GenreFamilies.OfRecording(Tags("Hip Hop---Instrumental"), null), Is.EqualTo(GenreFamily.HipHop));
        Assert.That(GenreFamilies.OfLabel("Hip Hop---Instrumental"), Is.EqualTo(GenreFamily.HipHop));
    }

    [Test]
    public void TheTagsSpeakFirstAndTheModelDecidesWhatTheyLeaveOpen()
    {
        static string[] Tags(params string[] tags) => [.. tags.Select(TextNormalizer.Normalize)];
        SoundStyle[] rap = [new("Hip Hop---Trap", 0.4), new("Electronic---Dubstep", 0.1)];

        Assert.That(GenreFamilies.OfRecording(Tags("Рэп", "Electronic"), null), Is.EqualTo(GenreFamily.HipHop), "rap with electronic production: the specific tag wins");
        Assert.That(GenreFamilies.OfRecording(Tags("Hip Hop", "Electronic"), null), Is.EqualTo(GenreFamily.Unknown), "two broad tags disagree");
        Assert.That(GenreFamilies.OfRecording(Tags("Hip Hop", "Electronic"), rap), Is.EqualTo(GenreFamily.HipHop), "the model chooses between them");
        Assert.That(GenreFamilies.OfRecording(Tags("Rock", "Pop"), rap), Is.EqualTo(GenreFamily.Unknown), "but only between them");
        Assert.That(GenreFamilies.OfRecording(Tags("Дабстеп"), rap), Is.EqualTo(GenreFamily.Electronic), "a tag the owner gave is surer than the model");
        Assert.That(GenreFamilies.OfRecording([], rap), Is.EqualTo(GenreFamily.HipHop));
        Assert.That(GenreFamilies.OfRecording([], [new("Hip Hop---Trap", 0.3), new("Electronic---Dubstep", 0.2)]), Is.EqualTo(GenreFamily.Unknown), "no clear lead");
        Assert.That(GenreFamilies.OfRecording([], [new("Hip Hop---Trap", 0.1)]), Is.Null, "too unsure: nothing told");
        Assert.That(GenreFamilies.OfRecording(Tags("Мои любимые"), null), Is.Null);
    }

    [Test]
    public void AnArtistTellsTheFamilyOnlyOfWhatNothingElseTellsAndOnlyWhenItsRecordingsAgree()
    {
        static (long, long?, IReadOnlyList<string>, IReadOnlyList<SoundStyle>?) Of(long id, long artist, string? tag = null) =>
            (id, artist, tag is null ? [] : [TextNormalizer.Normalize(tag)], null);

        var families = GenreFamilies.Resolve([
            Of(1, 10, "рэп"), Of(2, 10, "рэп"), Of(3, 10, "trap"), Of(4, 10), Of(5, 10, "Hip Hop"), Of(6, 10, "Hip Hop") with { Item3 = [TextNormalizer.Normalize("Hip Hop"), "electronic"] },
            Of(11, 20, "рэп"), Of(12, 20, "рэп"), Of(13, 20),
            Of(21, 30, "рэп"), Of(22, 30, "дабстеп"), Of(23, 30, "рок"), Of(24, 30)]);

        Assert.That(families[4], Is.EqualTo(GenreFamily.HipHop), "four rap recordings of its artist");
        Assert.That(families[6], Is.EqualTo(GenreFamily.Unknown), "the tags of the recording itself disagree: the artist does not decide");
        Assert.That(families[13], Is.EqualTo(GenreFamily.Unknown), "two recordings are too few");
        Assert.That(families[24], Is.EqualTo(GenreFamily.Unknown), "an artist of three kinds of music");
    }
}
