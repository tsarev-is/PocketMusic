using System.Diagnostics;
using System.Xml.Linq;

namespace PocketMusic.Tests;

/// <summary>
/// versionCode is computed from the version number by build/Versioning.targets; no Android workload is needed to check it.
/// </summary>
[Category("Smoke")]
public sealed class VersionCodeTests
{
    private string _directory = "";

    [SetUp]
    public void CreateDirectory()
    {
        _directory = Path.Combine(Path.GetTempPath(), "pocketmusic-version-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void DeleteDirectory()
    {
        Directory.Delete(_directory, recursive: true);
    }

    [TestCase("0.1.0", "100")]
    [TestCase("0.2.0", "200")]
    [TestCase("1.2.3", "10203")]
    [TestCase("0.99.99", "9999")]
    public void ApplicationVersion_IsComputedFromTheVersionNumber(string version, string expected)
    {
        var result = RunMsBuild(version, "-getProperty:ApplicationVersion");

        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.Zero, result.Output);
            Assert.That(result.Output.Trim(), Is.EqualTo(expected));
        });
    }

    [TestCase("0.100.0")]
    [TestCase("0.2.100")]
    [TestCase("1.2")]
    [TestCase("1.2.3.4")]
    [TestCase("1.x.3")]
    public void ValidateVersion_FailsForUnsupportedVersions(string version)
    {
        var result = RunMsBuild(version, "-t:PmValidateVersion");

        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.Not.Zero, result.Output);
            Assert.That(result.Output, Does.Contain("ApplicationDisplayVersion"));
        });
    }

    [Test]
    public void ValidateVersion_PassesForTheCurrentVersion()
    {
        var result = RunMsBuild("0.1.0", "-t:PmValidateVersion");

        Assert.That(result.ExitCode, Is.Zero, result.Output);
    }

    [Test]
    public void AndroidProject_UsesTheComputedVersionCode()
    {
        var project = RepositoryPaths.File("src", "PocketMusic.Android", "PocketMusic.Android.csproj");
        var declared = XDocument.Load(project).Descendants("ApplicationDisplayVersion").Single().Value;
        var version = Version.Parse(declared);
        var expected = version.Major * 10000 + version.Minor * 100 + version.Build;

        var result = Run("msbuild", project, "-getProperty:ApplicationVersion", "-nologo");

        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.Zero, result.Output);
            Assert.That(result.Output.Trim(), Is.EqualTo(expected.ToString()), $"Version {declared} must give versionCode {expected}.");
        });
    }

    private (int ExitCode, string Output) RunMsBuild(string version, string argument)
    {
        var targets = RepositoryPaths.File("build", "Versioning.targets");
        var project = Path.Combine(_directory, "Version.proj");
        File.WriteAllText(project, $"""
            <Project>
                <PropertyGroup><ApplicationDisplayVersion>{version}</ApplicationDisplayVersion></PropertyGroup>
                <Import Project="{targets}" />
            </Project>
            """);

        return Run("msbuild", project, argument, "-nologo");
    }

    private static (int ExitCode, string Output) Run(params string[] arguments)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        info.Environment["DOTNET_NOLOGO"] = "1";
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";

        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result);
    }
}
