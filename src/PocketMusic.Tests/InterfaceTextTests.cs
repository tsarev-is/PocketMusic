using System.Text.RegularExpressions;
using System.Xml.Linq;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Text;

namespace PocketMusic.Tests;

/// <summary>
/// The texts of the interface in both languages: no forbidden characters, every key translated with the same placeholders and
/// forms, and no Russian interface text left in the code outside the resources.
/// </summary>
[Category("Smoke")]
public sealed class InterfaceTextTests
{
    private static readonly Regex Forbidden =
        new(@"[—✓\u2190-\u21ff\u25b2-\u25c5\u25ec-\u25ee\u2794-\u27bf\u27f0-\u27ff\u2900-\u297f]|->|=>", RegexOptions.CultureInvariant);

    // Comments and character literals are consumed along with strings so examples and parser tokens in comments are ignored.
    private static readonly Regex Tokens = new(
        """(?s)//[^\r\n]*|/\*.*?\*/|'(?:\\.|[^'\\])*'|(?<text>\$?(?:"{3,}.*?"{3,}|@"(?:""|[^"])*"|"(?:\\.|[^"\\\r\n])*"))""",
        RegexOptions.CultureInvariant);

    private static readonly Regex Cyrillic = new(@"[\u0400-\u04FF]", RegexOptions.CultureInvariant);

    private static readonly Regex Placeholder = new(@"(?<!\{)\{\d+(?:[,:][^{}]*)?\}(?!\})|%\d+\$[sd]", RegexOptions.CultureInvariant);

    private static readonly string[] PluralForms = ["One", "Few", "Many", "Other"];

    [Test]
    public void InterfaceCopyUsesTheApprovedPunctuation()
    {
        var src = Path.Combine(RepositoryPaths.Root(), "src");
        var app = Path.Combine(src, "PocketMusic");
        var texts = new List<(string Location, string Text)>();
        foreach (var (name, path) in ResourceFiles())
            texts.AddRange(Resx(path).Select(entry => (name + ": " + entry.Key, entry.Value)));

        foreach (var (name, path) in AndroidValueFiles())
            texts.AddRange(XDocument.Load(path).DescendantNodes().OfType<XText>().Select(text => (name, text.Value)));

        foreach (var path in Sources(app, "*.axaml"))
        {
            var xml = XDocument.Load(path);
            foreach (var attributed in xml.Descendants().Attributes().Where(a => !a.IsNamespaceDeclaration))
                texts.Add((Path.GetFileName(path), attributed.Value));
            foreach (var text in xml.DescendantNodes().OfType<XText>())
                texts.Add((Path.GetFileName(path), text.Value));
        }

        // The core keeps its interface texts in CoreStrings, checked above; its literals are tokens, regexes and logs.
        var android = Path.Combine(src, "PocketMusic.Android");
        foreach (var path in Sources(app, "*.cs").Concat(Sources(android, "*.cs")).Concat(Sources(android, "*.java")))
            texts.AddRange(Literals(File.ReadAllText(path)).Select(literal => (Path.GetFileName(path), literal)));

        Assert.That(ForbiddenCharacters(texts), Is.Empty);
    }

    [Test]
    public void EveryKeyHasAllLanguagesWithTheSamePlaceholders()
    {
        var problems = new List<string>();
        var android = Path.Combine(RepositoryPaths.Root(), "src", "PocketMusic.Android", "Resources");
        Assert.That(NeutralFiles().Count(), Is.EqualTo(2), "Strings and CoreStrings");
        foreach (var language in Translations)
        {
            foreach (var neutral in NeutralFiles())
                problems.AddRange(MissingTranslations(Resx(neutral), Resx(Translated(neutral, language)), language).Select(problem => Path.GetFileName(neutral) + ": " + problem));
            var files = Directory.EnumerateFiles(Path.Combine(android, "values-" + language), "*.xml").ToArray();
            Assert.That(files, Is.Not.Empty, language);
            foreach (var file in files)
                problems.AddRange(MissingTranslations(AndroidStrings(Path.Combine(android, "values", Path.GetFileName(file))), AndroidStrings(file), language)
                    .Select(problem => Path.GetFileName(file) + ": " + problem));
        }

        Assert.That(problems, Is.Empty);
    }

