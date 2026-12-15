using Mono.Cecil;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Tests.Privacy;

/// <summary>
/// The outbound operations of SoundCloud: the page of the site for the key, the search, the catalog of an
/// account, the stream of a preview, the pictures of the results; nothing else, and nothing when a track plays.
/// </summary>
public sealed class SoundCloudOutboundTests
{
    [TestCase(OutboundOperation.SourceSearch, "https://soundcloud.com/")]
    [TestCase(OutboundOperation.ArtistCatalog, "https://soundcloud.com/")]
    [TestCase(OutboundOperation.Preview, "https://a-v2.sndcdn.com/assets/55-fea20d8c.js")]
    [TestCase(OutboundOperation.SourceSearch, "https://api-v2.soundcloud.com/search/tracks?q=burial&limit=20&client_id=k")]
    [TestCase(OutboundOperation.SourceSearch, "https://api-v2.soundcloud.com/search/users?q=burial")]
    [TestCase(OutboundOperation.SourceSearch, "https://api-v2.soundcloud.com/search/albums?q=burial")]
    [TestCase(OutboundOperation.SourceSearch, "https://api-v2.soundcloud.com/search/playlists?q=burial")]
    [TestCase(OutboundOperation.SourceSearch, "https://i1.sndcdn.com/artworks-000086901607-icwicr-t300x300.jpg")]
    [TestCase(OutboundOperation.ArtistCatalog, "https://i1.sndcdn.com/avatars-000097344407-h0euy3-t300x300.jpg")]
    [TestCase(OutboundOperation.ArtistCatalog, "https://api-v2.soundcloud.com/users/203406920")]
    [TestCase(OutboundOperation.ArtistCatalog, "https://api-v2.soundcloud.com/search/tracks?q=burial")]
    [TestCase(OutboundOperation.ArtistCatalog, "https://api-v2.soundcloud.com/users/203406920/tracks?limit=50&offset=2010-11-23T00%3A00%3A00.000Z")]
    [TestCase(OutboundOperation.ArtistCatalog, "https://api-v2.soundcloud.com/users/203406920/albums?limit=50")]
    [TestCase(OutboundOperation.ArtistCatalog, "https://api-v2.soundcloud.com/users/203406920/playlists_without_albums?limit=50")]
    [TestCase(OutboundOperation.Preview, "https://api-v2.soundcloud.com/tracks/161335611")]
    [TestCase(OutboundOperation.Preview, "https://api-v2.soundcloud.com/media/soundcloud:tracks:161335611/823dd562-0fc0-4dad-a9d5-d856c1810218/stream/hls?track_authorization=x")]
    [TestCase(OutboundOperation.Preview, "https://playback.media-streaming.soundcloud.cloud/x/aac_160k/y/playlist.m3u8?expires=1")]
    [TestCase(OutboundOperation.Preview, "https://cf-hls-media.sndcdn.com/playlist/x.128.mp3/playlist.m3u8")]
    [TestCase(OutboundOperation.Preview, "https://api-v2.soundcloud.com/resolve?url=https%3A%2F%2Fsoundcloud.com%2Fartist%2Fsong")]
    public void AllowedOperation(OutboundOperation operation, string url)
    {
        Assert.That(OutboundRegistry.HttpProvider(operation, new Uri(url), HttpMethod.Get, redirect: false), Is.EqualTo(OutboundProvider.SoundCloud));
    }

    [TestCase(OutboundOperation.SourceSearch, "https://soundcloud.com/?q=private")]
    [TestCase(OutboundOperation.SourceSearch, "https://soundcloud.com/you/likes")]
    [TestCase(OutboundOperation.SourceSearch, "https://api-v2.soundcloud.com/me")]
    [TestCase(OutboundOperation.SourceSearch, "https://api-v2.soundcloud.com/users/1/tracks")]
    [TestCase(OutboundOperation.SourceSearch, "https://api-v2.soundcloud.com/tracks/1")]
    [TestCase(OutboundOperation.ArtistCatalog, "https://api-v2.soundcloud.com/users/me/likes")]
    [TestCase(OutboundOperation.ArtistCatalog, "https://api-v2.soundcloud.com/users/1/followings")]
    [TestCase(OutboundOperation.Preview, "https://api-v2.soundcloud.com/tracks/1/download")]
    [TestCase(OutboundOperation.Preview, "https://api-v2.soundcloud.com/search/tracks?q=x")]
    [TestCase(OutboundOperation.Download, "https://playback.media-streaming.soundcloud.cloud/x/playlist.m3u8")]
    [TestCase(OutboundOperation.FileEnrichment, "https://api-v2.soundcloud.com/tracks/1")]
    [TestCase(OutboundOperation.ExtractorUpdate, "https://soundcloud.com/")]
    [TestCase(OutboundOperation.Preview, "https://playback.media-streaming.soundcloud.cloud.evil.example/x.m3u8")]
    [TestCase(OutboundOperation.Preview, "http://api-v2.soundcloud.com/tracks/1")]
    [TestCase(OutboundOperation.Preview, "https://a-v2.sndcdn.com/assets/x.json")]
    public void UnlistedOperation_IsBlocked(OutboundOperation operation, string url)
    {
        Assert.That(OutboundRegistry.HttpProvider(operation, new Uri(url), HttpMethod.Get, redirect: false), Is.Null);
    }

    [Test]
    public void TheWebApiIsNeverAskedByPost()
    {
        Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.SourceSearch, new Uri("https://api-v2.soundcloud.com/search/tracks"), HttpMethod.Post, false),
            Is.Null);
    }

    [Test]
    public void TheDownloadsOfSoundCloud_RunTheExtractorOnlyForTheOperationDownload()
    {
        Assert.That(OutboundRegistry.AllowsProcess(OutboundOperation.Download, OutboundProvider.SoundCloud), Is.True);
        Assert.That(OutboundRegistry.AllowsProcess(OutboundOperation.Preview, OutboundProvider.SoundCloud), Is.False);
        Assert.That(OutboundRegistry.AllowsProcess(OutboundOperation.ArtistCatalog, OutboundProvider.SoundCloud), Is.False);
    }

    [Test]
    public void TheSwitchOfSoundCloud_IsAPreferenceOfItsOwn()
    {
        var settings = new Core.Platform.MemorySettings();
        var services = new ExternalServices(settings);

        Assert.That(services.IsEnabled(OutboundProvider.SoundCloud), Is.True, "on by default");
        services.SetEnabled(OutboundProvider.SoundCloud, false);
        Assert.That(services.IsEnabled(OutboundProvider.SoundCloud), Is.False);
        Assert.That(services.IsEnabled(OutboundProvider.YouTubeMusic), Is.True);
        Assert.That(settings.Get("source.soundcloud"), Is.EqualTo("off"));
    }

    [Test]
    public void PlaybackHasNoDependencyOnSoundCloud()
    {
        // A track that plays never asks SoundCloud: the playback has no way to reach its adapter.
        using var module = ModuleDefinition.ReadModule(Path.Combine(TestContext.CurrentContext.TestDirectory, "PocketMusic.Core.dll"));
        var violations = module.GetTypes()
            .Where(t => t.Namespace.Split('.').Contains("Playback"))
            .SelectMany(t => t.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions.Select(i => i.Operand).OfType<MemberReference>()
                .Where(r => r.FullName.Contains("PocketMusic.Core.Sources.SoundCloud", StringComparison.Ordinal))
                .Select(r => m.FullName + " -> " + r.FullName)))
            .ToList();
        Assert.That(violations, Is.Empty);
    }
}
