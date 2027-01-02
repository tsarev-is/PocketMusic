using PocketMusic.Core.Text;

namespace PocketMusic.Tests.Localization;

public sealed class UiLanguageTests
{
    [TestCase("", "en-US", "en")]
    [TestCase("", "ru-RU", "ru")]
    [TestCase("", "de-DE,ru-RU", "de")]
    [TestCase("", "pt-PT", "pt")]
    [TestCase("", "es-419,en-US", "es")]
    [TestCase("tr", "en-US", "tr")]
    [TestCase("", "pl-PL", "pl")]
    [TestCase("", "fr-FR,ru-RU", "en")]
    [TestCase("", "uk-UA", "en")]
    [TestCase("ru", "en-US", "ru")]
    [TestCase("en", "ru-RU", "en")]
    [TestCase("ru-RU", "de-DE", "ru")]
    [TestCase("", "", "en")]
    [TestCase("", "ru", "ru")]
    [TestCase("", "en_GB", "en")]
    public void PicksTheAppLanguageThenTheFirstSystemLanguage(string app, string system, string expected) =>
        Assert.That(UiLanguage.Resolve(List(app), List(system)), Is.EqualTo(expected));

    [TestCase("", "fr-FR,ru-RU", true)]
    [TestCase("", "de-DE,ru-RU", false)]
    [TestCase("", "uk-UA", true)]
    [TestCase("", "ru-RU,de-DE", false)]
    [TestCase("", "en-US", false)]
    [TestCase("ru", "de-DE", false)]
    public void PinsAndroidResourcesOnlyWhenTheInterfaceHasNotTheSystemLanguage(string app, string system, bool pinned) =>
        Assert.That(UiLanguage.PinsAndroidResources(List(app), List(system)), Is.EqualTo(pinned));

    [Test]
    public void CulturesOfTheLanguages()
    {
        Assert.That(UiLanguage.Culture(UiLanguage.Russian).Name, Is.EqualTo("ru-RU"));
        Assert.That(UiLanguage.Culture(UiLanguage.English).Name, Is.EqualTo("en-US"));
        Assert.That(TextFormat.For(UiLanguage.Culture(UiLanguage.Russian)), Is.SameAs(TextFormat.Russian));
        Assert.That(TextFormat.For(System.Globalization.CultureInfo.GetCultureInfo("fr-FR")), Is.SameAs(TextFormat.English));
        foreach (var language in UiLanguage.All)
        {
            var culture = UiLanguage.Culture(language);
            Assert.That(culture.TwoLetterISOLanguageName, Is.EqualTo(language));
            Assert.That(TextFormat.For(culture).Culture, Is.EqualTo(culture), language);
        }
    }

    private static string[] List(string tags) => tags.Length == 0 ? [] : tags.Split(',');
}
