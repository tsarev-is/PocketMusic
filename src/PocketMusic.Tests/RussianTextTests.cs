using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Text;

namespace PocketMusic.Tests;

public sealed class RussianTextTests
{
    [Test]
    public void InterfaceCopyUsesTheApprovedPunctuation()
    {
        var src = Path.Combine(RepositoryPaths.Root(), "src");
        var app = Path.Combine(src, "PocketMusic");
        var resources = XDocument.Load(Path.Combine(app, "Resources", "Strings.resx"));
        var rejected = new List<string>();
        var forbidden = new Regex(@"[—✓\u2190-\u21ff\u25b2-\u25c5\u25ec-\u25ee\u2794-\u27bf\u27f0-\u27ff\u2900-\u297f]|->|=>", RegexOptions.CultureInvariant);
        foreach (var data in resources.Root!.Elements("data"))
            Check((string)data.Attribute("name")!, data.Element("value")!.Value);

        foreach (var directory in Directory.EnumerateDirectories(Path.Combine(src, "PocketMusic.Android", "Resources"), "values*"))
            foreach (var path in Directory.EnumerateFiles(directory, "strings.xml"))
                foreach (var entry in XDocument.Load(path).Root!.Elements())
                    Check(Path.GetFileName(directory) + "/" + entry.Attribute("name")?.Value, entry.Value);

        foreach (var path in Sources(app, "*.axaml"))
        {
            var xml = XDocument.Load(path);
            foreach (var attributed in xml.Descendants().Attributes().Where(a => !a.IsNamespaceDeclaration))
                Check(Path.GetFileName(path), attributed.Value);
            foreach (var text in xml.DescendantNodes().OfType<XText>())
                Check(Path.GetFileName(path), text.Value);
        }

        // Consume comments and character literals along with strings so examples and parser tokens are ignored.
        var tokens = new Regex(
            """(?s)//[^\r\n]*|/\*.*?\*/|'(?:\\.|[^'\\])*'|(?<text>\$?(?:"{3,}.*?"{3,}|@"(?:""|[^"])*"|"(?:\\.|[^"\\\r\n])*"))""",
            RegexOptions.CultureInvariant);
        var core = Path.Combine(src, "PocketMusic.Core");
        var uiProjections = new[] { Path.Combine(core, "Acquisition", "LinkOutput.cs"), Path.Combine(core, "Sources", "Imports", "HistoryMatch.cs"),
            Path.Combine(core, "Playback", "Car", "CarTexts.cs") };
        foreach (var path in Sources(app, "*.cs").Concat(Sources(Path.Combine(src, "PocketMusic.Android"), "*.cs")).Concat(uiProjections))
            foreach (Match token in tokens.Matches(File.ReadAllText(path)))
                if (token.Groups["text"].Success)
                {
                    var literal = token.Groups["text"].Value;
                    Check(Path.GetFileName(path), literal.StartsWith('$') ? Regex.Replace(literal, @"(?<!\{)\{[^{}]*\}(?!\})", "") : literal);
                }
        Assert.That(rejected, Is.Empty);

        void Check(string location, string value)
        {
            if (forbidden.IsMatch(value)) rejected.Add(location + ": " + value.Trim());
        }

        static IEnumerable<string> Sources(string directory, string pattern) =>
            Directory.EnumerateFiles(directory, pattern, SearchOption.AllDirectories)
                .Where(path => !Path.GetRelativePath(directory, path).Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin"));
    }

    [Test]
    public void NounFormsFollowUnitsExceptInTheTeens()
    {
        (long N, int Form)[] cases = [(0,2),(1,0),(2,1),(4,1),(5,2),(11,2),(12,2),(14,2),(21,0),
            (22,1),(25,2),(101,0),(104,1),(111,2),(112,2),(1000,2)];
        foreach (var noun in new[] { RuPlural.Track, RuPlural.Album, RuPlural.Artist, RuPlural.Playlist, RuPlural.File, RuPlural.Day, RuPlural.Minute })
            foreach (var (n, form) in cases)
                Assert.That(noun.Form(n), Is.EqualTo(new[] { noun.One, noun.Few, noun.Many }[form]));
        Assert.That(RuPlural.Track.Count(12400), Is.EqualTo("12\u00a0400 треков"));
    }

    [Test, SetCulture("en-US")]
    public void NumbersAndSiSizesIgnoreAmbientCulture()
    {
        Assert.That(RuNumber.Format(999), Is.EqualTo("999"));
        Assert.That(RuNumber.Format(1240), Is.EqualTo("1\u00a0240"));
        Assert.That(RuNumber.Format(12400.5m), Is.EqualTo("12\u00a0400,5"));
        Assert.That(RuSize.Format(1_200_000_000), Is.EqualTo("1,2 ГБ"));
        Assert.That(RuSize.Format(420_000_000), Is.EqualTo("420 МБ"));
        Assert.That(RuSize.Format(10_000_000_000), Is.EqualTo("10 ГБ"));
        Assert.That(RuSize.Format(900), Is.EqualTo("900 Б"));
        Assert.That(RuSize.Format(999_999), Is.EqualTo("1 МБ"));
    }

    [Test]
    public void TrackRemainingAndAggregateDurations()
    {
        Assert.That(RuDuration.Track(TimeSpan.FromSeconds(225)), Is.EqualTo("3:45"));
        Assert.That(RuDuration.Track(TimeSpan.FromSeconds(3723)), Is.EqualTo("1:02:03"));
        Assert.That(RuDuration.Remaining(TimeSpan.FromSeconds(153)), Is.EqualTo("−2:33"));
        Assert.That(RuDuration.Total(TimeSpan.Zero), Is.EqualTo("0 мин"));
        Assert.That(RuDuration.Total(TimeSpan.FromSeconds(40)), Is.EqualTo("1 мин"));
        Assert.That(RuDuration.Total(TimeSpan.FromMinutes(72)), Is.EqualTo("1 ч 12 мин"));
        Assert.That(RuDuration.Total(TimeSpan.FromHours(1)), Is.EqualTo("1 ч"));
        Assert.That(RuDuration.Total(TimeSpan.FromMinutes(76 * 60 + 10)), Is.EqualTo("3 сут 4 ч"));
    }

    [Test]
    public void RelativeDatesUseThePhonesMidnight()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("phone", TimeSpan.FromHours(3), "phone", "phone");
        var now = new DateTimeOffset(2026, 12, 9, 0, 10, 0, zone.BaseUtcOffset);
        var dates = new RuRelativeDate(new FakeTimeProvider(now), zone);
        Assert.That(dates.Format(now), Is.EqualTo("сегодня"));
        Assert.That(dates.Format(now.AddMinutes(-20)), Is.EqualTo("вчера"));
        Assert.That(dates.Format(now.AddDays(-2)), Is.EqualTo("2 дня назад"));
        Assert.That(dates.Format(now.AddDays(-6)), Is.EqualTo("6 дней назад"));
        Assert.That(dates.Format(now.AddDays(-7)), Is.EqualTo("2 декабря"));
        Assert.That(dates.Format(new DateTimeOffset(2025, 3, 12, 12, 0, 0, TimeSpan.Zero)), Is.EqualTo("12 марта 2025"));
    }

