namespace PocketMusic.Tests.Search;

/// <summary>
/// Requirement «Поиск по коллекции без сети»: the search code has no way to reach the network.
/// </summary>
public sealed class NoNetworkTests
{
    private static readonly string[] Forbidden =
    [
        "System.Net", "HttpClient", "WebRequest", "Socket", "WebSocket", "Uri(\"http", "createSpeechRecognizer", "CreateSpeechRecognizer(",
    ];

    [Test]
    public void SearchSources_DoNotUseNetworkTypes()
    {
        var folders = new[]
        {
            RepositoryPaths.File("src", "PocketMusic.Core", "Search"),
            RepositoryPaths.File("src", "PocketMusic", "Search"),
            RepositoryPaths.File("src", "PocketMusic.Android", "Search"),
        };
        var offenders = folders.SelectMany(f => Directory.EnumerateFiles(f, "*.cs", SearchOption.AllDirectories))
            .SelectMany(file => Forbidden.Where(word => File.ReadAllText(file).Contains(word, StringComparison.Ordinal)).Select(word => Path.GetFileName(file) + ": " + word))
            .ToList();
        Assert.That(offenders, Is.Empty);
    }
}
