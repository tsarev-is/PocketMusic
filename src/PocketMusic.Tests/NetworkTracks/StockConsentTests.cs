using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;

namespace PocketMusic.Tests.NetworkTracks;

/// <summary>
/// The stock of new tracks is received only while the owner lets new music be looked for.
/// </summary>
public sealed class StockConsentTests
{
    private static readonly StockRun Ended = new(TimeSpan.FromMinutes(5), 1);

    [Test]
    public async Task ARunEndsWithTheConsent_AndNoneBeginsWithoutIt()
    {
        var services = new ExternalServices(new MemorySettings());
        Assert.That(await StockConsent.RunAsync(services, _ => Task.FromResult(Ended), default), Is.EqualTo(Ended.Wait));

        var run = StockConsent.RunAsync(services, async stop =>
        {
            await Task.Delay(Timeout.Infinite, stop);
            return Ended;
        }, default);
        services.SetNewReleasesEnabled(!services.IsOperationEnabled(OutboundOperation.NewReleases));
        Assert.That(run.IsCompleted, Is.False, "another choice of the owner");
        services.SetDiscoveryCandidatesEnabled(false);
        Assert.That(await run.WaitAsync(TimeSpan.FromSeconds(10)), Is.Null);

        var began = false;
        Assert.That(await StockConsent.RunAsync(services, _ =>
        {
            began = true;
            return Task.FromResult(Ended);
        }, default), Is.Null);
        Assert.That(began, Is.False);
    }

    [Test]
    public void AStopOfTheJob_IsNotTakenForAChoiceOfTheOwner()
    {
        using var stop = new CancellationTokenSource();
        var run = StockConsent.RunAsync(new ExternalServices(new MemorySettings()), async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return Ended;
        }, stop.Token);
        stop.Cancel();
        Assert.That(async () => await run, Throws.InstanceOf<OperationCanceledException>());
    }
}
