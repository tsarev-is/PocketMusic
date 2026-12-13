using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Bcpg.OpenPgp;

namespace PocketMusic.Core.Extractor;

/// <summary>
/// Checks a yt-dlp release: first the OpenPGP detached signature of <c>SHA2-256SUMS</c> with the pinned key, then the SHA-256
/// of the zipapp against its line in the list. The key is accepted only if its primary key has the pinned fingerprint.
/// </summary>
internal static class ReleaseVerifier
{
    /// <summary>
    /// Fingerprint of the yt-dlp signing key (Simon Sawicki, yt-dlp signing key, RSA 4096, 2023-02-26).
    /// </summary>
    public const string PinnedFingerprint = "AC0CBBE6848D6A873464AF4E57CF65933B5A7581";

    /// <summary>
    /// Verifies the release files.
    /// </summary>
    /// <param name="publicKey">
    /// The armored public key.
    /// </param>
    /// <param name="fingerprint">
    /// Expected fingerprint of the primary key.
    /// </param>
    /// <param name="sums">
    /// Contents of <c>SHA2-256SUMS</c>.
    /// </param>
    /// <param name="signature">
    /// Contents of <c>SHA2-256SUMS.sig</c>, or null when the release has none.
    /// </param>
    /// <param name="zipappPath">
    /// The downloaded zipapp.
    /// </param>
    /// <returns>
    /// <see cref="ReleaseCheck.Ok"/> or the reason of the refusal.
    /// </returns>
    public static ReleaseCheck Verify(byte[] publicKey, string fingerprint, byte[] sums, byte[]? signature, string zipappPath)
    {
        if (signature is null)
        {
            return ReleaseCheck.NoSignature;
        }

        if (!SignatureIsValid(publicKey, fingerprint, sums, signature))
        {
            return ReleaseCheck.BadSignature;
        }

        var expected = ExpectedHash(Encoding.UTF8.GetString(sums), "yt-dlp");
        if (expected is null)
        {
            return ReleaseCheck.NotListed;
        }

        using var file = File.OpenRead(zipappPath);
        var actual = Convert.ToHexStringLower(SHA256.HashData(file));
        return actual == expected ? ReleaseCheck.Ok : ReleaseCheck.HashMismatch;
    }

    /// <summary>
    /// Finds the hash of a file in a <c>sha256sum</c> listing.
    /// </summary>
    /// <param name="sums">
    /// The listing.
    /// </param>
    /// <param name="name">
    /// The file name.
    /// </param>
    /// <returns>
    /// The lower-case hash, or null.
    /// </returns>
    public static string? ExpectedHash(string sums, string name)
    {
        foreach (var line in sums.Split('\n'))
        {
            var parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1].Trim().TrimStart('*') == name)
            {
                return parts[0].ToLowerInvariant();
            }
        }

        return null;
    }

    private static bool SignatureIsValid(byte[] publicKey, string fingerprint, byte[] data, byte[] signature)
    {
        try
        {
            var keys = new PgpPublicKeyRingBundle(PgpUtilities.GetDecoderStream(new MemoryStream(publicKey)));
            var factory = new PgpObjectFactory(PgpUtilities.GetDecoderStream(new MemoryStream(signature)));
            var item = factory.NextPgpObject();
            if (item is PgpCompressedData compressed)
            {
                item = new PgpObjectFactory(compressed.GetDataStream()).NextPgpObject();
            }

            if (item is not PgpSignatureList { Count: > 0 } list)
            {
                return false;
            }

            var pgpSignature = list[0];
            var ring = keys.GetPublicKeyRing(pgpSignature.KeyId);
            var key = ring?.GetPublicKey(pgpSignature.KeyId);
            if (ring is null || key is null || !Convert.ToHexString(ring.GetPublicKey().GetFingerprint()).Equals(fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            pgpSignature.InitVerify(key);
            pgpSignature.Update(data);
            return pgpSignature.Verify();
        }
        catch (Exception exception) when (exception is PgpException or IOException or ArgumentException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }
}

/// <summary>
/// Result of <see cref="ReleaseVerifier.Verify"/>.
/// </summary>
internal enum ReleaseCheck
{
    /// <summary>
    /// Signature and hash are right.
    /// </summary>
    Ok,

    /// <summary>
    /// The release has no <c>SHA2-256SUMS.sig</c>.
    /// </summary>
    NoSignature,

    /// <summary>
    /// The signature is damaged or made by another key.
    /// </summary>
    BadSignature,

    /// <summary>
    /// The signed list has no line for the zipapp.
    /// </summary>
    NotListed,

    /// <summary>
    /// The zipapp differs from the signed list.
    /// </summary>
    HashMismatch,
}