    [Test]
    public void ATranslationIsWrittenInItsLanguage()
    {
        var found = Translations.Where(language => language != UiLanguage.Russian).SelectMany(language => NeutralFiles().Select(neutral => Translated(neutral, language)))
            .SelectMany(path => Resx(path).Where(entry => Cyrillic.IsMatch(entry.Value)).Select(entry => Path.GetFileName(path) + ": " + entry.Key));
        Assert.That(found, Is.Empty);
    }

    [Test]
    public void NoRussianInterfaceTextInTheCode()
    {
        var root = RepositoryPaths.Root();
        var exceptions = LiteralExceptions();
        var found = new List<string>();
        foreach (var project in new[] { "PocketMusic", "PocketMusic.Android", "PocketMusic.Core" })
        {
            var directory = Path.Combine(root, "src", project);
            foreach (var path in Sources(directory, "*.cs").Concat(Sources(directory, "*.java")))
            {
                var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                if (!exceptions.ContainsKey(relative))
                    found.AddRange(CyrillicLiterals(relative, File.ReadAllText(path)));
            }

            foreach (var path in Sources(directory, "*.axaml"))
            {
                var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                var xml = XDocument.Load(path);
                found.AddRange(xml.Descendants().Attributes().Select(a => a.Value).Concat(xml.DescendantNodes().OfType<XText>().Select(t => t.Value))
                    .Where(text => Cyrillic.IsMatch(text)).Select(text => $"{relative}: {text.Trim()}"));
            }
        }

        Assert.That(found, Is.Empty, "Move these texts to the resources or list the file in scripts/ui-literal-exceptions.txt with a reason.");
    }

    [Test]
    public void EveryExceptionNamesAnExistingFileAndAReason()
    {
        var root = RepositoryPaths.Root();
        foreach (var (path, reason) in LiteralExceptions())
        {
            Assert.That(File.Exists(Path.Combine(root, path)), Is.True, path);
            Assert.That(reason, Is.Not.Empty, path);
        }
    }

    [Test]
    public void TheChecksCatchWhatTheyAreFor()
    {
        Assert.That(ForbiddenCharacters([("Strings.resx: Shell.Home", "Home — start")]), Is.EqualTo(new[] { "Strings.resx: Shell.Home: Home — start" }));
        Assert.That(ForbiddenCharacters([("Strings.ru.resx: Shell.Next", "Дальше →")]), Has.Count.EqualTo(1));
        Assert.That(ForbiddenCharacters([("x", "Done ✓")]), Has.Count.EqualTo(1));
        Assert.That(ForbiddenCharacters([("x", "Home")]), Is.Empty);

        var english = new Dictionary<string, string> { ["Shell.Home"] = "Home", ["Shell.New"] = "New", ["Shell.Play"] = "Play {0}" };
        var russian = new Dictionary<string, string> { ["Shell.Home"] = "Главная", ["Shell.Play"] = "Играть" };
        Assert.That(MissingTranslations(english, russian), Is.EquivalentTo(new[]
        {
            "Shell.New: no Russian value",
            "Shell.Play: placeholders {0} in English, none in Russian",
        }));

        var plurals = new Dictionary<string, string> { ["Stats.Plays.One"] = "play", ["Stats.Plays.Other"] = "plays" };
        var russianPlurals = new Dictionary<string, string> { ["Stats.Plays.One"] = "прослушивание", ["Stats.Plays.Few"] = "прослушивания" };
        Assert.That(MissingTranslations(plurals, russianPlurals), Is.EqualTo(new[] { "Stats.Plays: no Russian form Many" }));
        var counted = new Dictionary<string, string> { ["Stats.Plays.One"] = "{0} play", ["Stats.Plays.Other"] = "{0} plays" };
        var russianCounted = new Dictionary<string, string>
        {
            ["Stats.Plays.One"] = "прослушивание", ["Stats.Plays.Few"] = "{0} прослушивания", ["Stats.Plays.Many"] = "{0} прослушиваний",
        };
        Assert.That(MissingTranslations(counted, russianCounted), Is.EqualTo(new[] { "Stats.Plays: forms with different placeholders" }));

        Assert.That(CyrillicLiterals("src/PocketMusic/Shell/ShellView.cs", "// «Главная»\nvar text = \"Главная\";\nvar code = \"Home\";"),
            Is.EqualTo(new[] { "src/PocketMusic/Shell/ShellView.cs:2: \"Главная\"" }));
        Assert.That(CyrillicLiterals("x/SessionButtons.java", "/* «Назад» */\nb.setDisplayName(\"Назад 15 с\");"), Has.Count.EqualTo(1));
    }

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

