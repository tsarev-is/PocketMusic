using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Health;
using PocketMusic.Library;
using PocketMusic.Player;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Shell;
using PocketMusic.Texts;
using ArtistRef = PocketMusic.Shell.ArtistRef;

namespace PocketMusic.Tests.LibraryUi;

/// <summary>
/// «Исправить исполнителя» in the player and in the menu of an artist.
/// </summary>
public sealed partial class LibraryScreenTests
{
    private static ArtistCorrectionFlow Corrections(ShellHarness h, LibraryActions actions, MetadataRig rig) => new(actions, new ArtistJoins(h.Library.Writer, h.Library.Time),
        () => new TagEditorViewModel(new OwnerTagEditor(h.Library.Writer, rig.Rewriter, h.Library.Tags, rig.Files, h.Library.Storage, Path.Combine(h.Library.Root, "owner-covers"),
            h.Library.Time, NullLogger<OwnerTagEditor>.Instance), null!, h.Snackbars, NullLogger<TagEditorViewModel>.Instance));

    private static Dictionary<string, long> ArtistsWithTracks(ShellHarness h) => h.Library.Read(c => c.Query(
        "SELECT a.name, count(*) FROM artist a JOIN recording_artist ra ON ra.artist_id = a.id GROUP BY a.id", r => (r.GetString(0), r.GetInt64(1)))).ToDictionary(a => a.Item1, a => a.Item2);

    private static T Part<T>(ShellHarness h, string name) where T : Control
    {
        T? part = null;
        ShellHarness.PumpUntil(() => (part = Find<T>(h.View.Sheets, control => control.Name == name)) is not null);
        return part ?? throw new AssertionException("No " + name);
    }

    private static void HoldArtist(ShellHarness h, Func<bool> until)
    {
        var artist = h.Get<ItemSurface>("ArtistButton");
        Assert.That(artist.HoldAfter, Is.EqualTo(TimeSpan.FromSeconds(1)));
        artist.HoldAfter = TimeSpan.FromMilliseconds(40);
        var at = h.BoundsInWindow(artist).Center;
        using (var finger = h.Window.TouchBegin(at))
        {
            ShellHarness.PumpUntil(until);
            h.Window.TouchEnd(finger, at);
        }

        h.Pump();
        artist.HoldAfter = NowPlayingView.HoldToRename;
    }

