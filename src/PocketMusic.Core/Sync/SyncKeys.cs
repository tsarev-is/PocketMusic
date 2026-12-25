using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Sync;

/// <summary>
/// A device this one was paired with.
/// </summary>
internal sealed record SyncPeer(string Id, string Name, string Key)
{
    /// <summary>
    /// Where it listens, when it is the one that does.
    /// </summary>
    public string[] Addresses { get; init; } = [];

    /// <summary>
    /// The key of a new pairing the other device has not confirmed yet. Until it does, the former one works as well.
    /// </summary>
    public string? NextKey { get; init; }

    public int Port { get; init; }

    public string? Fingerprint { get; init; }
}

/// <summary>
/// What the sync keeps secret: who this device is, its certificate and the keys of the paired devices.
/// </summary>
internal sealed record SyncSecrets(string Id, string? Certificate, IReadOnlyList<SyncPeer> Peers);

/// <summary>
/// Keeps the keys of the sync in the secret store of the app. A restored library does not change them.
/// </summary>
internal sealed class SyncKeys(ISecretStore secrets, IAppDirectories directories) : IDisposable
{
    private readonly Lock _gate = new();
    private SyncSecrets? _known;
    private X509Certificate2? _certificate;

    // Only the name of the entry in the store.
    private string Reference => Path.Combine(directories.KeysDirectory, "sync.ref");

    /// <summary>
    /// Reads the keys; the first time a new identity is made.
    /// </summary>
    /// <returns>
    /// The keys.
    /// </returns>
    public SyncSecrets Load()
    {
        lock (_gate)
        {
            if (_known is not null)
                return _known;
            if (secrets.IsUnavailable)
                throw new SyncException(SyncFailure.NoSecrets);
            var text = File.Exists(Reference) ? secrets.Read(File.ReadAllText(Reference)) : null;
            // The store may have been locked between the two questions: a new identity would lose the pairs.
            if (text is null && secrets.IsUnavailable)
                throw new SyncException(SyncFailure.NoSecrets);
            return _known = text is null ? new(Random(16), null, []) : JsonSerializer.Deserialize(text, SyncJson.Default.SyncSecrets)!;
        }
    }

    /// <summary>
    /// Whether a device is paired. An app that never made a pair does not open the store for it.
    /// </summary>
    public bool HasPeers => Has(_ => true);

    /// <summary>
    /// Whether one of them is a computer that listens.
    /// </summary>
    public bool HasComputer => Has(peer => peer.Fingerprint is not null);

    private bool Has(Func<SyncPeer, bool> which)
    {
        try
        {
            return File.Exists(Reference) && Load().Peers.Any(which);
        }
        catch (SyncException)
        {
            return false;
        }
    }

    /// <summary>
    /// The keys of the paired devices, also those that are not confirmed yet: the other side may have the new one already.
    /// </summary>
    /// <returns>
    /// The keys.
    /// </returns>
    public IEnumerable<string> Shared() => Load().Peers.SelectMany(p => p.NextKey is { } next ? new[] { p.Key, next } : [p.Key]);

    public void Save(SyncPeer peer) => Change(known => known with { Peers = [.. known.Peers.Where(p => p.Id != peer.Id), peer] });

    /// <summary>
    /// Changes a paired device. One that was forgotten meanwhile does not come back.
    /// </summary>
    /// <param name="id">
    /// The ID of the device.
    /// </param>
    /// <param name="change">
    /// Makes the new entry out of the present one.
    /// </param>
    public void Update(string id, Func<SyncPeer, SyncPeer> change) => Change(known => known.Peers.Any(p => p.Id == id)
        ? known with { Peers = [.. known.Peers.Select(p => p.Id == id ? change(p) : p)] }
        : throw new SyncException(SyncFailure.NotPaired));

    /// <summary>
    /// Tells whether a device is still paired.
    /// </summary>
    /// <param name="peer">
    /// The device with the key it proved.
    /// </param>
    /// <returns>
    /// Whether that key is still good.
    /// </returns>
    public bool Knows(SyncPeer peer) => Load().Peers.Any(p => p.Id == peer.Id && p.Key == peer.Key);

    public void Forget(string id) => Change(known => known with { Peers = [.. known.Peers.Where(p => p.Id != id)] });

