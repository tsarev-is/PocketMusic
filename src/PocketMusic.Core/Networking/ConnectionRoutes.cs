using System.Text.Json;
using System.Text.Json.Serialization;

namespace PocketMusic.Core.Networking;

/// <summary>
/// The services whose hosts have a route; the diagnostics count the connections by them.
/// </summary>
internal enum RouteFamily
{
    Google,
    SoundCloud,
}

/// <summary>
/// One rule of the table: where a connection to its hosts goes and which name it shows in TLS. The real name of the host travels in the
/// <c>Host</c> header, inside the encryption.
/// </summary>
/// <param name="Family">
/// The service the hosts belong to.
/// </param>
/// <param name="Hosts">
/// Exact names, or <c>*.example.com</c> for every name under a domain.
/// </param>
/// <param name="Cover">
/// The cover name: a host of the same owner, shown in TLS.
/// </param>
/// <param name="AtCover">
/// Whether the connection goes to the address of the cover name instead of the address of the host itself.
/// </param>
internal sealed record ConnectionRoute(RouteFamily Family, string[] Hosts, string Cover, bool AtCover)
{
    /// <summary>
    /// The host whose address the connection goes to.
    /// </summary>
    /// <param name="host">
    /// The real host of the request.
    /// </param>
    /// <returns>
    /// The name to look up in the system DNS.
    /// </returns>
    public string AddressOf(string host) => AtCover ? Cover : host;

    /// <summary>
    /// Whether the rule is for a host.
    /// </summary>
    /// <param name="host">
    /// The name without a trailing dot.
    /// </param>
    /// <returns>
    /// <see langword="true" /> for an exact name of the rule or a name under one of its domains.
    /// </returns>
    public bool Matches(string host) => Hosts.Any(name => name.StartsWith("*.", StringComparison.Ordinal)
        ? host.Length >= name.Length && host.EndsWith(name[1..], StringComparison.OrdinalIgnoreCase)
        : host.Equals(name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The one table of connection routes: the clients of the app read it here, yt-dlp and the player get it as <see cref="Json" />. A host
/// outside the table is connected to in the ordinary way.
/// </summary>
internal static class ConnectionRoutes
{
    private static readonly ConnectionRoute[] Table =
    [
        // Any front end of Google serves these sites by the Host header.
        new(RouteFamily.Google, ["youtube.com", "*.youtube.com", "*.ytimg.com", "*.ggpht.com", "youtubei.googleapis.com"], "www.google.com", AtCover: true),
        // A media node serves only its own files, so the connection goes to its own address.
        new(RouteFamily.Google, ["*.googlevideo.com"], "www.google.com", AtCover: false),
        new(RouteFamily.SoundCloud, ["soundcloud.com", "*.soundcloud.com"], "a-v2.sndcdn.com", AtCover: true),
    ];

    /// <summary>
    /// The table for the stacks outside .NET.
    /// </summary>
    public static string Json { get; } = JsonSerializer.Serialize(Table, ConnectionRoutesJson.Default.ConnectionRouteArray);

    /// <summary>
    /// The rule of a host.
    /// </summary>
    /// <param name="host">
    /// The host of a request; case and a trailing dot do not matter.
    /// </param>
    /// <returns>
    /// The rule, or <see langword="null" /> for a host outside the table, which every IP address is.
    /// </returns>
    public static ConnectionRoute? Find(string host)
    {
        var name = host.EndsWith('.') ? host[..^1] : host;
        return Array.Find(Table, route => route.Matches(name));
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ConnectionRoute[]))]
internal sealed partial class ConnectionRoutesJson : JsonSerializerContext;
