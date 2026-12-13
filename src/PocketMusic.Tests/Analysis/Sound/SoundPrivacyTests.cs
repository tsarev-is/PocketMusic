using System.Xml.Linq;
using Mono.Cecil;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.ViewModels;

namespace PocketMusic.Tests.Analysis.Sound;

/// <summary>
/// What leaves the phone for the sound analysis: the requests for the pinned files by a press, and no telemetry of the runtime.
/// </summary>
public sealed class SoundPrivacyTests
{
    private static readonly XNamespace Android = "http://schemas.android.com/apk/res/android";

    [Test]
    public void OnlyThePinnedAddressesAreAllowedAndOnlyForTheDownloadOfTheModel()
    {
        OutboundProvider? Asks(OutboundOperation operation, string uri, HttpMethod? method = null, bool redirect = false) =>
            OutboundRegistry.HttpProvider(operation, new Uri(uri), method ?? HttpMethod.Get, redirect, DiscogsEffNet.Spec.Files);

        foreach (var file in DiscogsEffNet.Spec.Files)
        {
            Assert.That(Asks(OutboundOperation.SoundModelDownload, file.Source.AbsoluteUri), Is.EqualTo(file.Provider));
            Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.SoundModelDownload, file.Source, HttpMethod.Get, false), Is.Null, "an app that pins no model");
            Assert.That(Asks(OutboundOperation.SoundModelDownload, file.Source.AbsoluteUri + "?track=1"), Is.Null, "nothing can be added to the address");
            Assert.That(Asks(OutboundOperation.SoundModelDownload, file.Source.AbsoluteUri, HttpMethod.Post), Is.Null);
            foreach (var operation in Enum.GetValues<OutboundOperation>().Where(o => o != OutboundOperation.SoundModelDownload))
                Assert.That(Asks(operation, file.Source.AbsoluteUri), Is.Null, $"{operation} {file.Name}");
        }
        Assert.That(Asks(OutboundOperation.SoundModelDownload, "https://essentia.upf.edu/models/other.onnx"), Is.Null);
        Assert.That(Asks(OutboundOperation.SoundModelDownload, "https://us.aws.cdn.hf.co/xet/file", redirect: true), Is.EqualTo(OutboundProvider.HuggingFace));
        Assert.That(Asks(OutboundOperation.SoundModelDownload, "https://us.aws.cdn.hf.co/xet/file"), Is.Null, "only where Hugging Face sends");
        Assert.That(Asks(OutboundOperation.SoundModelDownload, "https://hf.co.example.com/file", redirect: true), Is.Null);
    }

    [Test]
    public void TheJournalNamesTheOperationInTheWordsOfTheButton()
    {
        var row = OutboundLogViewModel.Format(new OutboundEntry(OutboundOperation.SoundModelDownload, OutboundProvider.HuggingFace, DateTimeOffset.UnixEpoch, true, false, false),
            DateTimeOffset.UnixEpoch);

        Assert.That((row.Text, row.Detail), Is.EqualTo(("Скачать модель", "Hugging Face · 00:00 · успешно")));
    }

    [Test]
    public void TheManifestRemovesTheTelemetryProviderOfTheRuntimeAndTheBuildChecksTheResult()
    {
        XNamespace tools = "http://schemas.android.com/tools";
        var manifest = XDocument.Load(RepositoryPaths.File("src", "PocketMusic.Android", "AndroidManifest.xml"));
        var provider = manifest.Descendants("provider").Single(p => p.Attribute(Android + "name")?.Value == "ai.onnxruntime.TelemetryInitializer");
        Assert.That(provider.Attribute(tools + "node")?.Value, Is.EqualTo("remove"));
        Assert.That(File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Android", "PocketMusic.Android.csproj")), Does.Contain("onnxruntime.targets"));

        // The manifest of the last Android build, with everything the libraries added to it.
        var merged = RepositoryPaths.File("src", "PocketMusic.Android", "obj", TestContext.CurrentContext.TestDirectory.Contains("Release") ? "Release" : "Debug",
            "net10.0-android", "android", "AndroidManifest.xml");
        if (!File.Exists(merged)) Assert.Ignore("Build the Android host to inspect the merged manifest.");
        var built = XDocument.Load(merged);
        Assert.That(built.Descendants("provider").Select(p => p.Attribute(Android + "name")?.Value), Has.None.Contains("onnxruntime").And.None.Contains("Telemetry"));
        IEnumerable<string?> Permissions(XDocument document) => document.Root!.Elements("uses-permission").Select(p => p.Attribute(Android + "name")?.Value);
        Assert.That(Permissions(built).Where(p => p!.StartsWith("android.permission.", StringComparison.Ordinal)), Is.SubsetOf(Permissions(manifest)), "no library adds a permission");
    }

    [Test]
    public void TheRuntimeIsReachedOnlyThroughTheDoorThatClosesTheTelemetry()
    {
        using var module = ModuleDefinition.ReadModule(typeof(SoundPrivacyTests).Assembly.Location);
        var model = module.GetTypes().Single(t => t.FullName == "PocketMusic.Android.Analysis.OnnxEmbeddingModel");
        var open = model.Methods.Single(m => m.Name == "Open").Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().Select(m => m.Name).ToList();
        Assert.That(open[0], Is.EqualTo("Start"), "before the first use of the runtime");

        var android = Directory.EnumerateFiles(RepositoryPaths.File("src", "PocketMusic.Android"), "*.cs", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(RepositoryPaths.File("src", "PocketMusic"), "*.cs", SearchOption.AllDirectories))
            .Concat(Directory.EnumerateFiles(RepositoryPaths.File("src", "PocketMusic.Core"), "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains("/obj/", StringComparison.Ordinal) && !f.Contains("/bin/", StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f).Contains("using Microsoft.ML.OnnxRuntime", StringComparison.Ordinal)).Select(Path.GetFileName).Order();
        Assert.That(android, Is.EqualTo(new[] { "OnnxEmbeddingModel.cs", "OnnxRuntimeHost.cs" }));
    }

    [Test]
    public void TheDownloadStaysClosedUntilTheLicenceIsConfirmed()
    {
        var targets = XDocument.Load(RepositoryPaths.File("build", "onnxruntime.targets"));

        Assert.That(targets.Descendants("SoundModelDownload").Single().Value, Is.EqualTo("false"));
        Assert.That(File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Android", "MainApplication.cs")), Does.Contain("a.Key == \"SoundModelDownload\")?.Value == \"true\""));
    }

    [Test]
    public void TheListOfArtifactsHasTheSourceVersionHashAndLicenceOfEveryModel()
    {
        var notices = File.ReadAllText(RepositoryPaths.File("THIRD-PARTY-NOTICES.md"));

        foreach (var file in DiscogsEffNet.Spec.Files)
        {
            var row = notices.Split('\n').SingleOrDefault(line => line.Contains(file.Sha256, StringComparison.Ordinal));
            Assert.That(row, Does.Contain(file.Name).And.Contain(file.Source.AbsoluteUri).And.Contain(file.License), file.Name);
        }
        Assert.That(DiscogsEffNet.ReadStyles(), Has.Length.EqualTo(400).And.Unique);
        Assert.That(DiscogsEffNet.Spec.Files.Select(f => f.Sha256), Is.Unique.And.All.Matches("^[0-9a-f]{64}$"));
    }
}
