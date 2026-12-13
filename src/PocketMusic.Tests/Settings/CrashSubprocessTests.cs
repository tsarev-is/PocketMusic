using System.Diagnostics;

namespace PocketMusic.Tests.Settings;

/// <summary>
/// The installed .NET handler, in a real process that dies of an exception on a background thread.
/// </summary>
public sealed class CrashSubprocessTests
{
    [Test]
    public void AnExceptionEscapingAWorkerThreadIsInTheCrashFileAfterTheProcessDies()
    {
        var folder = Directory.CreateTempSubdirectory("pm-crash-probe-");
        try
        {
            var assembly = typeof(Program).Assembly.Location;
            var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } path && File.Exists(path) ? path : "dotnet";
            var start = new ProcessStartInfo(host) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var argument in new[] { "exec", "--runtimeconfig", Path.ChangeExtension(assembly, ".runtimeconfig.json"),
                "--depsfile", Path.ChangeExtension(assembly, ".deps.json"), assembly, "crash-probe", folder.FullName })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            process.StandardOutput.ReadToEnd();
            Assert.That(process.WaitForExit(60_000), Is.True, "the probe ends");

            Assert.That(process.ExitCode, Is.Not.Zero.And.Not.EqualTo(3), "the process died of the exception: " + errors.Result);
            var crash = Path.Combine(folder.FullName, "crash-0.log");
            Assert.That(File.Exists(crash), Is.True, "the handler wrote before the process ended: " + errors.Result);
            var text = File.ReadAllText(crash);
            Assert.That(text, Does.Contain("System.InvalidOperationException").And.Contain("The probe worker failed.")
                .And.Contain("ThrowFromProbe").And.Contain(Program.WorkerName).And.Contain("\"Source\":\"AppDomain\"")
                .And.Contain("unhandled_exception"));
        }
        finally { folder.Delete(recursive: true); }
    }
}
