using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Tests.Privacy;

public sealed class SearchIntentTests
{
    [TestCase(true, SearchTrigger.MusicLink, "artist title", 0, true)]
    [TestCase(false, SearchTrigger.MusicLink, "artist title", 0, false)]
    [TestCase(true, SearchTrigger.ScreenOpened, "existing", 5000, false)]
    [TestCase(true, SearchTrigger.TextRestored, "existing", 5000, false)]
    [TestCase(false, SearchTrigger.Typed, "local", 1000, false)]
    [TestCase(false, SearchTrigger.Find, "local", 1000, false)]
    [TestCase(true, SearchTrigger.Typed, "ab", 500, false)]
    [TestCase(true, SearchTrigger.Typed, "abc", 499, false)]
    [TestCase(true, SearchTrigger.Typed, "abc", 500, true)]
    [TestCase(true, SearchTrigger.Pasted, "text", 5000, false)]
    [TestCase(true, SearchTrigger.VoiceResult, "text", 5000, false)]
    [TestCase(true, SearchTrigger.Find, "a", 0, true)]
    [TestCase(true, SearchTrigger.FindInNetwork, "artist", 0, true)]
    [TestCase(true, SearchTrigger.FindArtist, "artist", 0, true)]
    public void OnlyOwnerSearchTriggersProduceAnOutboundIntent(bool networkMode, SearchTrigger action, string text, int idleMs, bool sends)
    {
        var intent = OutboundIntent.Search(networkMode, action, text, TimeSpan.FromMilliseconds(idleMs));
        Assert.That(intent?.Operation, Is.EqualTo(sends ? OutboundOperation.SourceSearch : (OutboundOperation?)null));
    }
}