    /// <summary>
    /// The texts with a forbidden character: long dash, arrows, check mark, <c>-&gt;</c> or <c>=&gt;</c>.
    /// </summary>
    /// <param name="texts">
    /// The texts with where they come from.
    /// </param>
    /// <returns>
    /// «location: text» for each offending text.
    /// </returns>
    internal static List<string> ForbiddenCharacters(IEnumerable<(string Location, string Text)> texts) =>
        texts.Where(t => Forbidden.IsMatch(t.Text)).Select(t => t.Location + ": " + t.Text.Trim()).ToList();

    /// <summary>
    /// Compares the English (neutral) and Russian values of one resource set.
    /// </summary>
    /// <param name="english">
    /// The neutral values by key.
    /// </param>
    /// <param name="translated">
    /// The values of the other language by key.
    /// </param>
    /// <param name="language">
    /// That language.
    /// </param>
    /// <returns>
    /// One line per problem, naming the key.
    /// </returns>
    internal static List<string> MissingTranslations(IReadOnlyDictionary<string, string> english, IReadOnlyDictionary<string, string> translated, string language = UiLanguage.Russian)
    {
        var name = UiLanguage.Culture(language).Parent.EnglishName;
        var problems = new List<string>();
        var plurals = english.Keys.Concat(translated.Keys).Select(PluralStem).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var key in english.Keys.Concat(translated.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (PluralStem(key) is not null)
                continue;
            var hasEnglish = english.TryGetValue(key, out var en) && !string.IsNullOrWhiteSpace(en);
            var hasTranslated = translated.TryGetValue(key, out var ru) && !string.IsNullOrWhiteSpace(ru);
            if (!hasEnglish)
                problems.Add(key + ": no English value");
            else if (!hasTranslated)
                problems.Add(key + $": no {name} value");
            else
                problems.AddRange(PlaceholderProblem(key, en!, ru!, name));
            if (hasEnglish && Cyrillic.IsMatch(en!))
                problems.Add(key + ": Cyrillic in the English value");
        }

        foreach (var stem in plurals.Order(StringComparer.Ordinal))
        {
            foreach (var form in new[] { "One", "Other" })
                if (!english.TryGetValue(stem + "." + form, out var value) || string.IsNullOrWhiteSpace(value))
                    problems.Add($"{stem}: no English form {form}");
            foreach (var form in TextFormat.For(UiLanguage.Culture(language)).HasFewAndMany ? new[] { "One", "Few", "Many" } : ["One", "Other"])
                if (!translated.TryGetValue(stem + "." + form, out var value) || string.IsNullOrWhiteSpace(value))
                    problems.Add($"{stem}: no {name} form {form}");
            // Every form of both languages, each on its own: a translated form is never hidden behind the English one of the same name.
            var forms = PluralForms.SelectMany(form => new[] { english.GetValueOrDefault(stem + "." + form), translated.GetValueOrDefault(stem + "." + form) })
                .OfType<string>().Select(Placeholders).Distinct().ToList();
            if (forms.Count > 1)
                problems.Add($"{stem}: forms with different placeholders");
        }

        return problems;
    }

