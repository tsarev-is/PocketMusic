using System.Text;
using PocketMusic.Core.InternetRadio;

namespace PocketMusic.Tests.InternetRadio;

/// <summary>
/// «исполнитель - название» from the metadata of a stream, and the fillers that are no track.
/// </summary>
public sealed class IcyTitleTests
{
    [TestCase("Кино - Группа крови", "Кино", "Группа крови")]
    [TestCase("  Сплин  -  Выхода нет ", "Сплин", "Выхода нет")]
    [TestCase("Guns N' Roses - Don't Cry", "Guns N' Roses", "Don't Cry")]
    [TestCase("AC/DC - Back In Black - Remastered", "AC/DC", "Back In Black - Remastered")]
    [TestCase("Jazz standards all night", null, "Jazz standards all night")]
    [TestCase("Radio Jazz - Miles Davis", null, "Miles Davis")]
    public void AnArtistAndATitleAreSplitAtTheFirstSeparator(string raw, string? artist, string title)
    {
        var parsed = IcyTitle.Parse(raw, "Radio Jazz");
        Assert.That(parsed, Is.EqualTo(new IcyTitle(artist, title)));
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase(" - ")]
    [TestCase("Radio Jazz")]
    [TestCase("radio jazz")]
    [TestCase("Реклама")]
    [TestCase("Unknown - Unknown")]
    [TestCase("https://radiojazzfm.ru")]
    [TestCase("adw_ad='true'")]
    [TestCase("***")]
    public void FillersAreNoTrack(string raw) => Assert.That(IcyTitle.Parse(raw, "Radio Jazz"), Is.Null, raw);

    [Test]
    public void TheDisplayIsTheTextOfTheScreens() =>
        Assert.That(IcyTitle.Parse("Кино - Группа крови", null)!.Display, Is.EqualTo("Кино - Группа крови"));

    [Test]
    public void AMetadataBlockIsReadInUtf8OrInTheOldCyrillicEncoding()
    {
        var utf8 = Encoding.UTF8.GetBytes("StreamTitle='Кино - Группа крови';StreamUrl='';\0\0\0");
        Assert.That(IcyTitle.FromBlock(utf8, "Radio"), Is.EqualTo(new IcyTitle("Кино", "Группа крови")));

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var cp1251 = Encoding.GetEncoding(1251).GetBytes("StreamTitle='Сплин - Выхода нет';");
        Assert.That(IcyTitle.FromBlock(cp1251, "Radio"), Is.EqualTo(new IcyTitle("Сплин", "Выхода нет")));

        var quoted = Encoding.UTF8.GetBytes("StreamTitle='Guns N' Roses - Don't Cry';");
        Assert.That(IcyTitle.FromBlock(quoted, "Radio"), Is.EqualTo(new IcyTitle("Guns N' Roses", "Don't Cry")));
        Assert.That(IcyTitle.FromBlock(Encoding.UTF8.GetBytes("StreamUrl='https://x';"), "Radio"), Is.Null);
        Assert.That(IcyTitle.FromBlock(Encoding.UTF8.GetBytes("StreamTitle='';"), "Radio"), Is.Null);
    }
}
