namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// The addresses the operations of «Интернет-радио» may reach right now: the servers of Radio Browser from its DNS list, the logos of the
/// stations a search showed, and the server of the station the owner chose. Nothing else is reachable for them, whatever the address.
/// </summary>
public sealed class RadioAllowlist
{
    /// <summary>
    /// The domain of the servers of the catalog.
    /// </summary>
    public const string CatalogDomain = ".api.radio-browser.info";

    private const int MaxLogos = 2000;

    private readonly Lock _gate = new();
    private readonly HashSet<string> _servers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _logos = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _streams = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Replaces the servers of the catalog with those of the DNS list; a name outside the domain of the catalog is ignored.
    /// </summary>
    /// <param name="hosts">
    /// The names of the servers.
    /// </param>
    public void SetServers(IEnumerable<string> hosts)
    {
        lock (_gate)
        {
            _servers.Clear();
            foreach (var host in hosts)
            {
                if (IsCatalogName(host))
                    _servers.Add(host.TrimEnd('.'));
            }
        }
    }

    /// <summary>
    /// Tells whether a name belongs to the domain of the catalog.
    /// </summary>
    /// <param name="host">
    /// The name.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a name like <c>de1.api.radio-browser.info</c>.
    /// </returns>
    public static bool IsCatalogName(string host)
    {
        var name = host.TrimEnd('.');
        return name.EndsWith(CatalogDomain, StringComparison.OrdinalIgnoreCase) && name.Length > CatalogDomain.Length &&
            name[..^CatalogDomain.Length].All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
    }

    /// <summary>
    /// Allows the logos of the shown stations, over HTTPS only.
    /// </summary>
    /// <param name="urls">
    /// The addresses the catalog gave.
    /// </param>
    public void AllowLogos(IEnumerable<string?> urls)
    {
        lock (_gate)
        {
            foreach (var url in urls)
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsSecure(uri) || IsCatalogAddress(uri))
                    continue;
                if (_logos.Count >= MaxLogos)
                    _logos.Clear();
                _logos.Add(uri.AbsoluteUri);
            }
        }
    }

    /// <summary>
    /// Allows the server of a chosen station until the returned scope is disposed: while the station plays, or while its link is checked.
    /// </summary>
    /// <param name="streamUrl">
    /// The address of the stream.
    /// </param>
    /// <returns>
    /// The scope; disposing it forbids the server again.
    /// </returns>
    public IDisposable AllowStream(string streamUrl)
    {
        if (StreamKey(streamUrl) is not { } key)
            return new Scope(null, this);
        lock (_gate)
            _streams[key] = _streams.GetValueOrDefault(key) + 1;
        return new Scope(key, this);
    }

    internal bool IsServer(Uri uri)
    {
        lock (_gate)
            return _servers.Contains(uri.IdnHost);
    }

    internal bool IsLogo(Uri uri)
    {
        if (!IsSecure(uri) || IsCatalogAddress(uri))
            return false;
        lock (_gate)
            return _logos.Contains(uri.AbsoluteUri);
    }

    /// <summary>
    /// Tells whether an address is on the server of a chosen station. A redirect the server of a chosen station gives is part of its
    /// answer, so it may lead elsewhere while that station is chosen.
    /// </summary>
    /// <param name="uri">
    /// The address.
    /// </param>
    /// <param name="redirect">
    /// Whether the address came from a redirect.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the request may go.
    /// </returns>
    public bool IsStream(Uri uri, bool redirect)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || IsCatalogAddress(uri))
            return false;
        lock (_gate)
            return redirect ? _streams.Count > 0 : StreamKey(uri.AbsoluteUri) is { } key && _streams.ContainsKey(key);
    }

    private void Release(string key)
    {
        lock (_gate)
        {
            if (!_streams.TryGetValue(key, out var count))
                return;
            if (count <= 1)
                _streams.Remove(key);
            else
                _streams[key] = count - 1;
        }
    }

    /// <summary>
    /// Tells whether an address is on a server of Radio Browser. Its addresses that count clicks and votes (<c>/json/url/...</c>,
    /// <c>/m3u/url/...</c>, <c>/json/vote/...</c>) would tell the catalog which station plays, so no logo and no stream may lead there, whatever
    /// the catalog or a station gives.
    /// </summary>
    /// <param name="uri">
    /// The address.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a name in <c>radio-browser.info</c>.
    /// </returns>
    public static bool IsCatalogAddress(Uri uri)
    {
        if (!uri.IsAbsoluteUri)
            return false;
        var host = uri.IdnHost.TrimEnd('.');
        return host.Equals("radio-browser.info", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".radio-browser.info", StringComparison.OrdinalIgnoreCase);
    }

    // The station's server: its scheme, name and port; none on a server of the catalog.
    internal static string? StreamKey(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && uri.IdnHost.Length > 0 &&
        !IsCatalogAddress(uri)
            ? uri.Scheme + "://" + uri.IdnHost.ToLowerInvariant() + ":" + uri.Port
            : null;

    private static bool IsSecure(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    private sealed class Scope(string? key, RadioAllowlist owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (key is not null && Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Release(key);
        }
    }
}
