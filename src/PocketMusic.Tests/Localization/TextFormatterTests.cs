using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Text;

namespace PocketMusic.Tests.Localization;

public sealed class TextFormatterTests
{
    private static readonly ITextFormatter En = TextFormat.English;
    private static readonly ITextFormatter Ru = TextFormat.Russian;

    [TestCase(1, "1 track", "1 трек")]
    [TestCase(2, "2 tracks", "2 трека")]
    [TestCase(5, "5 tracks", "5 треков")]
    [TestCase(11, "11 tracks", "11 треков")]
    [TestCase(21, "21 tracks", "21 трек")]
    [TestCase(101, "101 tracks", "101 трек")]
    [TestCase(0, "0 tracks", "0 треков")]
    [TestCase(12400, "12,400 tracks", "12\u00a0400 треков")]
    public void CountsUseTheFormsOfTheirLanguage(long count, string english, string russian)
    {
        Assert.That(En.Count(count, En.Noun(Noun.Track)), Is.EqualTo(english));
        Assert.That(Ru.Count(count, Ru.Noun(Noun.Track)), Is.EqualTo(russian));
    }

    [Test]
    public void APercentHasASpaceOnlyInRussian() =>
        Assert.That((En.Percent(45), Ru.Percent(45)), Is.EqualTo(("45%", "45\u00a0%")));

    [Test]
    public void RussianFormsFollowUnitsExceptInTheTeens()
    {
        (long N, int Form)[] cases = [(0, 2), (1, 0), (2, 1), (4, 1), (5, 2), (11, 2), (12, 2), (14, 2), (21, 0),
            (22, 1), (25, 2), (101, 0), (104, 1), (111, 2), (112, 2), (1000, 2)];
        foreach (var noun in Enum.GetValues<Noun>())
        {
            var forms = Ru.Noun(noun);
            foreach (var (n, form) in cases)
                Assert.That(Ru.Form(n, forms), Is.EqualTo(new[] { forms.One, forms.Few, forms.Many }[form]), $"{noun} {n}");
        }
    }

    [Test]
    public void EnglishHasOneAndOther()
    {
        foreach (var noun in Enum.GetValues<Noun>())
        {
            var forms = En.Noun(noun);
            Assert.That(En.Form(1, forms), Is.EqualTo(forms.One));
            foreach (var n in new long[] { 0, 2, 5, 11, 21, 101 })
                Assert.That(En.Form(n, forms), Is.EqualTo(forms.Other), $"{noun} {n}");
        }
    }

    [Test, SetCulture("de-DE")]
    public void NumbersAndSiSizesIgnoreAmbientCulture()
    {
        Assert.That(Ru.Number(999), Is.EqualTo("999"));
        Assert.That(Ru.Number(1240), Is.EqualTo("1\u00a0240"));
        Assert.That(Ru.Number(12400.5m), Is.EqualTo("12\u00a0400,5"));
        Assert.That(En.Number(12400.5m), Is.EqualTo("12,400.5"));
        Assert.That(Ru.Size(1_200_000_000), Is.EqualTo("1,2 ГБ"));
        Assert.That(En.Size(1_200_000_000), Is.EqualTo("1.2 GB"));
        Assert.That(Ru.Size(420_000_000), Is.EqualTo("420 МБ"));
        Assert.That(En.Size(420_000_000), Is.EqualTo("420 MB"));
        Assert.That(Ru.Size(10_000_000_000), Is.EqualTo("10 ГБ"));
        Assert.That(En.Size(10_500_000_000, preciseGigabytes: true), Is.EqualTo("10.5 GB"));
        Assert.That(Ru.Size(900), Is.EqualTo("900 Б"));
        Assert.That(En.Size(900), Is.EqualTo("900 B"));
        Assert.That(Ru.Size(999_999), Is.EqualTo("1 МБ"));
        Assert.That(En.Size(1500), Is.EqualTo("1.5 KB"));
    }

    [TestCase("K.R.A aka Kratos", "", false, "K.R.A aka Kratos")]
    [TestCase(" ", "Album", false, "Album")]
    [TestCase("", "  ", false, "")]
    [TestCase("", "", true, "3:45")]
    [TestCase("Artist", "Album", false, "Artist · Album")]
    [TestCase("Artist", "Album", true, "Artist · 3:45")]
    public void TrackSubtitleSeparatesOnlyPresentParts(string artist, string album, bool network, string expected)
    {
        var row = new TrackRowModel("Title", artist, album, TimeSpan.FromSeconds(225)) { FromNetwork = network };
        Assert.That(row.Subtitle, Is.EqualTo(expected));
    }

