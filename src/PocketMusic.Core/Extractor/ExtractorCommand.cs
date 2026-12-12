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

    // The resident extractor: the same yt-dlp with the same observation of its requests, imported once. It reads one command per line on its
    // standard input ({"args": [...], "cwd": "...", "tmp": "..."}) and answers on its standard output: «O<tab>line» for a line of yt-dlp's
    // output, «E<tab>line» for a line of its errors, «X<tab>code» when the command ends. «PMREADY» tells that yt-dlp is imported.
    private const string Serve = """
        import email.utils, json, os, sys, tempfile, time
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
        channel = sys.stdout
        fixed = sys.argv[1:]

        class Lines:
            encoding = 'utf-8'
            errors = 'strict'

            def __init__(self, tag):
                self.tag = tag
                self.pending = ''

            def write(self, text):
                self.pending += text
                while '\n' in self.pending:
                    line, self.pending = self.pending.split('\n', 1)
                    channel.write(self.tag + '\t' + line.replace('\r', '') + '\n')
                channel.flush()
                return len(text)

            def end(self):
                if self.pending:
                    self.write('\n')

            def flush(self):
                channel.flush()

            def isatty(self):
                return False

            def writable(self):
                return True

        channel.write('PMREADY\n')
        channel.flush()
        while True:
            request = sys.stdin.readline()
            if not request:
                break
            command = json.loads(request)
            out, err = Lines('O'), Lines('E')
            sys.stdout, sys.stderr = out, err
            try:
                os.chdir(command['cwd'])
                os.environ['TMPDIR'] = command['tmp']
                tempfile.tempdir = None
                yt_dlp.main(fixed + command['args'])
                code = 0
            except SystemExit as exit:
                code = exit.code if isinstance(exit.code, int) else 0 if exit.code is None else 1
                if isinstance(exit.code, str):
                    err.write(exit.code + '\n')
            except BaseException as error:
                err.write('ERROR: ' + type(error).__name__ + '\n')
                code = 1
            finally:
                out.end()
                err.end()
                sys.stdout, sys.stderr = channel, sys.__stderr__
            channel.write('X\t' + str(code) + '\n')
            channel.flush()
        """;

    public static ExtractorCommand Create(string nativeDirectory, string prefix, string home, string staging,
        string versionDirectory, bool compiled, IReadOnlyList<string> arguments)
    {
        var modules = Path.Combine(versionDirectory, compiled ? "modules" : "yt-dlp");
        return new ExtractorCommand(["-P", "-s", "-c", Run, modules, .. Fixed(nativeDirectory, home), .. arguments],
            BuildEnvironment(nativeDirectory, prefix, home, staging));
    }

    /// <summary>
    /// The command of the resident extractor of a version: Python with yt-dlp imported once, which then runs one command after another.
    /// </summary>
    /// <param name="nativeDirectory">
    /// The native libraries of the app.
    /// </param>
    /// <param name="prefix">
    /// The prefix of Python.
    /// </param>
    /// <param name="home">
    /// The home of the extractor.
    /// </param>
    /// <param name="staging">
    /// The temporary directory between the commands.
    /// </param>
    /// <param name="versionDirectory">
    /// The compiled version.
    /// </param>
    /// <returns>
    /// The command; each command of the extractor adds its own arguments to the fixed ones.
    /// </returns>
    public static ExtractorCommand Server(string nativeDirectory, string prefix, string home, string staging, string versionDirectory) =>
        Server(Path.Combine(versionDirectory, "modules"), Fixed(nativeDirectory, home), BuildEnvironment(nativeDirectory, prefix, home, staging));

    /// <summary>
    /// The command of the resident extractor over any modules: the tests run it with a Python of the desktop and a stand-in of yt-dlp.
    /// </summary>
    /// <param name="modules">
    /// The directory that holds the package <c>yt_dlp</c>.
    /// </param>
    /// <param name="fixedArguments">
    /// The arguments every command begins with.
    /// </param>
    /// <param name="environment">
    /// The environment of the process.
    /// </param>
    /// <returns>
    /// The command.
    /// </returns>
    internal static ExtractorCommand Server(string modules, IReadOnlyList<string> fixedArguments, IReadOnlyDictionary<string, string> environment) =>
        new(["-P", "-s", "-c", Serve, modules, .. fixedArguments], environment);

    private static string[] Fixed(string nativeDirectory, string home) =>
    [
        "--ignore-config", "--no-plugin-dirs", "--no-js-runtimes",
        "--js-runtimes", "quickjs:" + Path.Combine(nativeDirectory, "libqjs.so"),
        "--no-remote-components", "--cache-dir", Path.Combine(home, "cache", "yt-dlp"),
    ];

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
