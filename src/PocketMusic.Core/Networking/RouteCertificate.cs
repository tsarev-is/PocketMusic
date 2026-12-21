using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace PocketMusic.Core.Networking;

/// <summary>
/// The check of the certificate of a server reached by a route.
/// </summary>
internal static class RouteCertificate
{
    /// <summary>
    /// Whether the certificate is good: its chain has no fault, and it was issued for the real host or for the cover name.
    /// </summary>
    /// <param name="certificate">
    /// The certificate of the server.
    /// </param>
    /// <param name="errors">
    /// What the usual check found; it compared the name with the cover name only.
    /// </param>
    /// <param name="host">
    /// The real host of the request.
    /// </param>
    /// <param name="cover">
    /// The cover name of the rule.
    /// </param>
    /// <returns>
    /// <see langword="false" /> ends the connection before anything of the request is sent.
    /// </returns>
    public static bool IsTrusted(X509Certificate? certificate, SslPolicyErrors errors, string host, string cover) =>
        (errors & ~SslPolicyErrors.RemoteCertificateNameMismatch) == SslPolicyErrors.None &&
        certificate is X509Certificate2 issued &&
        (issued.MatchesHostname(host, allowCommonName: false) || issued.MatchesHostname(cover, allowCommonName: false));
}
