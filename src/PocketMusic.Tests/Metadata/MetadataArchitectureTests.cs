using Mono.Cecil;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// Scenario «Воспроизведение трека»: the player never reaches for MusicBrainz or Cover Art Archive.
/// </summary>
public sealed class MetadataArchitectureTests
{
    [TestCase("PocketMusic.Core")]
    [TestCase("PocketMusic")]
    public void PlaybackAndRadioTypesDoNotReferenceTheMetadataModule(string assembly)
    {
        using var module = ModuleDefinition.ReadModule(Path.Combine(TestContext.CurrentContext.TestDirectory, assembly + ".dll"));
        var violations = new List<string>();
        foreach (var type in module.GetTypes())
        {
            var owner = type;
            while (owner.DeclaringType is { } parent)
            {
                owner = parent;
            }

            if (!owner.Namespace.Split('.').Any(part => part is "Playback" or "Radio"))
            {
                continue;
            }

            violations.AddRange(type.Fields.Select(f => f.FullName).Where(Metadata));
            violations.AddRange(type.Methods.Select(m => m.FullName).Where(Metadata));
            foreach (var method in type.Methods.Where(m => m.HasBody))
            {
                violations.AddRange(method.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().Select(c => $"{method.FullName} -> {c.FullName}").Where(Metadata));
            }
        }

        Assert.That(violations, Is.Empty);
    }

    [Test]
    public void TheEnrichmentOnlyKnowsThePlayerThroughTheNarrowPlayingTracksInterface()
    {
        using var module = ModuleDefinition.ReadModule(Path.Combine(TestContext.CurrentContext.TestDirectory, "PocketMusic.Core.dll"));
        var users = module.GetTypes()
            .Where(t => t.Namespace.StartsWith("PocketMusic.Core.Metadata", StringComparison.Ordinal))
            .Where(t => t.Fields.Any(f => f.FieldType.FullName.Contains("Playback.IPlaybackService", StringComparison.Ordinal)))
            .Select(t => t.Name)
            .ToList();

        Assert.That(users, Is.EqualTo(new[] { "PlaybackInUse" }), "only the adapter that tells which track is current");
    }

    private static bool Metadata(string signature) => signature.Contains("PocketMusic.Core.Metadata.", StringComparison.Ordinal);
}
