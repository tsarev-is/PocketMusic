using System.Text.Json;
using PocketMusic.Core.Networking;

namespace PocketMusic.Tests.Networking;

public sealed class ConnectionRoutesTests
{
    [TestCase("youtube.com")]
    [TestCase("music.youtube.com")]
    [TestCase("www.youtube.com")]
    [TestCase("i.ytimg.com")]
    [TestCase("yt3.ggpht.com")]
    [TestCase("youtubei.googleapis.com")]
    [TestCase("Music.YouTube.COM")]
    [TestCase("music.youtube.com.")]
    public void ThePagesOfYouTubeGoToTheAddressOfTheCoverName(string host)
    {
        var route = ConnectionRoutes.Find(host);

        Assert.That(route, Is.Not.Null);
        Assert.That((route!.Family, route.Cover, route.AddressOf(host)), Is.EqualTo((RouteFamily.Google, "www.google.com", "www.google.com")));
    }

    [Test]
    public void AMediaNodeKeepsItsOwnAddress()
    {
        const string node = "rr3---sn-4g5e6nz7.googlevideo.com";
        var route = ConnectionRoutes.Find(node);

        Assert.That(route, Is.Not.Null);
        Assert.That((route!.Family, route.Cover, route.AddressOf(node)), Is.EqualTo((RouteFamily.Google, "www.google.com", node)));
    }

    [TestCase("soundcloud.com")]
    [TestCase("api-v2.soundcloud.com")]
    public void SoundCloudGoesToTheAddressOfItsOwnCoverName(string host)
    {
        var route = ConnectionRoutes.Find(host);

        Assert.That(route, Is.Not.Null);
        Assert.That((route!.Family, route.Cover, route.AddressOf(host)), Is.EqualTo((RouteFamily.SoundCloud, "a-v2.sndcdn.com", "a-v2.sndcdn.com")));
    }

    [TestCase("notyoutube.com")]
    [TestCase("youtube.com.example.org")]
    [TestCase("notsoundcloud.com")]
    [TestCase("ytimg.com")]
    [TestCase("googlevideo.com")]
    [TestCase("www.googleapis.com")]
    [TestCase("www.google.com")]
    [TestCase("a-v2.sndcdn.com")]
    [TestCase("cf-media.sndcdn.com")]
    [TestCase("lh3.googleusercontent.com")]
    [TestCase("127.0.0.1")]
    [TestCase("[2001:db8::1]")]
    [TestCase("")]
    public void AHostOutsideTheTableHasNoRoute(string host) => Assert.That(ConnectionRoutes.Find(host), Is.Null);

    [Test]
    public void TheJsonOfTheTableCarriesEveryRule()
    {
        var rules = JsonSerializer.Deserialize(ConnectionRoutes.Json, ConnectionRoutesJson.Default.ConnectionRouteArray)!;

        Assert.That(rules.Select(rule => (rule.Family, string.Join(' ', rule.Hosts), rule.Cover, rule.AtCover)), Is.EqualTo(new[]
        {
            (RouteFamily.Google, "youtube.com *.youtube.com *.ytimg.com *.ggpht.com youtubei.googleapis.com", "www.google.com", true),
            (RouteFamily.Google, "*.googlevideo.com", "www.google.com", false),
            (RouteFamily.SoundCloud, "soundcloud.com *.soundcloud.com", "a-v2.sndcdn.com", true),
        }));
        // The names the wrapper of yt-dlp and the player read.
        using var json = JsonDocument.Parse(ConnectionRoutes.Json);
        Assert.That(json.RootElement[0].EnumerateObject().Select(field => field.Name), Is.EqualTo(new[] { "family", "hosts", "cover", "atCover" }));
        Assert.That(json.RootElement[0].GetProperty("family").GetString(), Is.EqualTo("Google"));
    }
}
