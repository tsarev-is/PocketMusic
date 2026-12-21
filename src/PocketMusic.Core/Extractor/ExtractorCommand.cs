using PocketMusic.Core.Networking;

namespace PocketMusic.Core.Extractor;

internal sealed record ExtractorCommand(IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment)
{
    // What both forms of the extractor begin with: the connection routes, yt-dlp and the observation of its requests.
    //
    // PM_ROUTES holds the table of the connection routes. A connection to one of its hosts goes to the address of its rule and shows the
    // cover name in TLS, and the certificate has to be of the host or of the cover name. A route that does not connect within ten seconds is
    // followed by the ordinary connection in its place, before anything of the request is sent, and the host then keeps the ordinary way for
    // ten minutes, or until that way fails too. A server that refuses the host (421) sends it the same way from the next request on.
    // «PMCONN<tab>family<tab>Routed|Failed|Ordinary» tells the app of each such connection. The bundle carries only the handler of yt-dlp
    // over urllib, which connects through the method replaced here; one over curl would not, so it stays off.
    private const string Start = """
        import email.utils, http.client, json, os, shutil, socket, ssl, sys, tempfile, threading, time
        from urllib.parse import urlsplit
        from urllib.request import getproxies

        if os.getpgrp() != os.getpid():
            os.setsid()
        sys.path.insert(0, sys.argv.pop(1))

        routes = json.loads(os.environ.pop('PM_ROUTES', '[]'))
        connect = http.client.HTTPSConnection.connect
        # The hosts whose route failed, and when. An ordinary failure forgets only the failure that led to it, not a later one.
        failures, failures_lock = {}, threading.Lock()
        # The host and the route of the last connection of a thread, when it was made by the route.
        connection = threading.local()

        def find_route(host):
            name = host.lower().removesuffix('.')
            for route in routes:
                if any(name.endswith(h[1:]) if h.startswith('*.') else name == h for h in route['hosts']):
                    return name, route
            return name, None

        def report_route(route, outcome):
            sys.__stdout__.write('PMCONN\t%s\t%s\n' % (route['family'], outcome))
            sys.__stdout__.flush()

        def last_failure(name):
            with failures_lock:
                failed = failures.get(name)
                return failed if failed is not None and time.monotonic() - failed < 600 else None

        def route_failed(name, route):
            failed = time.monotonic()
            with failures_lock:
                failures[name] = failed
            report_route(route, 'Failed')
            return failed

        def forget_failure(name, failed):
            with failures_lock:
                if failures.get(name) == failed:
                    del failures[name]

        # The roots are those of SSL_CERT_FILE, which the handlers of yt-dlp load too: the bundle has no certifi.
        routed_context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        routed_context.check_hostname = False
        routed_context.set_alpn_protocols(['http/1.1'])

        def issued_for(certificate, host):
            names = [value.lower() for kind, value in certificate.get('subjectAltName', ()) if kind == 'DNS']
            return host in names or '*.' + host.partition('.')[2] in names

        def make_routed(self, name, route):
            timeout = socket.getdefaulttimeout() if self.timeout is socket._GLOBAL_DEFAULT_TIMEOUT else self.timeout
            deadline = time.monotonic() + (10 if timeout is None else min(timeout, 10))

            def left():
                seconds = deadline - time.monotonic()
                if seconds <= 0:
                    raise TimeoutError('timed out')
                return seconds

            sock, refused = None, OSError('no address')
            for family, kind, protocol, _, address in socket.getaddrinfo(
                    route['cover'] if route['atCover'] else self.host, self.port, 0, socket.SOCK_STREAM):
                sock = socket.socket(family, kind, protocol)
                try:
                    sock.settimeout(left())
                    if self.source_address:
                        sock.bind(self.source_address)
                    sock.connect(address)
                    break
                except OSError as error:
                    sock.close()
                    sock, refused = None, error
            if sock is None:
                raise refused
            try:
                sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                if not routed_context.cert_store_stats()['x509_ca']:
                    routed_context.load_default_certs()
                sock.settimeout(left())
                sock = routed_context.wrap_socket(sock, server_hostname=route['cover'])
                if not any(issued_for(sock.getpeercert(), host) for host in (name, route['cover'])):
                    raise ssl.SSLCertVerificationError('certificate verify failed: issued neither for the host nor for the cover name')
                sock.settimeout(timeout)
            except BaseException:
                sock.close()
                raise
            return sock

        def connect_routed(self):
            connection.routed = None
            name, route = find_route(self.host)
            if route is None or self._tunnel_host:
                return connect(self)
            failed = last_failure(name)
            if failed is None:
                try:
                    self.sock = make_routed(self, name, route)
                except OSError:
                    failed = route_failed(name, route)
                else:
                    connection.routed = name, route
                    report_route(route, 'Routed')
                    return
            report_route(route, 'Ordinary')
            try:
                connect(self)
            except OSError:
                forget_failure(name, failed)
                raise

        if routes and not getproxies():
            http.client.HTTPSConnection.connect = connect_routed
            sys.modules['curl_cffi'] = None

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
            connection.routed = None
            try:
                response = open_url(self, request)
            except HTTPError as error:
                if error.status == 421 and connection.routed:
                    route_failed(*connection.routed)
                report_redirect(start, error.response)
                report_retry(error.response)
                raise
            report_redirect(start, response)
            return response

        yt_dlp.YoutubeDL.urlopen = observe_url

        """;

