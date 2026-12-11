using System.Text.RegularExpressions;

namespace PocketMusic.Tests;

/// <summary>
/// The ids of the jobs the app hands to the Android job scheduler: a job scheduled under an id another job holds replaces it, and
/// cancelling it cancels the other.
/// </summary>
public sealed partial class JobIdsTests
{
    [Test]
    public void EveryJobHasAnIdOfItsOwn()
    {
        // On the emulator the Telegram refresh shared 7003 with the downloads: its cancel at the start of the app stopped a download
        // the system had just restarted after the process died, and the download stayed «В очереди» for good.
        var ids = new List<(string Name, int Id)>();
        foreach (var file in Directory.EnumerateFiles(RepositoryPaths.File("src", "PocketMusic.Android"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")))
        {
            ids.AddRange(JobId().Matches(File.ReadAllText(file))
                .Select(match => ($"{Path.GetFileNameWithoutExtension(file)}.{match.Groups[1].Value}", int.Parse(match.Groups[2].Value))));
        }

        var batch = File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Android", "Work", "MaintenanceBatchScheduler.cs"));
        var first = int.Parse(Constant("FirstJobId").Match(batch).Groups[1].Value);
        var count = int.Parse(Constant("JobIdCount").Match(batch).Groups[1].Value);
        ids.RemoveAll(id => id.Name.EndsWith(".FirstJobId", StringComparison.Ordinal));
        ids.AddRange(Enumerable.Range(first, count).Select(id => ("MaintenanceBatchScheduler", id)));
        var analysis = File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Core", "Analysis", "AnalysisJobQueue.cs"));
        ids.AddRange(new[] { "Imports", "Collection", "Lookup" }.Select(name => ("AnalysisJobQueue." + name, int.Parse(Constant(name).Match(analysis).Groups[1].Value))));

        Assert.That(ids.Select(id => id.Name), Does.Contain("DownloadJobService.JobId").And.Contain("TelegramFeedScheduler.JobId"));
        var shared = ids.GroupBy(id => id.Id).Where(group => group.Count() > 1).Select(group => string.Join(" = ", group.Select(id => id.Name)) + $" = {group.Key}");
        Assert.That(shared, Is.Empty);
    }

    [GeneratedRegex(@"const int (\w*JobId)\s*=\s*(\d+);")]
    private static partial Regex JobId();

    private static Regex Constant(string name) => new($@"\b{name}\s*=\s*(\d+)");
}
