using System.ComponentModel;
using System.Diagnostics;

namespace PocketMusic.Tests.Networking;

/// <summary>
/// Runs a program of the desktop: Python or the JDK. A test whose program is not installed is ignored.
/// </summary>
internal static class HostTool
{
    /// <summary>
    /// Runs a program to its end, without the proxy of the desktop, which would turn the routes off.
    /// </summary>
    /// <param name="tool">
    /// The program.
    /// </param>
    /// <param name="arguments">
    /// Its arguments.
    /// </param>
    /// <param name="environment">
    /// The variables added to its environment.
    /// </param>
    /// <param name="input">
    /// What it reads on its standard input.
    /// </param>
    /// <returns>
    /// The lines of its standard output; the test fails with its errors when it ends with another code than zero.
    /// </returns>
    public static async Task<string[]> RunAsync(string tool, IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null, string input = "")
    {
        var info = new ProcessStartInfo(tool)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        foreach (var name in new[] { "http_proxy", "https_proxy", "all_proxy" })
        {
            info.Environment.Remove(name);
            info.Environment.Remove(name.ToUpperInvariant());
        }

        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
            info.Environment[name] = value;
        Process process;
        try
        {
            process = Process.Start(info) ?? throw new IOException("No " + tool + ".");
        }
        catch (Win32Exception)
        {
            Assert.Ignore(tool + " is not installed.");
            throw;
        }

        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteAsync(input);
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            Assert.That(process.ExitCode, Is.Zero, await errors);
            return (await output).Split('\n')[..^1];
        }
    }
}