    [Test]
    public void DurationsInBothLanguages()
    {
        Assert.That(TextFormat.TrackTime(TimeSpan.FromSeconds(225)), Is.EqualTo("3:45"));
        Assert.That(TextFormat.TrackTime(TimeSpan.FromSeconds(3723)), Is.EqualTo("1:02:03"));
        Assert.That(TextFormat.RemainingTime(TimeSpan.FromSeconds(153)), Is.EqualTo("−2:33"));
        Assert.That(Ru.TotalTime(TimeSpan.Zero), Is.EqualTo("0 мин"));
        Assert.That(En.TotalTime(TimeSpan.Zero), Is.EqualTo("0 min"));
        Assert.That(Ru.TotalTime(TimeSpan.FromSeconds(40)), Is.EqualTo("1 мин"));
        Assert.That(Ru.TotalTime(TimeSpan.FromMinutes(72)), Is.EqualTo("1 ч 12 мин"));
        Assert.That(En.TotalTime(TimeSpan.FromMinutes(72)), Is.EqualTo("1 h 12 min"));
        Assert.That(Ru.TotalTime(TimeSpan.FromHours(1)), Is.EqualTo("1 ч"));
        Assert.That(En.TotalTime(TimeSpan.FromHours(1)), Is.EqualTo("1 h"));
        Assert.That(Ru.TotalTime(TimeSpan.FromMinutes(76 * 60 + 10)), Is.EqualTo("3 сут 4 ч"));
        Assert.That(En.TotalTime(TimeSpan.FromMinutes(76 * 60 + 10)), Is.EqualTo("3 d 4 h"));
        Assert.That(Ru.SpokenTime(TimeSpan.FromSeconds(264)), Is.EqualTo("4 минуты 24 секунды"));
        Assert.That(En.SpokenTime(TimeSpan.FromSeconds(264)), Is.EqualTo("4 minutes 24 seconds"));
        Assert.That(En.SpokenTime(TimeSpan.FromSeconds(3661)), Is.EqualTo("1 hour 1 minute 1 second"));
        Assert.That(Ru.SpokenTimeGenitive(TimeSpan.FromSeconds(3661)), Is.EqualTo("1 часа 1 минуты 1 секунды"));
        Assert.That(Ru.SpokenTimeGenitive(TimeSpan.FromSeconds(311)), Is.EqualTo("5 минут 11 секунд"));
    }

