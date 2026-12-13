using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Storage;

/// <summary>
/// Encrypts with an AES-256-GCM key held by Android Keystore. Backup and source secrets use independent aliases.
/// Neither key requires user authentication, so background work can run with the screen locked.
/// </summary>
internal sealed class AndroidDeviceKeyWrapper : IDeviceKeyWrapper
{
    private const string Provider = "AndroidKeyStore";
    private const string BackupAlias = "pm_backup_kek_v1";
    private const string Transformation = "AES/GCM/NoPadding";
    private const int TagBits = 128;
    private const int IvSize = 12;
    private readonly string _alias;

    public AndroidDeviceKeyWrapper() : this(BackupAlias) { }

    internal AndroidDeviceKeyWrapper(string alias) => _alias = alias;

    /// <inheritdoc />
    public bool IsAvailable
    {
        get
        {
            try
            {
                using var keyStore = OpenKeyStore();
                return keyStore.ContainsAlias(_alias);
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
        try
        {
            return Encrypt(key);
        }
        catch (KeyPermanentlyInvalidatedException) when (_alias != BackupAlias)
        {
            // A new sign-in must be able to replace a permanently invalidated source key.
            Delete();
            return Encrypt(key);
        }
    }

    private byte[] Encrypt(byte[] key)
    {
        var secret = GetOrCreateKey();
        using var cipher = Cipher.GetInstance(Transformation)!;
        cipher.Init(CipherMode.EncryptMode, secret);
        var iv = cipher.GetIV()!;
        var wrapped = cipher.DoFinal(key)!;
        return [.. iv, .. wrapped];
    }

    /// <inheritdoc />
    public byte[]? Unwrap(byte[] wrapped)
    {
        if (wrapped.Length < IvSize + TagBits / 8)
        {
            return null;
        }

        try
        {
            using var keyStore = OpenKeyStore();
            if (keyStore.GetKey(_alias, null) is not IKey secret)
            {
                return null;
            }

            using var cipher = Cipher.GetInstance(Transformation)!;
            cipher.Init(CipherMode.DecryptMode, secret, new GCMParameterSpec(TagBits, wrapped, 0, IvSize));
            return cipher.DoFinal(wrapped, IvSize, wrapped.Length - IvSize);
        }
        catch (Exception exception) when (exception is KeyPermanentlyInvalidatedException or UnrecoverableKeyException or BadPaddingException
            || _alias == BackupAlias && exception is (GeneralSecurityException or Java.IO.IOException))
        {
            // A missing key or rejected authentication tag requires new credentials.
            return null;
        }
        catch (Exception exception) when (exception is GeneralSecurityException or Java.IO.IOException)
        {
            // Preserve transient failures for mutations. Core read paths can present a sign-in prompt.
            throw new System.Security.Cryptography.CryptographicException("Android Keystore is unavailable.", exception);
        }
    }

    /// <inheritdoc />
    public void Delete()
    {
        using var keyStore = OpenKeyStore();
        if (keyStore.ContainsAlias(_alias))
        {
            keyStore.DeleteEntry(_alias);
        }
    }

    private static KeyStore OpenKeyStore()
    {
        var keyStore = KeyStore.GetInstance(Provider)!;
        keyStore.Load(null);
        return keyStore;
    }

    private IKey GetOrCreateKey()
    {
        using var keyStore = OpenKeyStore();
        if (keyStore.ContainsAlias(_alias) && keyStore.GetKey(_alias, null) is IKey existing)
        {
            return existing;
        }

        var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, Provider)!;
        var spec = new KeyGenParameterSpec.Builder(_alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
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
