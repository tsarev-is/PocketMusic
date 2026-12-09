using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PocketMusic.Core.DataSafety.Crypto;

/// <summary>
/// The password is wrong (or the wrapped key was damaged).
/// </summary>
public sealed class WrongPasswordException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    public WrongPasswordException()
        : base("Wrong password.")
    {
    }
}

/// <summary>
/// The data key wrapped by a key from the owner's password: salt, parameters, nonce and the wrapped key. It is
/// encrypted, so it is no secret by itself; it is stored on the phone and copied into the header of every private part.
/// </summary>
/// <param name="Kdf">
/// Parameters and salt of the key derivation.
/// </param>
/// <param name="Nonce">
/// Nonce of the wrapping.
/// </param>
/// <param name="Wrapped">
/// The data key encrypted with AES-256-GCM, the tag at the end.
/// </param>
public sealed record PasswordWrapBlock(KdfParameters Kdf, byte[] Nonce, byte[] Wrapped)
{
    /// <summary>
    /// The block as UTF-8 JSON.
    /// </summary>
    /// <returns>
    /// The bytes written to the file and the header.
    /// </returns>
    public byte[] ToBytes()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", 1);
            writer.WriteString("kdf", Kdf.Algorithm);
            writer.WriteNumber("m", Kdf.MemoryKiB);
            writer.WriteNumber("t", Kdf.Iterations);
            writer.WriteNumber("p", Kdf.Parallelism);
            writer.WriteString("salt", Convert.ToBase64String(Kdf.Salt));
            writer.WriteString("nonce", Convert.ToBase64String(Nonce));
            writer.WriteString("wrapped", Convert.ToBase64String(Wrapped));
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    /// <summary>
    /// Reads a block written by <see cref="ToBytes"/>.
    /// </summary>
    /// <param name="bytes">
    /// The bytes.
    /// </param>
    /// <returns>
    /// The block.
    /// </returns>
    public static PasswordWrapBlock Parse(ReadOnlySpan<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes.ToArray());
        var root = document.RootElement;
        if (root.GetProperty("v").GetInt32() != 1)
        {
            throw new NotSupportedException("Unknown password block version.");
        }

        var kdf = new KdfParameters(
            root.GetProperty("kdf").GetString()!,
            root.GetProperty("m").GetInt32(),
            root.GetProperty("t").GetInt32(),
            root.GetProperty("p").GetInt32(),
            Convert.FromBase64String(root.GetProperty("salt").GetString()!));
        return new PasswordWrapBlock(
            kdf,
            Convert.FromBase64String(root.GetProperty("nonce").GetString()!),
            Convert.FromBase64String(root.GetProperty("wrapped").GetString()!));
    }
}

/// <summary>
/// Wraps and unwraps the data key with a key derived from the owner's password. The password is turned into UTF-8 bytes
/// (Unicode NFC, so one typed text gives one key on every keyboard) and the bytes are wiped after the key is derived.
/// </summary>
public static class PasswordWrap
{
    private static readonly byte[] Context = Encoding.ASCII.GetBytes("PocketMusic data key v1");

    /// <summary>
    /// Wraps the data key.
    /// </summary>
    /// <param name="dataKey">
    /// The 32-byte data key.
    /// </param>
    /// <param name="password">
    /// The owner's password.
    /// </param>
    /// <param name="cipher">
    /// AES-256-GCM.
    /// </param>
    /// <param name="kdf">
    /// Parameters to use; new ones (fresh salt) by default.
    /// </param>
    /// <returns>
    /// The block to store.
    /// </returns>
    public static PasswordWrapBlock Create(byte[] dataKey, string password, IAeadCipher cipher, KdfParameters? kdf = null)
    {
        kdf ??= Kdf.NewDefault();
        var nonce = RandomNumberGenerator.GetBytes(BclAeadCipher.NonceSize);
        var key = DeriveKey(password, kdf);
        try
        {
            return new PasswordWrapBlock(kdf, nonce, cipher.Seal(key, nonce, dataKey, Context));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// Unwraps the data key.
    /// </summary>
    /// <param name="block">
    /// The block.
    /// </param>
    /// <param name="password">
    /// The password typed by the owner.
    /// </param>
    /// <param name="cipher">
    /// AES-256-GCM.
    /// </param>
    /// <returns>
    /// The 32-byte data key.
    /// </returns>
    /// <exception cref="WrongPasswordException">
    /// The tag does not match: the password is wrong.
    /// </exception>
    public static byte[] Unwrap(PasswordWrapBlock block, string password, IAeadCipher cipher)
    {
        Kdf.Validate(block.Kdf);
        if (block.Nonce.Length != BclAeadCipher.NonceSize || block.Wrapped.Length != Kdf.KeySize + BclAeadCipher.TagSize)
        {
            throw new Backup.BackupCorruptException("The password block of the backup has the wrong sizes.");
        }

        var key = DeriveKey(password, block.Kdf);
        try
        {
            return cipher.Open(key, block.Nonce, block.Wrapped, Context) ?? throw new WrongPasswordException();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] DeriveKey(string password, KdfParameters kdf)
    {
        var bytes = Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormC));
        try
        {
            return Kdf.DeriveKey(bytes, kdf);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
