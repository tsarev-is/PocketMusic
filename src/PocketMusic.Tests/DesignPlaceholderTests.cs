using Avalonia;
using Avalonia.Headless.NUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using SkiaSharp;

namespace PocketMusic.Tests;

/// <summary>
/// The bundled placeholder pictures, their stable selection, their palettes and the artwork slot that shows them.
/// </summary>
public sealed class DesignPlaceholderTests
{
    private static readonly Rgb DarkBase = Rgb.FromBytes(0x0B, 0x0C, 0x0F);
    private static readonly Rgb LightBase = Rgb.FromBytes(0xFF, 0xFF, 0xFF);

    [AvaloniaTest]
    public void EveryPlaceholderIsBundledAsA512PixelSquare()
    {
        var folder = RepositoryPaths.File("src", "PocketMusic", "Assets", "Placeholders");
        Assert.That(Directory.GetFiles(folder).Select(Path.GetFileName),
            Is.EquivalentTo(ArtworkPlaceholders.All.Select(ArtworkPlaceholders.FileName)));
        Assert.That(ArtworkPlaceholders.All, Has.Count.EqualTo(13));
        foreach (var art in ArtworkPlaceholders.All)
        {
            Assert.That(AssetLoader.Exists(PlaceholderImages.Address(art)), Is.True, art.ToString());
            using (var stream = PlaceholderImages.Open(art))
            using (var decoded = SKBitmap.Decode(stream))
            {
                Assert.That((decoded.Width, decoded.Height), Is.EqualTo((512, 512)), art.ToString());
            }

            using var full = PlaceholderImages.Decode(art, PlaceholderImages.FullPixels);
            Assert.That(full.PixelSize, Is.EqualTo(new PixelSize(512, 512)), art.ToString());
            using var small = PlaceholderImages.Decode(art, 160);
            Assert.That(small.PixelSize, Is.EqualTo(new PixelSize(160, 160)), art.ToString());
        }
    }

    [Test]
    public void AnAlbumGetsTheSamePictureInEveryRun()
    {
        // Pinned values: a per-process hash (string.GetHashCode) would change them on every start of the app.
        Assert.That(ArtworkPlaceholders.ForRelease(1), Is.EqualTo(PlaceholderArt.CoverPlum));
        Assert.That(ArtworkPlaceholders.ForRelease(3), Is.EqualTo(PlaceholderArt.CoverBlue));
        Assert.That(ArtworkPlaceholders.ForRelease(42), Is.EqualTo(PlaceholderArt.CoverPlum));
        Assert.That(ArtworkPlaceholders.ForAlbum("Земфира", "Вендетта"), Is.EqualTo(PlaceholderArt.CoverTeal));
        Assert.That(ArtworkPlaceholders.ForTrack(5, null), Is.EqualTo(PlaceholderArt.CoverPlum));

        // The same album from any screen: its tracks share its picture, and names differing in case or spaces are the same album.
        Assert.That(ArtworkPlaceholders.ForTrack(77, 3), Is.EqualTo(ArtworkPlaceholders.ForRelease(3)));
        Assert.That(ArtworkPlaceholders.ForAlbum("  ЗЕМФИРА ", "вендетта"), Is.EqualTo(ArtworkPlaceholders.ForAlbum("Земфира", "Вендетта")));
    }

    [Test]
    public void SixHundredAlbumsSpreadOverAllSixPicturesWithoutBias()
    {
        foreach (var picks in new[]
        {
            Enumerable.Range(1, 600).Select(id => ArtworkPlaceholders.ForRelease(id)),
            Enumerable.Range(1, 600).Select(i => ArtworkPlaceholders.ForAlbum($"Artist {i % 37}", $"Album {i}")),
        })
        {
            var counts = picks.GroupBy(art => art).ToDictionary(group => group.Key, group => group.Count());
            Assert.That(counts.Keys, Is.EquivalentTo(ArtworkPlaceholders.Covers));
            Assert.That(counts.Values.Max(), Is.LessThanOrEqualTo(2 * counts.Values.Min()), string.Join(", ", counts));
        }
    }

