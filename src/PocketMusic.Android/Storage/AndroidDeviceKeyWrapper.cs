using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Storage;

/// <summary>
/// Wraps the data key of the private backup part with an AES-256-GCM key of the Android Keystore (<c>pm_backup_kek_v1</c>).
/// The key needs no user authentication and no unlocked device, so the nightly job can run with the screen locked. The key
/// never leaves the Keystore; <c>adb uninstall</c> removes it, and then the password gives the data key back.
/// </summary>
internal sealed class AndroidDeviceKeyWrapper : IDeviceKeyWrapper
{
    private const string Provider = "AndroidKeyStore";
    private const string Alias = "pm_backup_kek_v1";
    private const string Transformation = "AES/GCM/NoPadding";
    private const int TagBits = 128;
    private const int IvSize = 12;

    /// <inheritdoc />
    public bool IsAvailable
    {
        get
        {
            try
            {
                return OpenKeyStore().ContainsAlias(Alias);
            }
            catch (Exception exception) when (exception is KeyStoreException or Java.IO.IOException)
            {
                return false;
            }
        }
    }

    /// <inheritdoc />
    public byte[] Wrap(byte[] key)
    {
        var secret = GetOrCreateKey();
        var cipher = Cipher.GetInstance(Transformation)!;
        cipher.Init(CipherMode.EncryptMode, secret);
        var iv = cipher.GetIV()!;
        var wrapped = cipher.DoFinal(key)!;
        return [.. iv, .. wrapped];
    }

    /// <inheritdoc />
    public byte[]? Unwrap(byte[] wrapped)
    {
        if (wrapped.Length <= IvSize || !IsAvailable)
        {
            return null;
        }

        try
        {
            var keyStore = OpenKeyStore();
            if (keyStore.GetKey(Alias, null) is not IKey secret)
            {
                return null;
            }

            var cipher = Cipher.GetInstance(Transformation)!;
            cipher.Init(CipherMode.DecryptMode, secret, new GCMParameterSpec(TagBits, wrapped, 0, IvSize));
            return cipher.DoFinal(wrapped, IvSize, wrapped.Length - IvSize);
        }
        catch (Exception exception) when (exception is GeneralSecurityException or KeyStoreException or Java.IO.IOException or UnrecoverableKeyException)
        {
            // A key that was invalidated or does not match this wrap: the owner's password is needed.
            return null;
        }
    }

    /// <inheritdoc />
    public void Delete()
    {
        var keyStore = OpenKeyStore();
        if (keyStore.ContainsAlias(Alias))
        {
            keyStore.DeleteEntry(Alias);
        }
    }

    private static KeyStore OpenKeyStore()
    {
        var keyStore = KeyStore.GetInstance(Provider)!;
        keyStore.Load(null);
        return keyStore;
    }

    private static IKey GetOrCreateKey()
    {
        var keyStore = OpenKeyStore();
        if (keyStore.ContainsAlias(Alias) && keyStore.GetKey(Alias, null) is IKey existing)
        {
            return existing;
        }

        var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, Provider)!;
        var spec = new KeyGenParameterSpec.Builder(Alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)!
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)!
            .SetKeySize(256)!
            .SetUserAuthenticationRequired(false)!
            .SetUnlockedDeviceRequired(false)!
            .Build();
        generator.Init(spec);
        return generator.GenerateKey()!;
    }
}