    [AvaloniaTest]
    public async Task HoldingTheArtistInThePlayerCorrectsItForAllTracksOrForOne()
    {
        await using var h = Start(tracks: 0);
        await using var rig = MetadataRig.Over(h.Library);
        var original = App.Services;
        using var provider = new ServiceCollection().AddSingleton(Corrections(h, actions, rig)).BuildServiceProvider();
        App.Services = provider;
        try
        {
            var (file, first, _) = await rig.ImportAsync("Dessar - Агитпроп", "LionSnake Studios");
            await rig.ImportAsync("Dessar - Вторая", "LionSnake Studios");
            await rig.ImportAsync("Песня", "Dessar");
            await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE provenance SET source_id = 'SoundCloud:' || file_id WHERE file_id < 3"));
            h.StartAlbum();
            Assert.That(h.Session.Current!.TrackId, Is.EqualTo(first));
            h.OpenNowPlaying();
            h.View.FinishTransitions();
            h.Pump();
            TextBox? Field() => Find<TextBox>(h.View.Sheets, b => b.Name == "CorrectArtistName");

            HoldArtist(h, () => Field()?.IsFocused == true);

            var field = Field()!;
            var toggle = Part<SettingsRow>(h, "CorrectArtistAll");
            var save = Part<Button>(h, "CorrectArtistSave");
            Assert.That((field.Text, field.SelectedText, toggle.IsOn, save.IsEnabled), Is.EqualTo(("LionSnake Studios", "LionSnake Studios", true, false)));
            Assert.That(toggle.Label, Is.EqualTo("Все треки «LionSnake Studios»"));
            Assert.That(Part<TextBlock>(h, "CorrectArtistScope").Text, Does.StartWith("2 трека. "));
            Assert.That(h.Shell.IsNowPlayingOpen, Is.True, "the same finger does not open the page of the artist");

            // What cannot be the artist of every track keeps the sheet with what was typed.
            field.Text = "Dessar feat. Neuer";
            h.Pump();
            h.Click(save);
            ShellHarness.PumpUntil(() => Find<TextBlock>(h.View.Sheets, t => t.Text == ShellTexts.CorrectArtistRefused) is not null);
            Assert.That(Field()?.Text, Is.EqualTo("Dessar feat. Neuer"));
            h.Click((Button)toggle.FocusTarget);
            Assert.That((save.IsEnabled, Find<TextBlock>(h.View.Sheets, t => t.Text == ShellTexts.CorrectArtistRefused || t.Text == ShellTexts.ArtistRequired)), Is.EqualTo((true, (TextBlock?)null)),
                "one track may have several artists");
            h.Click((Button)toggle.FocusTarget);

            field.Text = "des";
            h.Click(Button(h.View.Sheets, "Dessar"));
            Assert.That(field.Text, Is.EqualTo("Dessar"));
            h.Click(save);
            ShellHarness.PumpUntil(() => h.Snackbars.Current is not null);
            Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("«LionSnake Studios» теперь «Dessar»"));
            Assert.That(ArtistsWithTracks(h), Is.EqualTo(new Dictionary<string, long> { ["Dessar"] = 3 }));
            ShellHarness.PumpUntil(() => Field() is null);
            h.Snackbars.Activate(h.Snackbars.Current);
            ShellHarness.PumpUntil(() => ArtistsWithTracks(h).Count == 2);
            Assert.That(ArtistsWithTracks(h), Is.EqualTo(new Dictionary<string, long> { ["Dessar"] = 1, ["LionSnake Studios"] = 2 }));
            h.View.FinishTransitions();
            h.Pump();

            // One track: its tags change, and the artist leaves the title. The guess from the title stands under the field.
            HoldArtist(h, () => Field()?.IsFocused == true);
            h.Click((Button)Part<SettingsRow>(h, "CorrectArtistAll").FocusTarget);
            Assert.That(Part<TextBlock>(h, "CorrectArtistScope").Text, Is.EqualTo(ShellTexts.CorrectOneScope));
            h.Click(Button(h.View.Sheets, "Dessar"));
            h.Click(Part<Button>(h, "CorrectArtistSave"));
            ShellHarness.PumpUntil(() => h.Snackbars.Current?.Text == HealthTexts.TagsChanged);
            Assert.That(ArtistsWithTracks(h), Is.EqualTo(new Dictionary<string, long> { ["Dessar"] = 2, ["LionSnake Studios"] = 1 }));
            var written = rig.TagsOf(h.Library.Read(c => c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", file)))!);
            Assert.That((written.Title, written.Artists.Single()), Is.EqualTo(("Агитпроп", "Dessar")));
            Assert.That(h.Library.Count("SELECT count(*) FROM release r JOIN artist a ON a.id = r.album_artist_id WHERE a.name = 'LionSnake Studios' AND NOT EXISTS (SELECT 1 FROM track t JOIN recording_artist ra ON ra.recording_id = t.recording_id AND ra.artist_id = a.id WHERE t.release_id = r.id)"),
                Is.Zero, "an album of one track goes with it");
        }
        finally
        {
            App.Services = original;
        }
    }

    [AvaloniaTest]
    public async Task TwoArtistsOfTheTagsAreCorrectedOneByOne()
    {
        await using var h = Start(tracks: 0);
        await using var rig = MetadataRig.Over(h.Library);
        var original = App.Services;
        using var provider = new ServiceCollection().AddSingleton(Corrections(h, actions, rig)).BuildServiceProvider();
        App.Services = provider;
        try
        {
            await h.Library.IndexAsync(h.Library.Lib("two.mp3"), new Core.Library.Tags.TagSnapshot { Artists = ["Dessar", "KingKRA"], Title = "Дуэт" });
            h.StartAlbum();
            h.OpenNowPlaying();
            h.View.FinishTransitions();
            h.Pump();

            HoldArtist(h, () => Find<Button>(h.View.Sheets, b => Label(b) == "KingKRA") is not null);
            h.Click(Button(h.View.Sheets, "KingKRA"));
            var field = Part<TextBox>(h, "CorrectArtistName");
            Assert.That((field.Text, Find<SettingsRow>(h.View.Sheets, r => r.Name == "CorrectArtistAll")), Is.EqualTo(("KingKRA", (SettingsRow?)null)));
            field.Text = "K.R.A";
            h.Click(Part<Button>(h, "CorrectArtistSave"));
            ShellHarness.PumpUntil(() => h.Snackbars.Current?.Text == "«KingKRA» теперь «K.R.A»");

            Assert.That(ArtistsWithTracks(h), Is.EqualTo(new Dictionary<string, long> { ["Dessar"] = 1, ["K.R.A"] = 1 }));
        }
        finally
        {
            App.Services = original;
        }
    }

    [AvaloniaTest]
    public async Task TheMenuOfThePlayerCorrectsTheTrackItWasOpenedFor()
    {
        await using var h = Start(tracks: 0);
        await using var rig = MetadataRig.Over(h.Library);
        var original = App.Services;
        using var provider = new ServiceCollection().AddSingleton(Corrections(h, actions, rig)).BuildServiceProvider();
        App.Services = provider;
        try
        {
            await rig.ImportAsync("Первая", "KingKRA");
            await rig.ImportAsync("Вторая", "Dessar");
            h.StartAlbum();
            h.OpenNowPlaying();
            h.View.FinishTransitions();
            h.Pump();
            h.Click("NowPlayingMenuButton");
            ShellHarness.PumpUntil(() => Find<Button>(h.View.Sheets, b => Label(b) == "Исправить исполнителя") is not null);
            h.Pump();
            var before = h.NowPlaying.RenamedTrack;

            await h.Playback.Next();
            ShellHarness.PumpUntil(() => h.NowPlaying.RenamedTrack != before);
            h.Click(Button(h.View.Sheets, "Исправить исполнителя"));

            Assert.That(Part<TextBox>(h, "CorrectArtistName").Text, Is.EqualTo("KingKRA"));
        }
        finally
        {
            App.Services = original;
        }
    }

    [AvaloniaTest]
    public async Task TheMenuOfAnArtistCorrectsAndSeparates()
    {
        await using var h = Start(tracks: 0);
        await using var rig = MetadataRig.Over(h.Library);
        var original = App.Services;
        using var provider = new ServiceCollection().AddSingleton(Corrections(h, actions, rig)).BuildServiceProvider();
        App.Services = provider;
        try
        {
            await rig.ImportAsync("Первая", "K.R.A", "Demo");
            await rig.ImportAsync("Вторая", "KingKRA", "Demo 2");
            long Id(string name) => h.Library.Read(c => c.Scalar<long>("SELECT id FROM artist WHERE name = @n", ("@n", name)));
            Task Menu(string name) => actions.MenuAsync(new ListRow(Id(name), name, "", Section.Artists), null);
            h.Navigator.Open(new ArtistRef(Id("KingKRA")));
            Rendered(h, "Demo 2");
            h.View.FinishTransitions();

            await Menu("KingKRA");
            Assert.That(Find<Button>(h.View.Sheets, b => Label(b) == "Разъединить исполнителей"), Is.Null);
            h.Click(Button(h.View.Sheets, "Исправить исполнителя"));
            var field = Part<TextBox>(h, "CorrectArtistName");
            Assert.That(Find<SettingsRow>(h.View.Sheets, r => r.Name == "CorrectArtistAll"), Is.Null, "a correction from the menu is of every track");
            field.Text = "k.r";
            h.Click(Button(h.View.Sheets, "K.R.A"));
            h.Click(Part<Button>(h, "CorrectArtistSave"));
            ShellHarness.PumpUntil(() => h.Snackbars.Current?.Text == "«KingKRA» теперь «K.R.A»");

            // The page of the artist that is gone shows the one its tracks went to, with both albums.
            Refreshed(h, "Demo");
            Refreshed(h, "Demo 2");
            Assert.That(((LibraryScreenModel)Screen(h).DataContext!).Target, Is.EqualTo(new ArtistRef(Id("K.R.A"))));

            h.View.FinishTransitions();
            await Menu("K.R.A");
            h.Click(Button(h.View.Sheets, "Разъединить исполнителей"));
            h.Click(Button(h.View.Sheets, "KingKRA · 1 трек"));
            ShellHarness.PumpUntil(() => h.Snackbars.Current?.Text == "«KingKRA» снова отдельный исполнитель");
            Assert.That(ArtistsWithTracks(h), Is.EqualTo(new Dictionary<string, long> { ["K.R.A"] = 1, ["KingKRA"] = 1 }));
        }
        finally
        {
            App.Services = original;
        }
    }
}
