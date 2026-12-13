#if DEBUG
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using PocketMusic.DesignSystem.Gallery;

namespace PocketMusic.Tests;

public sealed class SheetProbeTests
{
    [AvaloniaTest]
    public async Task BlurVariantsUseTheContentSnapshotAndTheCachedThumbnail()
    {
        var probe = new SheetProbe();
        var window = DesignTestApp.Show(probe);
        try
        {
            await probe.PrepareAsync();
            var background = probe.Children.OfType<Image>().Single();
            probe.Variant(0);
            Assert.That(background.Source, Is.Null);
            probe.Variant(1);
            Assert.That(background.Source, Is.TypeOf<RenderTargetBitmap>());
            Assert.That(background.Source!.Size, Is.EqualTo(probe.Bounds.Size));
            Assert.That(background.Effect, Is.TypeOf<BlurEffect>());
            probe.Variant(2);
            Assert.That(background.Source!.Size, Is.EqualTo(new Avalonia.Size(96, 96)));
            Assert.That(background.Effect, Is.Null);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest, Category("Perf"), Explicit("Measure the variants of the sheet on an idle host.")]
    public async Task CompareHeadlessRenderCosts()
    {
        var probe = new SheetProbe();
        var window = DesignTestApp.Show(probe);
        try
        {
            await probe.PrepareAsync();
            foreach (var variant in new[] { 0, 1, 2 })
            {
                probe.Variant(variant);
                List<double> samples = [];
                for (int i = 0; i < SheetProbe.Cycles * 42; ++i)
                {
                    int frame = i % 42;
                    long start = Stopwatch.GetTimestamp();
                    probe.Sample(frame < 24 ? frame / 24d : (42 - frame) / 18d);
                    using var rendered = window.CaptureRenderedFrame();
                    samples.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    Assert.That(rendered, Is.Not.Null);
                }
                TestContext.Progress.WriteLine($"Variant {variant}, {samples.Count} frames, p95 {SheetProbe.P95(samples):F2} ms");
            }
        }
        finally { window.Close(); }
    }
}
#endif
