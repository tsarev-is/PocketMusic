using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace PocketMusic.Tests;

/// <summary>
/// The newest released version in CHANGELOG.md is the app's version: the workflow tags a release only when they match,
/// and this test reports a mismatch already in a pull request.
/// </summary>
[Category("Smoke")]
public sealed partial class ReleaseVersionTests
{
    [Test]
    public void Changelog_LatestVersionIsTheAppVersion()
    {
        var changelog = File.ReadAllText(Path.Combine(RepositoryRoot(), "CHANGELOG.md"));
        var latest = LatestVersionPattern().Match(changelog);
        Assert.That(latest.Success, Is.True, "CHANGELOG.md has no released version.");

        var project = XDocument.Load(Path.Combine(RepositoryRoot(), "src", "PocketMusic.Android", "PocketMusic.Android.csproj"));
        var appVersion = project.Descendants("ApplicationDisplayVersion").Single().Value;

        Assert.That(appVersion, Is.EqualTo(latest.Groups["version"].Value));
    }

    [GeneratedRegex(@"^## \[(?!Unreleased\])(?<version>[^]]+)\]", RegexOptions.Multiline)]
    private static partial Regex LatestVersionPattern();

    private static string RepositoryRoot([CallerFilePath] string testFile = "")
    {
        return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(testFile)!, "..", ".."));
    }
}