    // Put the trusted modules on sys.path explicitly. Staging may contain arbitrary user data.
    private const string Run = Start + "yt_dlp.main()";

    // The resident extractor: the same yt-dlp with the same observation of its requests, imported once. It reads one command per line on its
    // standard input ({"args": [...], "cwd": "...", "tmp": "..."}) and answers on its standard output: «O<tab>line» for a line of yt-dlp's
    // output, «E<tab>line» for a line of its errors, «X<tab>code» when the command ends. «PMREADY» tells that yt-dlp is imported.
    // A command with "scripts": true lets the host solve the JavaScript challenges of YouTube: the provider registered here, ahead of
    // QuickJS, writes «J<tab>"program"» and reads one line on the standard input, {"output": "..."} with what the program printed or
    // {"error": "..."}, after which QuickJS solves them. «S<tab>engine<tab>ms<tab>ok|partial|rejected|failed» tells how long the runtime
    // took for a batch and whether yt-dlp took every result, some of them or none. A command with "afresh": true first drops what yt-dlp
    // worked out for the challenges and kept in its cache.
    private const string Serve = Start + """
        channel = sys.stdout
        fixed = sys.argv[1:]
        host_scripts = False

        def report_solved(engine, ms, result):
            channel.write('S\t%s\t%d\t%s\n' % (engine, ms, result))
            channel.flush()

        def timed(run):
            # The time of the runtime alone, without the download of the player.
            def measured(self, stdin, /):
                started = time.monotonic()
                self._host_ran = True
                try:
                    return run(self, stdin)
                except BaseException:
                    self._host_failed = True
                    raise
                finally:
                    self._host_ms = getattr(self, '_host_ms', 0) + (time.monotonic() - started) * 1000
            return measured

        def tracked(solve, engine):
            # One line per batch once yt-dlp has taken or rejected what the runtime printed: malformed output, an error of the solver or a
            # result that does not pass the checks of yt-dlp is rejected. yt-dlp takes the results one by one, so a batch may be taken in
            # part: the address it builds then carries results of the runtime too. A batch of V8 not taken whole sends the rest of the
            # command to QuickJS.
            def bulk(self, requests):
                global host_scripts
                self._host_ms, self._host_ran, self._host_failed, every, some = 0, False, False, True, False
                try:
                    for response in solve(self, requests):
                        taken = accepted(response)
                        every, some = every and taken, some or taken
                        yield response
                except BaseException:
                    every = False
                    raise
                finally:
                    if self._host_ran:
                        result = ('ok' if every and not self._host_failed else 'partial' if some
                                  else 'failed' if self._host_failed else 'rejected')
                        report_solved(engine, self._host_ms, result)
                        if engine == 'V8' and result != 'ok':
                            host_scripts = False
            return bulk

        def forget_solutions():
            # The signature functions that yt-dlp worked out stay in its cache for the next extractions, and so does the prepared player in
            # the versions that keep it: after an address that came of the results of V8 was refused, QuickJS works them out again.
            if '--cache-dir' not in fixed[:-1]:
                return
            cache = fixed[fixed.index('--cache-dir') + 1]
            for section in ('youtube-sigfuncs', 'challenge-solver'):
                shutil.rmtree(os.path.join(cache, section), ignore_errors=True)

        # Without the checks yt-dlp applies to a result, a wrong answer of V8 could not be told from a right one: then neither V8 nor the
        # timing of QuickJS is set up, and yt-dlp solves the challenges as it would without the host.
        try:
            from yt_dlp.extractor.youtube.jsc._director import validate_response
            if not callable(validate_response):
                validate_response = None
        except Exception:
            validate_response = None

        def accepted(response):
            try:
                return (response.error is None and response.response is not None
                        and validate_response(response.response, response.request) is True)
            except Exception:
                return False

        # The interface of the challenge providers can change with a version of yt-dlp: whatever does not fit leaves the challenges to QuickJS.
        try:
            if validate_response is None:
                raise ImportError('validate_response')
            import threading
            from yt_dlp.extractor.youtube.jsc.provider import (
                JsChallengeProviderError, JsChallengeProviderRejectedRequest, register_preference, register_provider)
            from yt_dlp.extractor.youtube.jsc._builtin.ejs import EJSBaseJCP

            # One question to the host at a time, so that each answer finds its program.
            exchange = threading.Lock()
            solve_in_v8 = tracked(EJSBaseJCP._real_bulk_solve, 'V8')

            class HostV8JCP(EJSBaseJCP):
                PROVIDER_NAME = 'v8'
                JS_RUNTIME_NAME = 'V8'

                def is_available(self):
                    return host_scripts and getattr(self, '_available', True) is not False

                def _real_bulk_solve(self, requests):
                    # An error of another kind would be reported as an error of the extraction.
                    try:
                        yield from solve_in_v8(self, requests)
                    except (JsChallengeProviderError, JsChallengeProviderRejectedRequest):
                        raise
                    except Exception as error:
                        raise JsChallengeProviderError('%s: %s' % (type(error).__name__, error), expected=True) from error

                @timed
                def _run_js_runtime(self, stdin, /):
                    with exchange:
                        channel.write('J\t' + json.dumps(stdin) + '\n')
                        channel.flush()
                        answer = json.loads(sys.stdin.readline() or 'null') or {}
                    output = answer.get('output')
                    if not isinstance(output, str):
                        raise JsChallengeProviderError('V8: %s' % answer.get('error'), expected=True)
                    return output

            register_provider(HostV8JCP)
            register_preference(HostV8JCP)(lambda provider, requests: 2000)
        except Exception:
            pass

        try:
            if validate_response is None:
                raise ImportError('validate_response')
            from yt_dlp.extractor.youtube.jsc._builtin.quickjs import QuickJSJCP
            QuickJSJCP._run_js_runtime = timed(QuickJSJCP._run_js_runtime)
            QuickJSJCP._real_bulk_solve = tracked(QuickJSJCP._real_bulk_solve, 'QuickJS')
        except Exception:
            pass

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
            if 'args' not in command:
                continue
            host_scripts = command.get('scripts') is True
            if command.get('afresh') is True:
                forget_solutions()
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
            ["PM_ROUTES"] = ConnectionRoutes.Json,
        };
}
