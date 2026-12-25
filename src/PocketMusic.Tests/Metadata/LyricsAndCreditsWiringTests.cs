using System.Reflection;
using ATL;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Composition;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Credits;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Lrclib;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Metadata;
using PocketMusic.Resources;
using PocketMusic.Tests.Extractor;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// The lyrics and credits services as the app wires them: the registrations the Android host calls give the enrichment engine both
/// steps, and the LRCLIB switch of «Внешние сервисы» stops the requests and catches up when it is turned on again.
/// </summary>
public sealed class LyricsAndCreditsWiringTests
{
    [Test]
    public async Task TheRegistrationsOfTheApp_GiveTheEngineBothSteps_AndTheScreensTheSameServices()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var library = rig.Library;
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(Microsoft.Extensions.Logging.Abstractions.NullLogger<>));
        services.AddSingleton<TimeProvider>(library.Time);
        services.AddSingleton(library.Writer);
        services.AddSingleton(library.Database);
        services.AddSingleton(library.Tags);
        services.AddSingleton(library.Events);
        services.AddSingleton<DownloadJobStore>();
        services.AddSingleton(rig.Services);
        services.AddSingleton(rig.Tuning);
        services.AddSingleton(rig.Agent);
        services.AddSingleton(rig.Cache);
        services.AddSingleton(rig.Client);
        services.AddSingleton(rig.Covers);
        services.AddSingleton(rig.Identifier);
        services.AddSingleton(rig.Rewriter);
        services.AddSingleton(rig.Store);
        services.AddSingleton<PocketMusic.Core.Platform.IPublishFileSystem>(new PocketMusic.Core.Platform.LocalFileSystem());
        services.AddSingleton<IPlayingTracks>(rig.Playing);
        services.AddSingleton<IAppDirectories>(new AppDirectories(library.Root, library.Root));
        var bundled = new ExtractorVersion("bundled", "1", true);
        services.AddSingleton<IExtractorRuntime>(new ExtractorSettingsViewTests.FakeRuntime(
            new ExtractorStatus(bundled, null, ExtractorChannel.Stable, true, false, null, null, bundled.Id)));
        services.AddSingleton<INetworkStatus>(rig.Connectivity);
        services.AddSingleton(new AlbumCoverPublisher(library.Writer, rig.Files, library.Thumbnails, library.Events, library.Log.For<AlbumCoverPublisher>()));
        services.AddSingleton(sp => new OutboundBoundary(rig.Journal, rig.Services, () => true, sp.GetRequiredService<ILogger<OutboundBoundary>>()));
        services.AddSingleton<OutboundHttpClientFactory>();

        // The lines of MainApplication.BuildServices that this change adds or relies on.
        services.AddSingleton<LyricsTagReader>();
        services.AddSingleton<LyricsRepository>();
        services.AddSingleton<ILyricsSource>(sp => sp.GetRequiredService<LyricsRepository>());
        services.AddSingleton<EnrichmentEngine>();
        CoverServices.Register(services);
        MetadataServices.AddLyricsAndCredits(services);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });

        var engine = provider.GetRequiredService<EnrichmentEngine>();
        object? Field(string name) => typeof(EnrichmentEngine).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(engine);
        Assert.Multiple(() =>
        {
            Assert.That(Field("_covers"), Is.SameAs(provider.GetRequiredService<CoverPolicy>()), "the engine shares the album cover policy");
            Assert.That(Field("_lyrics"), Is.SameAs(provider.GetRequiredService<LyricsFinder>()), "the engine has its lyrics step");
            Assert.That(Field("_credits"), Is.SameAs(provider.GetRequiredService<TrackCredits>()), "and its credits step");
            Assert.That(Field("_playing"), Is.SameAs(rig.Playing), "and knows when music plays");
            Assert.That(provider.GetRequiredService<ILyricsFinder>(), Is.SameAs(provider.GetRequiredService<LyricsFinder>()));
            Assert.That(provider.GetRequiredService<ITrackCredits>(), Is.SameAs(provider.GetRequiredService<TrackCredits>()));
            Assert.That(provider.GetRequiredService<LrclibClient>(), Is.Not.Null);
        });

        // Both steps do their work through the container's engine. No request is needed to see it: the lyrics are in the tags, and a
        // recording without an MBID has no credits to ask for. An engine without the services would leave both steps waiting.
        var path = Library.AudioFiles.Tagged(library.Lib("Тег", "Песня.mp3"), "Песня", "Группа", "Альбом");
        var track = new Track(path);
        track.Lyrics = [new LyricsInfo { UnsynchronizedLyrics = "Слова из тега", LanguageCode = "rus" }];
        Assert.That(track.Save(), Is.True);
        var sniff = ContainerSniffer.Sniff(path);
        var facts = new FileFacts(path, new FileInfo(path).Length, 1, sniff, null);
        var outcome = await library.Writer.ExecuteAsync(c => LibraryIndexer.Index(c, new IndexRequest(facts, library.Tags.Read(path, sniff), null, new Provenance(ProvenanceSource.Picker, null, null)), 1));
        await library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM lyrics; DELETE FROM lyrics_probe;"));

        await engine.EnrichAsync(outcome.FileId, default);

        Assert.That(library.Read(c => c.Scalar<string>("SELECT lyrics_step || '/' || credits_step FROM enrichment_step WHERE file_id = @f", ("@f", outcome.FileId))),
            Is.EqualTo("done/done"));
        Assert.That(library.Read(c => c.Scalar<string>("SELECT plain FROM lyrics")), Is.EqualTo("Слова из тега"));
        Assert.That(rig.Network.Requests, Is.Empty);
    }

    [Test]
    public void TheAndroidHost_CallsTheSameRegistrations()
    {
        var host = File.ReadAllText(RepositoryPaths.File("src", "PocketMusic", "Composition", "AppServices.cs"));

        Assert.That(File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Android", "MainApplication.cs")), Does.Contain("services.AddPocketMusic("));
        Assert.That(host, Does.Contain("MetadataServices.AddLyricsAndCredits(services);"));
        Assert.That(host, Does.Contain("services.AddSingleton<PocketMusic.Core.Metadata.Enrichment.EnrichmentEngine>();"),
            "the engine is built by the container, which hands it the lyrics finder, the credits and the player state");
    }

    [AvaloniaTest]
    public async Task TheLrclibSwitch_IsOnByDefault_StopsTheRequestsWhenOff_AndCatchesUpWhenTurnedOnAgain()
    {
        await using var rig = await MetadataRig.CreateAsync();
        await rig.Coordinator.StartAsync();
        var bundled = new ExtractorVersion("bundled", "1", true);
        var runtime = new ExtractorSettingsViewTests.FakeRuntime(new ExtractorStatus(bundled, null, ExtractorChannel.Stable, true, false, null, null, bundled.Id));
        var view = new ExternalServicesView(new ExternalServicesViewModel(rig.Services, runtime));
        var window = DesignTestApp.Show(view);
        try
        {
            var rows = view.GetVisualDescendants().OfType<SettingsRow>().ToList();
            var lrclib = rows.Single(r => r.Name == "LrclibSwitch");
            var card = lrclib.FindAncestorOfType<SettingsCard>()!;
            Assert.Multiple(() =>
            {
                Assert.That(card.Children.OfType<SettingsRow>().Take(4).Select(row => row.Label),
                    Is.EqualTo(new[] { Strings.PrivacyMusicBrainz, Strings.PrivacyCoverArtArchive, Strings.CoverSourcesTitle, Strings.PrivacyLrclib }));
                Assert.That(lrclib.IsOn, Is.True, "on by default");
                Assert.That(lrclib.Description, Does.Contain("треков без текста").And.Contain("YouTube Music"));
            });

            // Off: a track imported now is not asked about, in a portion or otherwise.
            ((Button)lrclib.FocusTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(rig.Services.IsEnabled(OutboundProvider.Lrclib), Is.False);
            Assert.That(rig.Services.IsEnabled(OutboundProvider.MusicBrainz) && rig.Services.IsEnabled(OutboundProvider.CoverArtArchive), Is.True, "the switches are separate");
            var imported = await rig.ImportAsync("Утренний трамвай", "Северный ветер", "Первый снег", 2019);
            rig.Network.Json(FakeWeb.Path("/api/get"), LrclibClientTests.Answer("get-synced.json")
                .Replace("285.0", (rig.DurationOf(imported.Path) / 1000.0).ToString("0.0##", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
            await rig.RunPortionAsync();
            Assert.That(rig.Network.LrclibCalls, Is.Zero);
            Assert.That((await rig.LyricsRepository.GetStateAsync(imported.TrackId)).Outcome, Is.EqualTo(LyricsOutcome.Unchecked));

            // On again: the track imported meanwhile goes into the next portion.
            rig.Scheduler.Clear();
            ((Button)lrclib.FocusTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (var i = 0; i < 300 && rig.Scheduler.Scheduled.Count == 0; i++)
            {
                await Task.Delay(10);
            }

            Assert.That(lrclib.IsOn, Is.True);
            Assert.That(rig.Scheduler.Scheduled, Is.Not.Empty, "the next portion is scheduled");
            await rig.RunPortionAsync();
            Assert.That(rig.Network.LrclibCalls, Is.EqualTo(1));
            Assert.That((await rig.LyricsRepository.GetStateAsync(imported.TrackId)).Outcome, Is.EqualTo(LyricsOutcome.Synced));
        }
        finally
        {
            window.Close();
        }
    }
}
