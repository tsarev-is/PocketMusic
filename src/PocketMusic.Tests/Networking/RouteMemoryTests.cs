using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Networking;

namespace PocketMusic.Tests.Networking;

public sealed class RouteMemoryTests
{
    private const string Host = "music.youtube.com";

    private FakeTimeProvider _clock = null!;
    private RouteMemory _memory = null!;

    [SetUp]
    public void SetUp()
    {
        _clock = new FakeTimeProvider();
        _memory = new RouteMemory(_clock);
    }

    [Test]
    public void AFailureIsRememberedForTenMinutesAndForItsHostOnly()
    {
        _memory.Remember("Music.YouTube.com.");

        Assert.That(_memory.Find(Host), Is.Not.Null);
        Assert.That(_memory.Find("www.youtube.com"), Is.Null);
        _clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        Assert.That(_memory.Find(Host), Is.Not.Null);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(_memory.Find(Host), Is.Null);
    }

    [Test]
    public void AnOrdinaryFailureForgetsOnlyTheFailureThatLedToIt()
    {
        _memory.Remember(Host);
        var first = _memory.Find(Host)!.Value;
        _clock.Advance(TimeSpan.FromSeconds(1));
        _memory.Remember(Host);

        _memory.Forget(Host, first);
        var second = _memory.Find(Host);
        Assert.That(second, Is.Not.Null);
        _memory.Forget(Host, second!.Value);
        Assert.That(_memory.Find(Host), Is.Null);
    }
}