    [TestCase(264, TrackState.Idle, null, "4 минуты 24 секунды")]
    [TestCase(61, TrackState.Playing, null, "1 минута 1 секунда, играет сейчас")]
    [TestCase(311, TrackState.Paused, null, "5 минут 11 секунд, на паузе")]
    [TestCase(3, TrackState.Idle, "Файл не найден", "3 секунды, файл не найден")]
    [TestCase(0, TrackState.Idle, "Нет в коллекции", "нет в коллекции")]
    public void RowSpeechUsesOnePhrase(int seconds, TrackState state, string? reason, string ending) =>
        Assert.That(TrackSpeech.Format("Karma Police", "Radiohead", TimeSpan.FromSeconds(seconds), state, reason),
            Is.EqualTo("Трек „Karma Police“, исполнитель Radiohead, " + ending));

    [TestCase(null, "ALAC", 900, false, 15, "FLAC")]
    [TestCase(null, "WAV", 1411, false, 15, "FLAC")]
    [TestCase(null, "Vorbis", 192, false, 15, "192")]
    [TestCase(null, "AAC", 256, false, 15, "")]
    [TestCase(null, "FLAC", 0, false, 3, "FLAC •")]
    [TestCase(null, "MP3", 320, false, 15, "")]
    [TestCase(null, "MP3", 128, false, 15, "128")]
    [TestCase(null, "Opus", 160, false, 15, "")]
    [TestCase("LIVE", "FLAC", 0, true, 3, "LIVE FLAC ♪")]
    public void BadgesAreOrderedAndCapped(string? version, string codec, int bitrate, bool lyrics, int days, string expected)
    {
        var now = DateTimeOffset.UtcNow;
        Assert.That(string.Join(" ", TrackBadges.Compute(version, codec, bitrate, lyrics, now.AddDays(-days), now)), Is.EqualTo(expected));
    }
}
