using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem.Controls;

namespace PocketMusic.Tests.Shell;

/// <summary>
/// The rows of the lists mark the track that plays now, by themselves.
/// </summary>
public sealed class PlayingRowTests
{
    private IServiceProvider? _original;
    private ShellHarness _shell = null!;
    private ServiceProvider _services = null!;

    [SetUp]
    public void Start()
    {
        _shell = ShellHarness.Create();
        _original = App.Services;
        _services = new ServiceCollection().AddSingleton(_shell.Session).BuildServiceProvider();
        App.Services = _services;
    }

    [TearDown]
    public async Task Stop()
    {
        App.Services = _original!;
        _services.Dispose();
        await _shell.DisposeAsync();
    }

    [AvaloniaTest]
    public void OnlyTheRowsOfTheTwoTracksChange_AndARecycledRowShowsItsOwnTrack()
    {
        var rows = Enumerable.Range(1, 6).Select(i => Row(i, i > 3 ? RowVariant.Library : RowVariant.Album)).ToList();
        var list = new StackPanel();
        list.Children.AddRange(rows);
        var window = DesignTestApp.Show(list);
        try
        {
            Assert.That(States(), Is.EqualTo(Enumerable.Repeat(TrackState.Idle, 6)));
            _shell.StartAlbum(1);
            Assert.That(States(), Is.EqualTo(new[] { TrackState.Idle, TrackState.Playing, TrackState.Idle, TrackState.Idle, TrackState.Idle, TrackState.Idle }));

            var row = rows[1];
            var bars = Bars(row);
            Assert.That((Number(row).IsVisible, bars.IsEffectivelyVisible, bars.Running), Is.EqualTo((false, true, true)), "the sign takes the place of the number");
            Assert.That(Color(Title(row)), Is.EqualTo(((ISolidColorBrush)window.FindResource(window.ActualThemeVariant, "Accent")!).Color));
            Assert.That(Name(row), Does.EndWith(", играет сейчас"));
            window.UpdateLayout();
            Assert.That(Left(Title(row)), Is.EqualTo(Left(Title(rows[0]))).Within(.5), "the title stays where it was");

            var touched = new HashSet<TrackRow>();
            foreach (var one in rows) Title(one).PropertyChanged += (_, _) => touched.Add(one);
            _shell.Playback.RaiseState();
            Assert.That(touched, Is.Empty, "a tick of the position changes no row");
            _shell.Playback.Engine.JumpTo(_shell.Session.Queue.Entries[4].EntryId);
            Assert.That(States(), Is.EqualTo(new[] { TrackState.Idle, TrackState.Idle, TrackState.Idle, TrackState.Idle, TrackState.Playing, TrackState.Idle }));
            Assert.That(touched, Is.EquivalentTo(new[] { rows[1], rows[4] }));
            Assert.That((Number(row).IsVisible, bars.IsVisible, bars.Running, Name(row).Contains("играет", StringComparison.Ordinal)), Is.EqualTo((true, false, false, false)));
            Assert.That((rows[4].ArtworkSlot.IsVisible, Bars(rows[4]).IsEffectivelyVisible), Is.EqualTo((true, true)), "over the cover");

            _shell.Playback.Engine.Pause();
            Assert.That((rows[4].State, Bars(rows[4]).IsEffectivelyVisible, Bars(rows[4]).Running), Is.EqualTo((TrackState.Paused, true, false)), "still bars in a pause");
            Assert.That(Name(rows[4]), Does.EndWith(", на паузе"));

            // The list scrolled: the control of the fifth track stands for the third now, and another one for the fifth.
            rows[4].TrackId = 3;
            rows[0].TrackId = 5;
            Assert.That((rows[4].State, rows[0].State), Is.EqualTo((TrackState.Idle, TrackState.Paused)));
        }
        finally { window.Close(); }

        TrackState[] States() => [.. rows.Select(r => r.State)];
        double Left(Control control) => control.TranslatePoint(default, window)!.Value.X;
    }

    [AvaloniaTest]
    public void APreviewIsNoTrackOfTheList_AndADetachedRowFollowsAgainWhenItComesBack()
    {
        var row = Row(1, RowVariant.Library);
        var host = new Border { Child = row };
        var window = DesignTestApp.Show(host);
        try
        {
            _shell.StartAlbum();
            Assert.That(row.State, Is.EqualTo(TrackState.Playing));
            _shell.Playback.Engine.StartPreview(new PreviewItem("YouTubeMusic:vid00000001", "https://stream.example/a", new Dictionary<string, string>(), "Creep", "Radiohead", 239_000));
            Assert.That(row.State, Is.EqualTo(TrackState.Idle));
            _shell.Playback.Engine.EndPreview();
            Assert.That(row.State, Is.EqualTo(TrackState.Playing));

            host.Child = null;
            _shell.Playback.Engine.Next();
            host.Child = row;
            Assert.That(row.State, Is.EqualTo(TrackState.Idle));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void WithoutAnimationsTheBarsStandStill()
    {
        var app = (App)Application.Current!;
        var row = Row(1, RowVariant.Album);
        var window = DesignTestApp.Show(row);
        try
        {
            app.Motion.Reduce(true);
            _shell.StartAlbum();
            Assert.That((Bars(row).IsEffectivelyVisible, Bars(row).Running), Is.EqualTo((true, false)));
        }
        finally
        {
            app.Motion.Reduce(false);
            window.Close();
        }
    }

    private static TrackRow Row(int track, RowVariant variant) => new()
    {
        TrackId = track,
        Model = new("Название " + track, "Исполнитель", "Альбом", TimeSpan.FromMinutes(4), variant, AlbumArtist: "Исполнитель", Number: track),
    };

    private static Equalizer Bars(TrackRow row) => row.GetVisualDescendants().OfType<Equalizer>().Single();

    private static TextBlock Title(TrackRow row) => row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == row.Model.Title);

    private static TextBlock Number(TrackRow row) => row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == row.Model.Number.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static string Name(TrackRow row) => AutomationProperties.GetName(row.GetVisualDescendants().OfType<ItemSurface>().Single())!;

    private static Color Color(TextBlock text) => ((ISolidColorBrush)text.Foreground!).Color;
}