    [Test]
    public void AnArtistGetsTheSamePictureByMbidThenSourceThenName()
    {
        const string mbid = "a8d9f3fd-2a44-46e7-9c2c-c8924122320d";
        Assert.That(ArtworkPlaceholders.ForArtist("Земфира", mbid), Is.EqualTo(PlaceholderArt.ArtistRose));
        Assert.That(ArtworkPlaceholders.ForArtist("Zemfira", " " + mbid.ToUpperInvariant(), "Bandcamp", "42"),
            Is.EqualTo(PlaceholderArt.ArtistRose));

        Assert.That(ArtworkPlaceholders.ForArtist("Radiohead", source: "YouTubeMusic", sourceId: "UCradiohead"),
            Is.EqualTo(PlaceholderArt.ArtistTeal));
        Assert.That(ArtworkPlaceholders.ForArtist("A different display name", " ", "YouTubeMusic", "UCradiohead"),
            Is.EqualTo(PlaceholderArt.ArtistTeal));
        Assert.That(ArtworkPlaceholders.ForArtist("Radiohead", source: "SoundCloud", sourceId: "UCradiohead"),
            Is.EqualTo(PlaceholderArt.ArtistBlue));

        Assert.That(ArtworkPlaceholders.ForArtist("  ЗЕМФИРА ", source: "YouTubeMusic", sourceId: " "),
            Is.EqualTo(PlaceholderArt.ArtistSage));
        Assert.That(ArtworkPlaceholders.ForArtist("Ёлка — «Live»"),
            Is.EqualTo(ArtworkPlaceholders.ForArtist("елка   - \"live\"")));
    }

    [Test]
    public void SixHundredArtistIdentitiesSpreadOverAllSixPictures()
    {
        foreach (var picks in new[]
        {
            Enumerable.Range(1, 600).Select(i => ArtworkPlaceholders.ForArtist($"Artist {i}")),
            Enumerable.Range(1, 600).Select(i => ArtworkPlaceholders.ForArtist("Same name", source: "YouTubeMusic", sourceId: $"UCartist{i}")),
            Enumerable.Range(1, 600).Select(i => ArtworkPlaceholders.ForArtist("Same name", mbid: $"00000000-0000-0000-0000-{i:D12}")),
        })
        {
            var counts = picks.GroupBy(art => art).ToDictionary(group => group.Key, group => group.Count());
            Assert.That(counts.Keys, Is.EquivalentTo(ArtworkPlaceholders.Artists));
            Assert.That(counts.Values.Max(), Is.LessThanOrEqualTo(2 * counts.Values.Min()), string.Join(", ", counts));
        }
    }

    [Test]
    public void TheAccentOfEveryAlbumPictureIsColouredAndReadable()
    {
        foreach (var art in ArtworkPlaceholders.Covers)
        {
            var palette = ArtworkPlaceholders.Palette(art);
            foreach (var (dark, background) in new[] { (true, DarkBase), (false, LightBase) })
            {
                var accent = AccentResolver.Resolve(palette, dark);
                Assert.That(accent, Is.Not.EqualTo(AccentResolver.Default(dark)), $"{art}: the picture's own colour, not the theme default");
                Assert.That(accent.Contrast(background), Is.GreaterThanOrEqualTo(4.5), $"{art}, dark {dark}: text on bg/base");
            }
        }
    }

    [Test]
    public void TheBakedPaletteIsMeasuredFromTheBundledPicture()
    {
        foreach (var art in ArtworkPlaceholders.All)
        {
            var file = RepositoryPaths.File("src", "PocketMusic", "Assets", "Placeholders", ArtworkPlaceholders.FileName(art));
            using var bitmap = SKBitmap.Decode(file);
            double r = 0, g = 0, b = 0, allR = 0, allG = 0, allB = 0;
            var bright = 0;
            foreach (var pixel in bitmap.Pixels)
            {
                allR += pixel.Red;
                allG += pixel.Green;
                allB += pixel.Blue;
                if (Rgb.FromBytes(pixel.Red, pixel.Green, pixel.Blue).Luminance > .05)
                {
                    bright++;
                    r += pixel.Red;
                    g += pixel.Green;
                    b += pixel.Blue;
                }
            }

            var palette = ArtworkPlaceholders.Palette(art);
            var total = (double)bitmap.Pixels.Length;
            AssertColor(palette.Vibrant!.Color, r / bright, g / bright, b / bright, art + " ribbons");
            Assert.That(palette.Vibrant.Share, Is.EqualTo(bright / total).Within(.02), art + " share");
            AssertColor(palette.Dominant!.Color, allR / total, allG / total, allB / total, art + " whole");
        }

        static void AssertColor(Rgb baked, double r, double g, double b, string what)
        {
            Assert.That(baked.R * 255, Is.EqualTo(r).Within(3), what);
            Assert.That(baked.G * 255, Is.EqualTo(g).Within(3), what);
            Assert.That(baked.B * 255, Is.EqualTo(b).Within(3), what);
        }
    }

