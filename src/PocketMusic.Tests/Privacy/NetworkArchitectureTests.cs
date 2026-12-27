using Mono.Cecil;
using PocketMusic.Core.Networking;

namespace PocketMusic.Tests.Privacy;

[Category("Smoke")]
public sealed class NetworkArchitectureTests
{
    [TestCase("PocketMusic.Core")]
    [TestCase("PocketMusic")]
    [TestCase("PocketMusic.Android")]
    public void OnlyTheFactoryOpensNetworkClientsAndPlaybackAndRadioHaveNoNetworkDependencies(string assembly)
    {
        var output = TestContext.CurrentContext.TestDirectory;
        var path = Path.Combine(output, assembly + ".dll");
        if (assembly == "PocketMusic.Android")
        {
            var configuration = Directory.GetParent(output)!.Name;
            path = RepositoryPaths.File("src", assembly, "bin", configuration, "net10.0-android", assembly + ".dll");
            if (!File.Exists(path))
                Assert.Ignore("Build the Android host to inspect its compiled methods.");
        }

        using var module = ModuleDefinition.ReadModule(path);
        var violations = new List<string>();
        foreach (var type in module.GetTypes())
        {
            var owner = type;
            while (owner.DeclaringType is { } parent)
                owner = parent;
            // The sync with the owner's other device opens its sockets in one place, which knows only addresses of the local network
            // (its own tests check that); nothing on the internet can be reached through it.
            if (owner.FullName == typeof(OutboundHttpClientFactory).FullName || owner.FullName == "PocketMusic.Core.Sync.LanSockets")
                continue;
            // The app and its worker talk through a pair of sockets without an address: it may be wrapped there, but nothing connected or bound.
            bool wrapsPair = owner.FullName == "PocketMusic.Android.Worker.WorkerSocket";
            bool offline = owner.Namespace.Split('.').Any(part => part is "Playback" or "Radio");
            foreach (var method in type.Methods.Where(m => m.HasBody))
            {
                foreach (var call in method.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>())
                {
                    if (OpensNetwork(call) && !(wrapsPair && call.Name == ".ctor") || offline && NetworkDependency(call.FullName))
                        violations.Add($"{method.FullName} -> {call.FullName}");
                }
            }

            if (offline)
            {
                violations.AddRange(type.Fields.Select(f => f.FullName).Where(NetworkDependency));
                violations.AddRange(type.Methods.Select(m => m.FullName).Where(NetworkDependency));
            }
        }
        Assert.That(violations, Is.Empty);
    }

    private static bool OpensNetwork(MethodReference method)
    {
        var type = method.DeclaringType.FullName;
        return type.StartsWith("System.Net.Sockets.", StringComparison.Ordinal)
            || type.StartsWith("Java.Net.Socket", StringComparison.Ordinal)
            || type is "Java.Net.URL" && method.Name.StartsWith("Open", StringComparison.Ordinal)
            || type is "System.Net.Http.SocketsHttpHandler" or "System.Net.Http.HttpClientHandler"
            || type is "System.Net.Http.HttpClient" or "System.Net.Http.HttpMessageInvoker" && method.Name == ".ctor"
            || type is "System.Net.WebRequest" or "System.Net.WebClient" or "System.Net.WebSockets.ClientWebSocket";
    }

    private static bool NetworkDependency(string signature) => new[]
    {
        "System.Net.Http.", "System.Net.Sockets.", "PocketMusic.Core.Networking.", "PocketMusic.Core.Metadata.Outbound.",
        "PocketMusic.Core.Platform.IExtractorRuntime", "PocketMusic.Core.Extractor.", "Java.Net.Socket",
    }.Any(signature.Contains);
}
