namespace PocketMusic.Core.Extractor;

internal sealed record ExtractorCommand(IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment)
{
    // Put the trusted modules on sys.path explicitly. Staging may contain arbitrary user data.
    private const string RunCompiled =
        "import os, sys; os.getpgrp() != os.getpid() and os.setsid(); sys.path.insert(0, sys.argv.pop(1)); import yt_dlp; yt_dlp.main()";
    private const string RunZipapp =
        "import os, runpy, sys; os.getpgrp() != os.getpid() and os.setsid(); sys.argv.pop(0); runpy.run_path(sys.argv[0], run_name='__main__')";

    public static ExtractorCommand Create(string nativeDirectory, string prefix, string home, string staging,
        string versionDirectory, bool compiled, IReadOnlyList<string> arguments)
    {
        var python = compiled
            ? new[] { "-P", "-s", "-c", RunCompiled, Path.Combine(versionDirectory, "modules") }
            : ["-P", "-s", "-c", RunZipapp, Path.Combine(versionDirectory, "yt-dlp")];
        return new ExtractorCommand(
            [.. python,
                "--ignore-config", "--no-plugin-dirs", "--no-js-runtimes",
                "--js-runtimes", "quickjs:" + Path.Combine(nativeDirectory, "libqjs.so"),
                "--no-remote-components", "--cache-dir", Path.Combine(home, "cache", "yt-dlp"),
                .. arguments],
            BuildEnvironment(nativeDirectory, prefix, home, staging));
    }

    public static IReadOnlyDictionary<string, string> BuildEnvironment(
        string nativeDirectory, string prefix, string home, string staging) =>
        new Dictionary<string, string>
        {
            ["LD_LIBRARY_PATH"] = Path.Combine(prefix, "lib") + ":" + nativeDirectory,
            ["PYTHONHOME"] = prefix,
            ["PYTHONUTF8"] = "1",
            ["PYTHONIOENCODING"] = "utf-8",
            ["PYTHONDONTWRITEBYTECODE"] = "1",
            ["HOME"] = home,
            ["XDG_CONFIG_HOME"] = Path.Combine(home, "config"),
            ["XDG_CACHE_HOME"] = Path.Combine(home, "cache"),
            ["SSL_CERT_FILE"] = Path.Combine(prefix, "etc", "tls", "cert.pem"),
            ["TMPDIR"] = staging,
        };
}