    [Test]
    public void RelativeDatesUseThePhonesMidnight()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("phone", TimeSpan.FromHours(3), "phone", "phone");
        var now = new DateTimeOffset(2026, 12, 9, 0, 10, 0, zone.BaseUtcOffset);
        (DateTimeOffset At, string Ru, string En)[] cases =
        [
            (now, "сегодня", "today"),
            (now.AddMinutes(-20), "вчера", "yesterday"),
            (now.AddDays(-2), "2 дня назад", "2 days ago"),
            (now.AddDays(-6), "6 дней назад", "6 days ago"),
            (now.AddDays(-7), "2 декабря", "December 2"),
            (new DateTimeOffset(2025, 3, 12, 12, 0, 0, TimeSpan.Zero), "12 марта 2025", "March 12, 2025"),
        ];
        foreach (var (at, ru, en) in cases)
        {
            Assert.That(Ru.RelativeDate(at, now, zone), Is.EqualTo(ru));
            Assert.That(En.RelativeDate(at, now, zone), Is.EqualTo(en));
        }
    }

    private static ITextFormatter Of(string language) => TextFormat.For(UiLanguage.Culture(language));

    [TestCase("es", "1 canción", "2 canciones", "5 canciones", "21 canciones")]
    [TestCase("pt", "1 música", "2 músicas", "5 músicas", "21 músicas")]
    [TestCase("de", "1 Titel", "2 Titel", "5 Titel", "21 Titel")]
    [TestCase("tr", "1 parça", "2 parça", "5 parça", "21 parça")]
    [TestCase("pl", "1 utwór", "2 utwory", "5 utworów", "21 utworów")]
    public void TheOtherLanguagesCount(string language, string one, string two, string five, string twentyOne)
    {
        var format = Of(language);
        Assert.That(new long[] { 1, 2, 5, 21 }.Select(n => format.Count(n, format.Noun(Noun.Track))), Is.EqualTo(new[] { one, two, five, twentyOne }));
        foreach (var noun in Enum.GetValues<Noun>())
            Assert.That(format.Noun(noun).One, Is.Not.Empty, $"{noun}");
    }

    [Test]
    public void PolishTakesTheFewAfterTwoToFourExceptInTheTeens()
    {
        var format = Of("pl");
        var files = format.Noun(Noun.File);
        Assert.That(new long[] { 2, 4, 22, 104 }.Select(n => format.Form(n, files)), Is.All.EqualTo("pliki"));
        Assert.That(new long[] { 0, 5, 11, 12, 14, 21, 101, 112 }.Select(n => format.Form(n, files)), Is.All.EqualTo("plików"));
        Assert.That(format.SpokenTimeGenitive(TimeSpan.FromSeconds(3722)), Is.EqualTo("1 godziny 2 minut 2 sekund"));
    }

    [TestCase("es", "12.400,5", "45\u00a0%", "3 d 4 h", "hace 3 días", "5 de enero de 2026", "5 de ene.")]
    [TestCase("pt", "12.400,5", "45%", "3 d 4 h", "há 3 dias", "5 de janeiro de 2026", "5 de jan.")]
    [TestCase("de", "12.400,5", "45\u00a0%", "3 Tg. 4 Std.", "vor 3 Tagen", "5. Januar 2026", "5. Jan.")]
    [TestCase("tr", "12.400,5", "%45", "3 g 4 sa", "3 gün önce", "5 Ocak 2026", "5 Oca")]
    [TestCase("pl", "12\u00a0400,5", "45%", "3 d 4 godz.", "3 dni temu", "5 stycznia 2026", "5 sty")]
    public void TheOtherLanguagesWriteNumbersTimesAndDates(string language, string number, string percent, string length, string ago, string date, string shortDate)
    {
        var format = Of(language);
        var day = new DateTime(2026, 1, 5);
        var now = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        Assert.That(format.Number(12400.5m), Is.EqualTo(number));
        Assert.That(format.Percent(45), Is.EqualTo(percent));
        Assert.That(format.TotalTime(TimeSpan.FromHours(76)), Is.EqualTo(length));
        Assert.That(format.RelativeDate(now.AddDays(-3), now, TimeZoneInfo.Utc), Is.EqualTo(ago));
        Assert.That(format.Date(day, withYear: true), Is.EqualTo(date));
        Assert.That(format.ShortDate(day), Is.EqualTo(shortDate));
        Assert.That(Enumerable.Range(1, 12).Select(m => format.MonthName(m)).Distinct().Count(), Is.EqualTo(12));
    }

    [Test]
    public void MonthNames()
    {
        Assert.That(Ru.MonthName(2), Is.EqualTo("февраль"));
        Assert.That(Ru.MonthName(2, genitive: true), Is.EqualTo("февраля"));
        Assert.That(En.MonthName(2), Is.EqualTo("February"));
        Assert.That(En.MonthName(12, genitive: true), Is.EqualTo("December"));
        Assert.That(En.Date(new DateTime(2026, 5, 1), withYear: false), Is.EqualTo("May 1"));
        Assert.That(Ru.Date(new DateTime(2026, 5, 1), withYear: true), Is.EqualTo("1 мая 2026"));
    }

    [Test, SetUICulture("en-US")]
    public void TheCurrentFormatterFollowsTheInterfaceLanguage()
    {
        Assert.That(TextFormat.Current, Is.SameAs(TextFormat.English));
        Assert.That(Nouns.Track.Count(5), Is.EqualTo("5 tracks"));
        Assert.That(TextFormat.TotalTime(TimeSpan.FromMinutes(72)), Is.EqualTo("1 h 12 min"));
        var dates = new RelativeDate(new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddDays(3)), TimeZoneInfo.Utc);
        Assert.That(dates.Format(DateTimeOffset.UnixEpoch.AddDays(3)), Is.EqualTo("today"));
    }

    [Test]
    public void TheTestsRunInRussianByDefault()
    {
        Assert.That(TextFormat.Current, Is.SameAs(TextFormat.Russian));
        Assert.That(Nouns.Track.Count(21), Is.EqualTo("21 трек"));
    }

    [TestCase(264, TrackState.Idle, null, "4 минуты 24 секунды")]
    [TestCase(61, TrackState.Playing, null, "1 минута 1 секунда, играет сейчас")]
    [TestCase(311, TrackState.Paused, null, "5 минут 11 секунд, на паузе")]
    [TestCase(3, TrackState.Idle, "Файл не найден", "3 секунды, файл не найден")]
    [TestCase(0, TrackState.Idle, "Нет в коллекции", "нет в коллекции")]
    public void RowSpeechUsesOnePhrase(int seconds, TrackState state, string? reason, string ending) =>
        Assert.That(TrackSpeech.Format("Karma Police", "Radiohead", TimeSpan.FromSeconds(seconds), state, reason),
            Is.EqualTo("Трек „Karma Police“, исполнитель Radiohead, " + ending));

    [Test, SetUICulture("en-US")]
    public void RowSpeechInEnglish() =>
        Assert.That(TrackSpeech.Format("Karma Police", "Radiohead", TimeSpan.FromSeconds(61), TrackState.Playing, null),
            Is.EqualTo("Track “Karma Police”, artist Radiohead, 1 minute 1 second, playing now"));
}
