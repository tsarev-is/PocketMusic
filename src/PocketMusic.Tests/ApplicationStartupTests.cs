namespace PocketMusic.Tests;

/// <summary>
/// Guards the start of the Android process against managed code that runs before the .NET runtime is ready.
/// </summary>
[TestFixture]
[Category("Smoke")]
public sealed class ApplicationStartupTests
{
    // Application.attachBaseContext runs before the runtime registers its natives: an override there crashes every start
    // (UnsatisfiedLinkError on n_attachBaseContext, 0.6.4 on the owner's phone, 12.12.2026).
    [Test]
    public void TheApplicationDoesNotOverrideAttachBaseContext()
    {
        var source = File.ReadAllText(Path.Combine(RepositoryPaths.Root(), "src", "PocketMusic.Android", "MainApplication.cs"));
        Assert.That(source, Does.Not.Match(@"override\s+void\s+AttachBaseContext"));
    }
}
