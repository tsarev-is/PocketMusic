using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;

namespace PocketMusic.Core.Sync;

/// <summary>
/// What a phone needs to find a computer for the first time and to be let in once. The picture carries everything; the text that is typed by
/// hand has one address and no fingerprint, so there the proof of the secret has to vouch for the certificate.
/// </summary>
internal sealed record SyncCode(IReadOnlyList<IPAddress> Addresses, int Port, byte[] Secret, byte[]? Fingerprint)
{
    public const int SecretBytes = 8;
    private const int FingerprintBytes = 32;
    private const string Prefix = "PMSYNC1-";

    // Without the letters that look like a digit or like another letter.
    private const string Letters = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>
    /// The text of the picture. It has only letters a picture code stores compactly.
    /// </summary>
    /// <returns>
    /// The text.
    /// </returns>
    public string ToPicture()
    {
        byte[] bytes = [(byte)Addresses.Count, .. Addresses.SelectMany(a => a.GetAddressBytes()), .. PortBytes(), .. Secret, .. Fingerprint!];
        return Prefix + Encode([.. bytes, Check(bytes)]);
    }

    /// <summary>
    /// The text to be typed by hand.
    /// </summary>
    /// <param name="address">
    /// The address of the computer the phone will use.
    /// </param>
    /// <returns>
    /// Six groups of four letters.
    /// </returns>
    public string ToTyped(IPAddress address)
    {
        byte[] bytes = [.. address.GetAddressBytes(), .. PortBytes(), .. Secret];
        return string.Join('-', Encode([.. bytes, Check(bytes)]).Chunk(4).Select(group => new string(group)));
    }

    /// <summary>
    /// Reads either text.
    /// </summary>
    /// <param name="text">
    /// What was scanned or typed.
    /// </param>
    /// <returns>
    /// The code, or <c>null</c> when it is none of this app.
    /// </returns>
    public static SyncCode? Parse(string? text)
    {
        text = text?.Trim().ToUpperInvariant();
        if (text is null or { Length: > 400 })
            return null;
        var picture = text.StartsWith(Prefix, StringComparison.Ordinal);
        if (Decode(picture ? text[Prefix.Length..] : text) is not { } bytes || bytes.Length < 2 || Check(bytes.AsSpan(..^1)) != bytes[^1])
            return null;
        var rest = bytes.AsSpan(..^1);
        var count = 1;
        if (picture)
        {
            count = rest[0];
            rest = rest[1..];
        }

        if (count is < 1 or > 4 || rest.Length != count * 4 + 2 + SecretBytes + (picture ? FingerprintBytes : 0))
            return null;
        var addresses = new List<IPAddress>();
        for (var i = 0; i < count; i++)
            addresses.Add(new(rest.Slice(i * 4, 4)));
        rest = rest[(count * 4)..];
        var port = BinaryPrimitives.ReadUInt16BigEndian(rest);
        return port == 0 || !addresses.TrueForAll(LanSockets.IsLocal) ? null
            : new(addresses, port, rest.Slice(2, SecretBytes).ToArray(), picture ? rest[(2 + SecretBytes)..].ToArray() : null);
    }

    private byte[] PortBytes() => [(byte)(Port >> 8), (byte)Port];

    // Tells a typing error from a refused code.
    private static byte Check(ReadOnlySpan<byte> bytes) => SHA256.HashData(bytes)[0];

    private static string Encode(byte[] bytes)
    {
        var text = new char[(bytes.Length * 8 + 4) / 5];
        for (var i = 0; i < text.Length; i++)
        {
            var bit = i * 5;
            var pair = bytes[bit / 8] << 8 | (bit / 8 + 1 < bytes.Length ? bytes[bit / 8 + 1] : 0);
            text[i] = Letters[pair >> (11 - bit % 8) & 31];
        }

        return new(text);
    }

    private static byte[]? Decode(string text)
    {
        var values = new List<int>();
        foreach (var letter in text)
        {
            if (letter is '-' or ' ')
                continue;
            var value = Letters.IndexOf(letter switch { 'O' => '0', 'I' or 'L' => '1', _ => letter }, StringComparison.Ordinal);
            if (value < 0)
                return null;
            values.Add(value);
        }

        var bytes = new byte[values.Count * 5 / 8];
        for (var i = 0; i < values.Count; i++)
        {
            for (var bit = 0; bit < 5; bit++)
            {
                var at = i * 5 + bit;
                if ((values[i] >> (4 - bit) & 1) != 0 && at / 8 < bytes.Length)
                    bytes[at / 8] |= (byte)(0x80 >> at % 8);
            }
        }

        return bytes;
    }
}
