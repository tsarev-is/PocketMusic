using PocketMusic.Core.Text;

namespace PocketMusic.Tests.Localization;

public sealed class UiLanguageTests
{
    [TestCase("", "en-US", "en")]
    [TestCase("", "ru-RU", "ru")]
    [TestCase("", "de-DE,ru-RU", "en")]
    [TestCase("", "uk-UA", "en")]
    [TestCase("ru", "en-US", "ru")]
    [TestCase("en", "ru-RU", "en")]
    [TestCase("ru-RU", "de-DE", "ru")]
    [TestCase("", "", "en")]
    [TestCase("", "ru", "ru")]
    [TestCase("", "en_GB", "en")]
    public void PicksTheAppLanguageThenTheFirstSystemLanguage(string app, string system, string expected) =>
        Assert.That(UiLanguage.Resolve(List(app), List(system)), Is.EqualTo(expected));

    [TestCase("", "de-DE,ru-RU", true)]
    [TestCase("", "uk-UA", true)]
    [TestCase("", "ru-RU,de-DE", false)]
    [TestCase("", "en-US", false)]
    [TestCase("ru", "de-DE", false)]
    public void PinsAndroidResourcesOnlyWhenTheSystemLanguageIsNeither(string app, string system, bool pinned) =>
        Assert.That(UiLanguage.PinsAndroidResources(List(app), List(system)), Is.EqualTo(pinned));

    [Test]
    public void CulturesOfTheLanguages()
    {
        Assert.That(UiLanguage.Culture(UiLanguage.Russian).Name, Is.EqualTo("ru-RU"));
        Assert.That(UiLanguage.Culture(UiLanguage.English).Name, Is.EqualTo("en-US"));
        Assert.That(TextFormat.For(UiLanguage.Culture(UiLanguage.Russian)), Is.SameAs(TextFormat.Russian));
        Assert.That(TextFormat.For(System.Globalization.CultureInfo.GetCultureInfo("de-DE")), Is.SameAs(TextFormat.English));
    }

    private static string[] List(string tags) => tags.Length == 0 ? [] : tags.Split(',');
}
