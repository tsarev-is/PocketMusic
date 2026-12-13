using System.Security.Cryptography;

namespace PocketMusic.Core.DataSafety.Crypto;

/// <summary>
/// AES-256-GCM as the backup format uses it: a 12-byte nonce, a 16-byte tag appended to the ciphertext.
/// </summary>
public interface IAeadCipher
{
    /// <summary>
    /// Encrypts and authenticates.
    /// </summary>
    /// <param name="key">
    /// 32-byte key.
    /// </param>
    /// <param name="nonce">
    /// 12-byte nonce, never used twice with one key.
    /// </param>
    /// <param name="plaintext">
    /// The data.
    /// </param>
    /// <param name="associatedData">
    /// Data that is authenticated but not encrypted.
    /// </param>
    /// <returns>
    /// The ciphertext followed by the 16-byte tag.
    /// </returns>
    byte[] Seal(byte[] key, byte[] nonce, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData);

    /// <summary>
    /// Checks the tag and decrypts.
    /// </summary>
    /// <param name="key">
    /// 32-byte key.
    /// </param>
    /// <param name="nonce">
    /// The nonce used to seal.
    /// </param>
    /// <param name="sealedData">
    /// The ciphertext followed by the tag.
    /// </param>
    /// <param name="associatedData">
    /// The associated data used to seal.
    /// </param>
    /// <returns>
    /// The data, or <see langword="null"/> when the key, the data or the associated data is wrong.
    /// </returns>
    byte[]? Open(byte[] key, byte[] nonce, ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> associatedData);
}

/// <summary>
/// <see cref="IAeadCipher"/> over <see cref="AesGcm"/>.
/// </summary>
public sealed class BclAeadCipher : IAeadCipher
{
    /// <summary>
    /// Length of the tag.
    /// </summary>
    public const int TagSize = 16;

    /// <summary>
    /// Length of the nonce.
    /// </summary>
    public const int NonceSize = 12;

    /// <inheritdoc />
    public byte[] Seal(byte[] key, byte[] nonce, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        var result = new byte[plaintext.Length + TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plaintext, result.AsSpan(0, plaintext.Length), result.AsSpan(plaintext.Length), associatedData);
        return result;
    }

    /// <inheritdoc />
    public byte[]? Open(byte[] key, byte[] nonce, ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> associatedData)
    {
        if (sealedData.Length < TagSize)
        {
            return null;
        }

        var plaintext = new byte[sealedData.Length - TagSize];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, sealedData[..^TagSize], sealedData[^TagSize..], plaintext, associatedData);
            return plaintext;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
