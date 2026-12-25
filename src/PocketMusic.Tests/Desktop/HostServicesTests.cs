using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Composition;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Sync;
using PocketMusic.Tests.Sync;

namespace PocketMusic.Tests.Desktop;

/// <summary>
/// What both heads register in the same way.
/// </summary>
public sealed class HostServicesTests
{
    [Test]
    public void EveryPortOfThePlayer_IsTheOneThatGoesToTheChosenDevice_AndAPairedOneControlsThisDevice()
    {
        var player = new RemotePlaybackTests.FakeLocalPlayer();
        var services = Services();
        services.AddSingleton(player);
        services.AddPlayer<RemotePlaybackTests.FakeLocalPlayer>(_ => action => action());
        using var provider = services.BuildServiceProvider();

        var chosen = provider.GetRequiredService<RemotePlayback>();
        Assert.Multiple(() =>
        {
            foreach (var port in new[] { typeof(IPlaybackService), typeof(IQueueTransfer), typeof(IPlaybackReset), typeof(IPreviewPlayback), typeof(IRadioPlayback), typeof(IPodcastPlayback) })
                Assert.That(provider.GetRequiredService(port), Is.SameAs(chosen), port.Name);
            Assert.That(provider.GetRequiredService<IControlledPlayer>(), Is.SameAs(player));
        });
    }

    [Test]
    public void AHead_MayGiveTheJournalAClockOfItsOwn()
    {
        var services = Services();
        var own = new ListeningJournal(null!, new FakeTimeProvider(), NullLogger<ListeningJournal>.Instance);
        services.AddSingleton(own);
        using var provider = services.BuildServiceProvider();
        Assert.That(provider.GetRequiredService<ListeningJournal>(), Is.SameAs(own));
    }

    private static ServiceCollection Services()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        services.AddPocketMusic(new AppFolders("/nowhere", "/nowhere", "/nowhere"));
        return services;
    }
}
