namespace PocketMusic.Core.Platform;

/// <summary>
/// Wraps the backup data key with a key that never leaves this phone (Android Keystore).
/// </summary>
public interface IDeviceKeyWrapper
{
    /// <summary>
    /// Whether the phone's key exists and can be used.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Encrypts <paramref name="key"/> with the phone's key; creates the phone's key when it is missing.
    /// </summary>
    /// <param name="key">
    /// The data key.
    /// </param>
    /// <returns>
    /// The wrapped key (nonce, ciphertext and tag).
    /// </returns>
    byte[] Wrap(byte[] key);

    /// <summary>
    /// Decrypts a key wrapped by <see cref="Wrap"/>.
    /// </summary>
    /// <param name="wrapped">
    /// The wrapped key.
    /// </param>
    /// <returns>
    /// The data key, or <see langword="null"/> when the phone's key is gone or does not fit.
    /// </returns>
    byte[]? Unwrap(byte[] wrapped);

    /// <summary>
    /// Deletes the phone's key: what it wrapped is lost. The next <see cref="Wrap"/> makes another one.
    /// </summary>
    void Delete();
}