    /// <summary>
    /// The string literals with Cyrillic in one source file.
    /// </summary>
    /// <param name="relativePath">
    /// The path to report.
    /// </param>
    /// <param name="source">
    /// The source text.
    /// </param>
    /// <returns>
    /// «path:line: literal» for each.
    /// </returns>
    internal static List<string> CyrillicLiterals(string relativePath, string source) =>
        Tokens.Matches(source).Where(token => token.Groups["text"].Success && Cyrillic.IsMatch(token.Groups["text"].Value))
            .Select(token => $"{relativePath}:{source[..token.Index].Count(c => c == '\n') + 1}: {token.Groups["text"].Value}")
            .ToList();

    private static IEnumerable<string> PlaceholderProblem(string key, string english, string translated, string language)
    {
        var en = Placeholders(english);
        var ru = Placeholders(translated);
        if (en != ru)
            yield return $"{key}: placeholders {(en.Length == 0 ? "none" : en)} in English, {(ru.Length == 0 ? "none" : ru)} in {language}";
    }

    private static string Placeholders(string text) =>
        string.Join(" ", Placeholder.Matches(text).Select(m => m.Value).Distinct().Order(StringComparer.Ordinal));

    private static string? PluralStem(string key)
    {
        var dot = key.LastIndexOf('.');
        return dot > 0 && PluralForms.Contains(key[(dot + 1)..]) ? key[..dot] : null;
    }

    private static IEnumerable<string> Literals(string source)
    {
        foreach (Match token in Tokens.Matches(source))
            if (token.Groups["text"].Success)
            {
                var literal = token.Groups["text"].Value;
                yield return literal.StartsWith('$') ? Regex.Replace(literal, @"(?<!\{)\{[^{}]*\}(?!\})", "") : literal;
            }
    }

    // Every neutral resource file of the projects with its Russian one; a neutral file without a Russian one fails the parity check.
    private static IEnumerable<string> Translations => UiLanguage.All.Where(language => language != UiLanguage.English);

    private static IEnumerable<string> NeutralFiles() =>
        new[] { "PocketMusic", "PocketMusic.Core", "PocketMusic.Android" }
            .SelectMany(project => Sources(Path.Combine(RepositoryPaths.Root(), "src", project), "*.resx"))
            .Where(path => !Path.GetFileNameWithoutExtension(path).Contains('.'));

    private static string Translated(string neutral, string language) => Path.ChangeExtension(neutral, $".{language}.resx");

    private static IEnumerable<(string Name, string Path)> ResourceFiles() =>
        NeutralFiles().SelectMany(neutral => Translations.Select(language => Translated(neutral, language)).Prepend(neutral)).Select(path => (Path.GetFileName(path), path));

    private static IEnumerable<(string Name, string Path)> AndroidValueFiles()
    {
        var resources = Path.Combine(RepositoryPaths.Root(), "src", "PocketMusic.Android", "Resources");
        foreach (var directory in Directory.EnumerateDirectories(resources, "values*"))
            foreach (var path in Directory.EnumerateFiles(directory, "*.xml"))
                yield return (Path.GetFileName(directory) + "/" + Path.GetFileName(path), path);
    }

    private static Dictionary<string, string> Resx(string path) =>
        XDocument.Load(path).Root!.Elements("data").ToDictionary(d => (string)d.Attribute("name")!, d => d.Element("value")?.Value ?? "");

    private static Dictionary<string, string> AndroidStrings(string path) =>
        XDocument.Load(path).Root!.Elements().ToDictionary(e => (string)e.Attribute("name")!, e => e.Value);

    private static Dictionary<string, string> LiteralExceptions() =>
        File.ReadAllLines(RepositoryPaths.File("scripts", "ui-literal-exceptions.txt"))
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .Select(line => line.Split('\t', 2))
            .ToDictionary(parts => parts[0], parts => parts.Length > 1 ? parts[1].Trim() : "");

    private static IEnumerable<string> Sources(string directory, string pattern) =>
        Directory.EnumerateFiles(directory, pattern, SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(directory, path).Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin"));
}
