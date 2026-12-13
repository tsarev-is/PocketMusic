using Javax.Crypto;
using Javax.Crypto.Spec;
using PocketMusic.Core.DataSafety.Crypto;

namespace PocketMusic.Android.Storage;

/// <summary>
/// AES-256-GCM through <c>Javax.Crypto</c>, used when <c>System.Security.Cryptography.AesGcm</c> is not supported by the
/// runtime on the phone. Same format as <see cref="BclAeadCipher"/>: cipher text followed by the 16-byte tag.
/// </summary>
internal sealed class JavaxAeadCipher : IAeadCipher
{
    private const string Transformation = "AES/GCM/NoPadding";
    private const int TagBits = 128;

    /// <inheritdoc />
    public byte[] Seal(byte[] key, byte[] nonce, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        var cipher = Cipher.GetInstance(Transformation)!;
        cipher.Init(CipherMode.EncryptMode, new SecretKeySpec(key, "AES"), new GCMParameterSpec(TagBits, nonce));
        cipher.UpdateAAD(associatedData.ToArray());
        return cipher.DoFinal(plaintext.ToArray())!;
    }

    /// <inheritdoc />
    public byte[]? Open(byte[] key, byte[] nonce, ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> associatedData)
    {
        try
        {
            var cipher = Cipher.GetInstance(Transformation)!;
            cipher.Init(CipherMode.DecryptMode, new SecretKeySpec(key, "AES"), new GCMParameterSpec(TagBits, nonce));
            cipher.UpdateAAD(associatedData.ToArray());
            return cipher.DoFinal(sealedData.ToArray());
        }
        catch (AEADBadTagException)
        {
            return null;
        }
        catch (BadPaddingException)
        {
            return null;
        }
    }
}