    [AvaloniaTest]
    public void TheSlotShowsThePictureDecodedForItsSizeAndSharedBetweenSlots()
    {
        var row = new Artwork(48, 6) { Fallback = PlaceholderArt.CoverRose };
        var other = new Artwork(48, 6) { Fallback = PlaceholderArt.CoverRose };
        var header = new Artwork(ArtworkSize.AlbumHeader) { Fallback = PlaceholderArt.CoverRose };
        var plain = new Artwork(48, 6);
        var window = DesignTestApp.Show(new Avalonia.Controls.StackPanel { Children = { row, other, header, plain } });
        try
        {
            Assert.That(row.Bounds.Size, Is.EqualTo(new Size(48, 48)), "the picture does not change the reserved size");
            Assert.That(row.CornerRadius, Is.EqualTo(new CornerRadius(6)));
            Assert.That(row.ShownFallback, Is.EqualTo(PlaceholderArt.CoverRose));
            Assert.That(row.Placeholder.IsVisible, Is.False);
            Shell.ShellHarness.PumpUntil(() => row.FallbackSource is not null && other.FallbackSource is not null && header.FallbackSource is not null);
            Assert.That(((Bitmap)row.FallbackSource!).PixelSize.Width, Is.EqualTo(160));
            Assert.That(other.FallbackSource, Is.SameAs(row.FallbackSource), "one decoded bitmap for every slot of the size");
            Assert.That(((Bitmap)header.FallbackSource!).PixelSize.Width, Is.EqualTo(512));
            Assert.That(plain.ShownFallback, Is.Null);
            Assert.That(plain.Placeholder.IsVisible, Is.True, "without a picture the glyph stays");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void ACoverThatArrivesReplacesThePictureAndAMissingOneBringsItBack()
    {
        var art = new Artwork(144, 10) { Fallback = PlaceholderArt.CoverAmber };
        var window = DesignTestApp.Show(art);
        try
        {
            Assert.That(art.ShownFallback, Is.EqualTo(PlaceholderArt.CoverAmber));
            using var cover = new WriteableBitmap(new PixelSize(8, 8), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            art.Source = cover;
            Assert.That(art.ShownFallback, Is.Null);
            Assert.That(art.Placeholder.IsVisible, Is.False);
            var fallback = art.GetVisualDescendants().OfType<Avalonia.Controls.Image>().Single(image => image.Name == "ArtworkFallback");
            Shell.ShellHarness.Wait(TimeSpan.FromMilliseconds(400));

            Assert.That(fallback.IsVisible, Is.False, "the picture lets go once the cover has faded in");
            art.Source = null;
            Assert.That(art.ShownFallback, Is.EqualTo(PlaceholderArt.CoverAmber));
            Assert.That(fallback.IsVisible, Is.True);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void TheFirstUseDecodesOffTheUiThreadAndOnlyASlotStillAskingGetsThePicture()
    {
        PlaceholderImages.Forget();
        var waiting = new Artwork(48, 6) { Fallback = PlaceholderArt.CoverSage };
        var covered = new Artwork(48, 6) { Fallback = PlaceholderArt.CoverSage };
        var rebound = new Artwork(48, 6) { Fallback = PlaceholderArt.CoverSage };
        Assert.That(waiting.FallbackSource, Is.Null, "the UI thread does not decode the picture");
        Assert.That(waiting.ShownFallback, Is.EqualTo(PlaceholderArt.CoverSage), "the slot is reserved for it");
        var decode = PlaceholderImages.GetAsync(PlaceholderArt.CoverSage, 160);
        Assert.That(PlaceholderImages.GetAsync(PlaceholderArt.CoverSage, 160), Is.SameAs(decode), "slots asking at once share one decode");

        // Before the decode ends, one slot gets its cover and another is rebound to a different album.
        using var cover = new WriteableBitmap(new PixelSize(8, 8), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        covered.Source = cover;
        rebound.Fallback = PlaceholderArt.CoverTeal;
        var teal = PlaceholderImages.GetAsync(PlaceholderArt.CoverTeal, 160);
        Assert.That(decode.Wait(TimeSpan.FromSeconds(10)) && teal.Wait(TimeSpan.FromSeconds(10)));
        Shell.ShellHarness.PumpUntil(() => waiting.FallbackSource is not null && rebound.FallbackSource is not null);

        Assert.That(waiting.FallbackSource, Is.SameAs(decode.Result));
        Assert.That(covered.FallbackSource, Is.Null, "the cover arrived first: the late picture is not applied");
        Assert.That(covered.ShownFallback, Is.Null);
        Assert.That(rebound.FallbackSource, Is.SameAs(teal.Result), "the rebound slot shows its own album, not the earlier one");
    }
}
