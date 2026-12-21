using Microsoft.Extensions.Logging;
using PocketMusic.Core.Networking;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Networking;

public sealed class ConnectionRouteLogTests
{
    [Test]
    public void TheLogHasTheNumbersOfEveryFamilyAndStackAndNothingElse()
    {
        using var log = new TestLog();

        new ConnectionRouteLog(log.For<ConnectionRouteLog>(), family => family == RouteFamily.Google ? [12, 3, 2] : [0, 0, 0]).Write();

        // The other two stacks count for the whole process, so other tests may have added to them.
        const string numbers = @"\d+ made, \d+ failed, \d+ ordinary after a failure";
        var lines = log.Entries.ToArray();
        Assert.That(lines.Select(line => line.Level), Is.All.EqualTo(LogLevel.Information));
        Assert.That(lines, Has.Length.EqualTo(2));
        Assert.That(lines[0].Message, Does.Match($"^Connections by route, Google: \\.NET {numbers}; yt-dlp {numbers}; " +
            "Media3 12 made, 3 failed, 2 ordinary after a failure$"));
        Assert.That(lines[1].Message, Does.Match($"^Connections by route, SoundCloud: \\.NET {numbers}; yt-dlp {numbers}; " +
            "Media3 0 made, 0 failed, 0 ordinary after a failure$"));
    }

    [Test]
    public void TheCountersKeepTheFamiliesAndTheOutcomesApart()
    {
        var counters = new RouteCounters();
        counters.Add(RouteFamily.Google, RouteOutcome.Routed);

        Assert.Multiple(() =>
        {
            Assert.That(counters.TryTake("PMCONN\tGoogle\tRouted"), Is.True);
            Assert.That(counters.TryTake("PMCONN\tGoogle\tFailed"), Is.True);
            Assert.That(counters.TryTake("PMCONN\tSoundCloud\tOrdinary"), Is.True);
            Assert.That(counters.Read(RouteFamily.Google), Is.EqualTo(new[] { 2, 1, 0 }));
            Assert.That(counters.Read(RouteFamily.SoundCloud), Is.EqualTo(new[] { 0, 0, 1 }));
        });
    }

    [Test]
    public void AReportThatDoesNotFitIsStillNoOutputAndCountsNothing()
    {
        var counters = new RouteCounters();

        Assert.Multiple(() =>
        {
            foreach (var line in new[] { "PMCONN\tOther\tRouted", "PMCONN\tGoogle\t7", "PMCONN\tGoogle", "PMCONN\t" })
                Assert.That(counters.TryTake(line), Is.True, line);
            foreach (var line in new[] { "PMDONE\t0", "[youtube] PMCONN\tGoogle\tRouted", "" })
                Assert.That(counters.TryTake(line), Is.False, line);
            Assert.That(counters.Read(RouteFamily.Google).Concat(counters.Read(RouteFamily.SoundCloud)), Is.All.Zero);
        });
    }
}