    private void Change(Func<SyncSecrets, SyncSecrets> change)
    {
        lock (_gate)
        {
            var next = change(Load());
            try
            {
                var former = File.Exists(Reference) ? File.ReadAllText(Reference) : null;
                var saved = secrets.Save(JsonSerializer.Serialize(next, SyncJson.Default.SyncSecrets));
                Directory.CreateDirectory(directories.KeysDirectory);
                var temporary = Reference + ".new";
                File.WriteAllText(temporary, saved);
                File.Move(temporary, Reference, overwrite: true);
                if (former is not null)
                    secrets.Remove(former);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
            {
                throw new SyncException(SyncFailure.NoSecrets, exception);
            }

            _known = next;
        }
    }

    /// <summary>
    /// The certificate of this device, made by itself and signed by nobody: the other side knows it by its fingerprint.
    /// </summary>
    /// <returns>
    /// The certificate with its key.
    /// </returns>
    public X509Certificate2 Certificate()
    {
        lock (_gate)
        {
            if (_certificate is not null)
                return _certificate;
            if (Load().Certificate is not { } stored)
            {
                using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                using var made = new CertificateRequest("CN=Pocket Music", key, HashAlgorithmName.SHA256)
                    .CreateSelfSigned(new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2099, 1, 1, 0, 0, 0, TimeSpan.Zero));
                stored = Convert.ToBase64String(made.Export(X509ContentType.Pkcs12));
                Change(known => known with { Certificate = stored });
            }

            return _certificate = X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(stored), null);
        }
    }

    public static string Fingerprint(X509Certificate certificate) => Convert.ToHexStringLower(SHA256.HashData(certificate.GetRawCertData()));

    public static string Random(int bytes) => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(bytes));

    /// <summary>
    /// Proves the knowledge of a key without telling it. The proof is good for this connection, this certificate and this side only.
    /// </summary>
    /// <param name="key">
    /// The key.
    /// </param>
    /// <param name="host">
    /// Whether the side that listens proves it.
    /// </param>
    /// <param name="hello">
    /// The greeting of the guest.
    /// </param>
    /// <param name="hostId">
    /// The ID of the host.
    /// </param>
    /// <param name="hostNonce">
    /// The random number of the host.
    /// </param>
    /// <param name="fingerprint">
    /// The fingerprint of the certificate of the connection, as the side itself sees it.
    /// </param>
    /// <returns>
    /// The proof.
    /// </returns>
    public static string Prove(byte[] key, bool host, SyncHello hello, string hostId, string hostNonce, string fingerprint) => Convert.ToHexStringLower(HMACSHA256.HashData(key,
        Encoding.UTF8.GetBytes(string.Join('\n', "pocket music sync", hello.Version, host ? "host" : "guest", hello.Pairing ? "pair" : "known", hello.Id, hello.Nonce,
            hostId, hostNonce, fingerprint))));

    public static bool Same(string? a, string? b) => a is not null && b is not null
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    /// <summary>
    /// Makes a connection secret as the side that listens.
    /// </summary>
    /// <param name="stream">
    /// The connection.
    /// </param>
    /// <param name="certificate">
    /// The certificate of this device.
    /// </param>
    /// <param name="token">
    /// Stops the attempt.
    /// </param>
    /// <returns>
    /// The secret stream.
    /// </returns>
    public static async Task<Stream> SecureHostAsync(Stream stream, X509Certificate2 certificate, CancellationToken token)
    {
        var secure = new SslStream(stream);
        await SecureAsync(secure, () => secure.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token)).ConfigureAwait(false);
        return secure;
    }

    /// <summary>
    /// Makes a connection secret as the side that connects.
    /// </summary>
    /// <param name="stream">
    /// The connection.
    /// </param>
    /// <param name="expected">
    /// The fingerprint the other side must have, or <c>null</c> when the proof of the secret has to vouch for it.
    /// </param>
    /// <param name="token">
    /// Stops the attempt.
    /// </param>
    /// <returns>
    /// The secret stream and the fingerprint of the other side.
    /// </returns>
    public static async Task<(Stream Stream, string Fingerprint)> SecureGuestAsync(Stream stream, string? expected, CancellationToken token)
    {
        var found = "";
        var refused = false;
        var secure = new SslStream(stream);
        try
        {
            await SecureAsync(secure, () => secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "pocketmusic",
                // No authority is asked: the certificate is the one from the code, or it is none.
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    found = certificate is null ? "" : Fingerprint(certificate);
                    refused = found.Length == 0 || expected is not null && !Same(found, expected);
                    return !refused;
                },
            }, token)).ConfigureAwait(false);
        }
        catch (SyncException) when (refused)
        {
            throw new SyncException(SyncFailure.NotPaired);
        }

        return (secure, found);
    }

    private static async Task SecureAsync(SslStream secure, Func<Task> authenticate)
    {
        try
        {
            await authenticate().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is AuthenticationException or IOException)
        {
            await secure.DisposeAsync().ConfigureAwait(false);
            throw new SyncException(SyncFailure.Lost, exception);
        }
        catch
        {
            await secure.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public void Dispose() => _certificate?.Dispose();
}
