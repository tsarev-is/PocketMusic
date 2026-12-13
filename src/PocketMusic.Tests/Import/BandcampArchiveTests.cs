using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Import;
using PocketMusic.Player;
using PocketMusic.Tests.Library;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Tests.Import;

public sealed class BandcampArchiveTests
{
    [TestCase("Visit https://artist.bandcamp.com", "https://artist.bandcamp.com/")]
    [TestCase("Visit https://unrelated.example/artist.bandcamp.com", null)]
    [TestCase("Visit https://artist.bandcamp.com.example", null)]
    [TestCase(null, null)]
    public async Task ASharedZipUsesBandcampProvenanceOnlyForAnArtistPageInTags(string? comment, string? url)
    {
        await using var fixture = await ImportFixture.CreateAsync();
        await fixture.ShareAsync(fixture.Source("Artist - Album.zip", ZipBuilder.Create(("track.mp3",
            fixture.Mp3("Track", comment: comment)))));

        var item = (await fixture.ItemsAsync()).Single(i => i.Kind == ImportKind.Audio);
        var details = (await new ShellQueries(fixture.Library.Database).GetTrackDetailsAsync(item.TrackId!.Value))!;
        var info = TrackInfo.Build(details, null, Core.Playback.LoudnessMode.Off);
        Assert.Multiple(() =>
        {
            Assert.That(details.Provenance, Is.EqualTo("share"));
            Assert.That(details.OriginId, Is.EqualTo(url is null ? null : "BandcampArchive:Artist - Album.zip"));
            // A share without a Bandcamp page says how it came (lyrics and credits: «Происхождение и проверка»).
            Assert.That(info.Origin, Is.EqualTo(url is null ? "Получен через «Поделиться»" : "Bandcamp (архив) · artist.bandcamp.com · Artist - Album.zip"));
            Assert.That(info.Provenance[0], Is.EqualTo(new TrackInfoLine("Источник", info.Origin)), "the same source heads «Происхождение и проверка»");
            Assert.That(info.SourceUri?.AbsoluteUri, Is.EqualTo(url));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ArchiveFormatHintIsOnlyOnTheUnsupportedOnlyZip(bool mixed)
    {
        await using var fixture = await ImportFixture.CreateAsync();
        await ShareAsync(fixture, mixed);
        var snapshot = await fixture.Progress.RefreshAsync();
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Tracks(), Is.EqualTo(mixed ? 1 : 0));
            Assert.That(snapshot.Rows.Any(r => r.Name == "archive.zip" && r.ArchiveFormatHint), Is.EqualTo(!mixed));
            Assert.That(snapshot.Rows.Single(r => r.Name == "track.wav").Reason, Is.EqualTo(ImportReasons.UnsupportedFormat));
        });
    }

    [AvaloniaTest]
    public async Task ImportSheetShowsTheArchiveHintAndItsUnsupportedFormatReason()
    {
        await using var fixture = await ImportFixture.CreateAsync();
        await ShareAsync(fixture, false);
        await fixture.Progress.RefreshAsync();
        using var model = new ImportSheetViewModel(fixture.Progress, fixture.Service, new RecordingNavigator(), NullLogger<ImportSheetViewModel>.Instance);
        await model.OpenAsync();
        var view = new ImportSheetView { DataContext = model };
        var window = DesignTestApp.Show(view);
        try
        {
            window.UpdateLayout();
            Assert.That(view.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text),
                Has.Some.Contains("Формат не поддерживается\nСкачайте архив заново в MP3 320 или FLAC"));
        }
        finally { window.Close(); }
    }

    private static Task<long> ShareAsync(ImportFixture fixture, bool mixed)
    {
        var entries = new List<(string, byte[])> { ("track.wav", File.ReadAllBytes(AudioFiles.Fixture("pcm.wav"))) };
        if (mixed)
            entries.Add(("track.flac", File.ReadAllBytes(AudioFiles.Fixture("flac.flac"))));
        return fixture.ShareAsync(fixture.Source("archive.zip", ZipBuilder.Create(entries.ToArray())));
    }
}
