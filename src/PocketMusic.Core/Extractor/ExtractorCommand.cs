namespace PocketMusic.Core.Extractor;

internal sealed record ExtractorCommand(IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment)
{
    // Put the trusted modules on sys.path explicitly. Staging may contain arbitrary user data.
    private const string Run = """
        import email.utils, json, os, sys, time
        from urllib.parse import urlsplit

        if os.getpgrp() != os.getpid():
            os.setsid()
        sys.path.insert(0, sys.argv.pop(1))
        import yt_dlp
        from yt_dlp.networking.exceptions import HTTPError

        open_url = yt_dlp.YoutubeDL.urlopen

        def report_redirect(start, response):
            origin = urlsplit(start)
            target = urlsplit(response.url)
            if (origin.scheme, origin.netloc) != (target.scheme, target.netloc):
                print('PMREDIRECT\t' + json.dumps(response.url), flush=True)

        def report_retry(response):
            value = response.headers.get('Retry-After')
            if not value:
                return
            try:
                seconds = int(value)
            except ValueError:
                try:
                    seconds = int(email.utils.parsedate_to_datetime(value).timestamp() - time.time())
                except (TypeError, ValueError):
                    return
            print('PMRETRY\t' + str(max(0, seconds)), flush=True)

        def observe_url(self, request):
            start = request if isinstance(request, str) else getattr(request, 'url', None) or request.full_url
            try:
                response = open_url(self, request)
            except HTTPError as error:
                report_redirect(start, error.response)
                report_retry(error.response)
                raise
            report_redirect(start, response)
            return response

        yt_dlp.YoutubeDL.urlopen = observe_url
        yt_dlp.main()
        """;

    public static ExtractorCommand Create(string nativeDirectory, string prefix, string home, string staging,
        string versionDirectory, bool compiled, IReadOnlyList<string> arguments)
    {
        var modules = Path.Combine(versionDirectory, compiled ? "modules" : "yt-dlp");
        return new ExtractorCommand(
            ["-P", "-s", "-c", Run, modules,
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
