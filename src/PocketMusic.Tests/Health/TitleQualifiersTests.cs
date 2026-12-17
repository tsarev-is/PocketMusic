using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Tests.Health;

/// <summary>
/// MusicBrainz names the song, the tags say which version of it the file is: that does not get lost.
/// </summary>
public sealed class TitleQualifiersTests
{
    [TestCase("karma police", "Karma Police", "Karma Police")]
    [TestCase("Song (Remastered 2011)", "Song", "Song (Remastered 2011)")]
    [TestCase("song - 2011 Remaster", "Song", "Song - 2011 Remaster")]
    [TestCase("song [Live]", "Song", "Song [Live]")]
    [TestCase("song (feat. Guest)", "Song", "Song (feat. Guest)")]
    [TestCase("song feat. Guest", "Song", "Song feat. Guest")]
    [TestCase("song (Someone Remix)", "Song", "Song (Someone Remix)")]
    [TestCase("song (Radio Edit)", "Song", "Song (Radio Edit)")]
    [TestCase("song (Mono)", "Song", "Song (Mono)")]
    [TestCase("song (Explicit)", "Song", "Song (Explicit)")]
    [TestCase("song (feat. Guest) [Remastered 2011]", "Song", "Song (feat. Guest) [Remastered 2011]")]
    [TestCase("song (Remastered 2011)", "Song (2011 remaster)", "Song (Remastered 2011)")]
    [TestCase("song (Remastered 2011)", "Song (feat. Guest)", "Song (feat. Guest) (Remastered 2011)")]
    [TestCase("песня (Ремастер 2011)", "Песня", "Песня (Ремастер 2011)")]
    [TestCase("Live and Let Die", "Live and Let Die", "Live and Let Die")]
    [TestCase("song", "Song (album version)", "Song (album version)")]
    [TestCase("Track 01", "Song", "Song")]
    [TestCase("Song Live at Wembley", "Song (Live at Wembley)", "Song (Live at Wembley)")]
    [TestCase("song live", "Song (Live at Wembley)", "Song (Live at Wembley)")]
    [TestCase("Song (Live at Wembley)", "Song Live at Wembley", "Song Live at Wembley")]
    [TestCase("Live and Let Die (Live)", "Live and Let Die", "Live and Let Die (Live)")]
    public void TheVersionOfTheTagsStays(string local, string provided, string expected) =>
        Assert.That(TitleQualifiers.Merge(local, provided), Is.EqualTo((expected, true)));

    [TestCase("Song (Live)", "Song (acoustic)")]
    [TestCase("Song (Live at Wembley)", "Song (live in Paris)")]
    [TestCase("Song (Remastered 2011)", "Song (2018 remaster)")]
    [TestCase("Song (A Remix)", "Song (B remix)")]
    [TestCase("Song (feat. One)", "Song (feat. Two)")]
    [TestCase("Song Live", "Song")]
    [TestCase("Song 2", "Song")]
    [TestCase("Song (From the Film)", "Song")]
    [TestCase("Song Live at Wembley", "Song Live in Paris")]
    [TestCase("Song Live at Wembley", "Song (Live in Paris)")]
    [TestCase("Song Live at Wembley", "Song (Live)")]
    [TestCase("Song (Live at Wembley)", "Song Live in Paris")]
    [TestCase("Song (A Remix)", "Song B Remix")]
    public void AnotherVersionIsAQuestion(string local, string provided) =>
        Assert.That(TitleQualifiers.Merge(local, provided), Is.EqualTo((provided, false)));
}
