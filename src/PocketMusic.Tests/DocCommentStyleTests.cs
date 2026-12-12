using System.Text.RegularExpressions;

namespace PocketMusic.Tests;

/// <summary>
/// Keeps every XML doc tag of the sources on lines of its own: the owner's rule for the whole code base.
/// </summary>
[TestFixture]
public sealed partial class DocCommentStyleTests
{
    [Test]
    public void NoDocTagOpensAndClosesOnOneLine()
    {
        var src = Path.Combine(RepositoryPaths.Root(), "src");
        var found = new List<string>();
        foreach (var path in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            if (path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
                path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }

            var lines = File.ReadAllLines(path);
            for (var i = 0; i < lines.Length; i++)
            {
                if (InlineTag().IsMatch(lines[i]))
                {
                    found.Add($"{Path.GetRelativePath(src, path)}:{i + 1}");
                }
            }
        }

        Assert.That(found, Is.Empty);
    }

    [Test]
    public void TheCheckSeesAnInlineTag()
    {
        Assert.That(InlineTag().IsMatch("    /// <param name=\"title\">The title.</param>"), Is.True);
        Assert.That(InlineTag().IsMatch("/// <summary>Text.</summary>"), Is.True);
        Assert.That(InlineTag().IsMatch("    /// <summary>"), Is.False);
        Assert.That(InlineTag().IsMatch("/// Plays it, or <see langword=\"null\"/> when it cannot."), Is.False);
    }

    [GeneratedRegex(@"^\s*///\s*<(summary|remarks|returns|param|typeparam|value|exception)\b[^>]*>.*</\1>\s*$")]
    private static partial Regex InlineTag();
}
