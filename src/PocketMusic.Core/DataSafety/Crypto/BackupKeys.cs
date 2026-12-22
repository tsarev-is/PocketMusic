using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Crypto;

/// <summary>
/// State of the key of the private backup part on this phone.
/// </summary>
public enum BackupKeyState
{
    /// <summary>
    /// The owner has not set a password yet: the private part is off.
    /// </summary>
    NotSet,

    /// <summary>
    /// The key is usable without a password.
    /// </summary>
    Ready,

    /// <summary>
    /// The phone's key is gone (the app was reinstalled or the system reset the key): the password is needed once.
    /// </summary>
    NeedPassword,

    /// <summary>
    /// The phone's key did not answer just now: the password is not needed, a later try can work.
    /// </summary>
    Unavailable,
}

/// <summary>
/// The data key (DEK) of the private backup part and its two wraps: by the phone's key (for the nightly snapshot) and by the
/// owner's password (for restoring on any phone). Both wraps live in one file, <c>keys/backup-keys.bin</c>, replaced in one
/// atomic rename, so a reader never sees the phone wrap of one key beside the password wrap of another.
/// Whether the private part is switched on is the phone's own state in <c>keys/backup-state.json</c>; no backup carries it.
/// </summary>
public sealed class BackupKeys
{
    private const string KeysFile = "backup-keys.bin";
    private const string PreviousSuffix = ".prev";
    private const string StateFile = "backup-state.json";

    private readonly IAppDirectories _directories;
    private readonly IDeviceKeyWrapper _device;
    private readonly IAeadCipher _cipher;
    private readonly ILogger<BackupKeys> _logger;
    private readonly Lock _lock = new();

    /// <summary>
    /// Creates the key store.
    /// </summary>
    /// <param name="directories">
    /// Where the key files live.
    /// </param>
    /// <param name="device">
    /// The phone's key.
    /// </param>
    /// <param name="cipher">
    /// AES-256-GCM.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public BackupKeys(IAppDirectories directories, IDeviceKeyWrapper device, IAeadCipher cipher, ILogger<BackupKeys> logger)
    {
        _directories = directories;
        _device = device;
        _cipher = cipher;
        _logger = logger;
    }

    /// <summary>
    /// The cipher the backup format uses.
    /// </summary>
    public IAeadCipher Cipher => _cipher;

    /// <summary>
    /// Parameters of a new password wrap; tests make them cheap.
    /// </summary>
    internal Func<KdfParameters> NewKdf { get; set; } = Kdf.NewDefault;

    /// <summary>
    /// Whether the owner has set a password.
    /// </summary>
    public bool HasPassword => File.Exists(PathOf(KeysFile));

    /// <summary>
    /// Whether the private part is written into snapshots.
    /// </summary>
    public bool PrivateEnabled
    {
        get
        {
            lock (_lock)
            {
                return HasPassword && ReadEnabled();
            }
        }
    }

    /// <summary>
    /// The state of the key.
    /// </summary>
    public BackupKeyState State
    {
        get
        {
            if (!HasPassword)
            {
                return BackupKeyState.NotSet;
            }

            var dek = TryGetDataKey(out var unavailable);
            if (dek is null)
            {
                return unavailable ? BackupKeyState.Unavailable : BackupKeyState.NeedPassword;
            }

            CryptographicOperations.ZeroMemory(dek);
            return BackupKeyState.Ready;
        }
    }

    /// <summary>
    /// The password wrap kept on this phone, copied into the header of every new private part.
    /// </summary>
    /// <returns>
    /// The block, or <see langword="null"/> when no password was set.
    /// </returns>
    public PasswordWrapBlock? GetPasswordBlock()
    {
        return ReadKeysFile() is { } file ? PasswordWrapBlock.Parse(file.Password) : null;
    }

    /// <summary>
    /// The data key and the password wrap of the same key state, read together.
    /// </summary>
    /// <returns>
    /// The key (the caller wipes it) and the block that wraps it; <see langword="null"/> when there is none or the phone's key
    /// is gone.
    /// </returns>
    public (byte[] Key, PasswordWrapBlock Block)? TryGetKeys() => TryGetKeys(out _);

    /// <summary>
    /// The same, and why there is no key.
    /// </summary>
    /// <param name="unavailable">
    /// Whether the phone's key only did not answer just now.
    /// </param>
    /// <returns>
    /// The key and the block, or <see langword="null"/>.
    /// </returns>
    public (byte[] Key, PasswordWrapBlock Block)? TryGetKeys(out bool unavailable)
    {
        unavailable = false;
        lock (_lock)
        {
            if (ReadKeysFile() is not { } file || Unwrap(file.Device, out unavailable) is not { } key)
            {
                return null;
            }

            try
            {
                return (key, PasswordWrapBlock.Parse(file.Password));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                CryptographicOperations.ZeroMemory(key);
                _logger.LogWarning(exception, "The password block of the backup key could not be read.");
                return null;
            }
        }
    }

    /// <summary>
    /// The data key unwrapped by the phone's key.
    /// </summary>
    /// <returns>
    /// The key, or <see langword="null"/> when there is none or the phone's key is gone. The caller wipes it.
    /// </returns>
    public byte[]? TryGetDataKey() => TryGetDataKey(out _);

    /// <summary>
    /// The same, and why there is no key.
    /// </summary>
    /// <param name="unavailable">
    /// Whether the phone's key only did not answer just now.
    /// </param>
    /// <returns>
    /// The key, or <see langword="null"/>.
    /// </returns>
    public byte[]? TryGetDataKey(out bool unavailable)
    {
        unavailable = false;
        return ReadKeysFile() is { } file ? Unwrap(file.Device, out unavailable) : null;
    }

    // The wrapper answers null for a key that is gone for good and throws for one it cannot reach now.
    private byte[]? Unwrap(byte[] wrapped, out bool unavailable)
    {
        unavailable = false;
        try
        {
            return _device.Unwrap(wrapped);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The phone's backup key could not be used now.");
            unavailable = true;
            return null;
        }
    }

    /// <summary>
    /// Sets or changes the password: the same data key (new one on the first time or when the phone's key is gone) is wrapped
    /// by the password again. The private part is switched on. A private part written earlier opens with the earlier password.
    /// </summary>
    /// <param name="password">
    /// The new password.
    /// </param>
    public void SetPassword(string password)
    {
        lock (_lock)
        {
            var dek = TryGetDataKey() ?? RandomNumberGenerator.GetBytes(Kdf.KeySize);
            try
            {
                Store(dek, PasswordWrap.Create(dek, password, _cipher, NewKdf()));
                WriteEnabled(true);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(dek);
            }
        }
    }

    /// <summary>
    /// Gives the phone its key back after the phone's key was lost: the password unwraps the data key and the phone wraps it
    /// with a new key of its own.
    /// </summary>
    /// <param name="password">
    /// The owner's password.
    /// </param>
    /// <param name="fallback">
    /// A wrap read from the header of the latest private part, used when this phone has none.
    /// </param>
    /// <exception cref="WrongPasswordException">
    /// The password is wrong.
    /// </exception>
    public void UnlockWithPassword(string password, PasswordWrapBlock? fallback = null)
    {
        lock (_lock)
        {
            var block = GetPasswordBlock() ?? fallback ?? throw new InvalidOperationException("There is no password block.");
            var dek = PasswordWrap.Unwrap(block, password, _cipher);
            try
            {
                Store(dek, block);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(dek);
            }
        }
    }

    /// <summary>
    /// Takes over the data key of a restored backup in one step (<see cref="BeginAdopt"/> and <see cref="CommitAdopt"/>).
    /// </summary>
    /// <param name="dek">
    /// The data key.
    /// </param>
    /// <param name="block">
    /// The password wrap of that key, as it was in the restored part.
    /// </param>
    public void Adopt(byte[] dek, PasswordWrapBlock block)
    {
        BeginAdopt(dek, block);
        CommitAdopt();
    }

    /// <summary>
    /// Stores the key of a restored backup and keeps the earlier key state beside it, so that the restore can still be undone:
    /// <see cref="RollbackAdopt"/> puts the earlier state back, <see cref="CommitAdopt"/> drops the copy.
    /// </summary>
    /// <param name="dek">
    /// The data key.
    /// </param>
    /// <param name="block">
    /// The password wrap of that key.
    /// </param>
    public void BeginAdopt(byte[] dek, PasswordWrapBlock block)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(_directories.KeysDirectory);
            KeepPrevious(PathOf(KeysFile));
            KeepPrevious(PathOf(StateFile));
            Store(dek, block);
            WriteEnabled(true);
        }
    }

    /// <summary>
    /// Puts back the key state kept by <see cref="BeginAdopt"/>; nothing happens when there is none.
    /// </summary>
    public void RollbackAdopt()
    {
        lock (_lock)
        {
            foreach (var path in new[] { PathOf(KeysFile), PathOf(StateFile) })
            {
                var previous = path + PreviousSuffix;
                if (!File.Exists(previous))
                {
                    continue;
                }

                if (new FileInfo(previous).Length == 0)
                {
                    File.Delete(path);
                    File.Delete(previous);
                }
                else
                {
                    File.Move(previous, path, overwrite: true);
                }
            }
        }
    }

    /// <summary>
    /// Drops the copy of the earlier key state: the restore is final.
    /// </summary>
    public void CommitAdopt()
    {
        lock (_lock)
        {
            if (!Directory.Exists(_directories.KeysDirectory))
            {
                return;
            }

            foreach (var path in new[] { PathOf(KeysFile), PathOf(StateFile) })
            {
                File.Delete(path + PreviousSuffix);
            }
        }
    }

    /// <summary>
    /// Switches the private part on or off without a password; keys and earlier private parts stay.
    /// </summary>
    /// <param name="enabled">
    /// Whether the private part is written.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when it cannot be switched on because no password was set.
    /// </returns>
    public bool SetPrivateEnabled(bool enabled)
    {
        lock (_lock)
        {
            if (enabled && !HasPassword)
            {
                return false;
            }

            WriteEnabled(enabled);
            return true;
        }
    }

    private void Store(byte[] dek, PasswordWrapBlock block)
    {
        Directory.CreateDirectory(_directories.KeysDirectory);
        var device = _device.Wrap(dek);
        var password = block.ToBytes();
        var bytes = new byte[4 + 4 + device.Length + 4 + password.Length];
        "PMK1"u8.CopyTo(bytes);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), device.Length);
        device.CopyTo(bytes, 8);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8 + device.Length), password.Length);
        password.CopyTo(bytes, 12 + device.Length);
        WriteAtomically(PathOf(KeysFile), bytes);
    }

    private (byte[] Device, byte[] Password)? ReadKeysFile()
    {
        var path = PathOf(KeysFile);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < 12 || !bytes.AsSpan(0, 4).SequenceEqual("PMK1"u8))
            {
                return null;
            }

            var deviceLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4));
            if (deviceLength < 0 || bytes.Length < 12 + deviceLength)
            {
                return null;
            }

            var passwordLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8 + deviceLength));
            if (passwordLength < 0 || bytes.Length != 12 + deviceLength + passwordLength)
            {
                return null;
            }

            return (bytes[8..(8 + deviceLength)], bytes[(12 + deviceLength)..]);
        }
        catch (IOException exception)
        {
            _logger.LogWarning(exception, "The backup key file could not be read.");
            return null;
        }
    }

    private bool ReadEnabled()
    {
        var path = PathOf(StateFile);
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            return document.RootElement.TryGetProperty("private_enabled", out var value) && value.GetBoolean();
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            _logger.LogWarning(exception, "The backup state file is unreadable; the private part stays off.");
            return false;
        }
    }

    private void WriteEnabled(bool enabled)
    {
        Directory.CreateDirectory(_directories.KeysDirectory);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("private_enabled", enabled);
            writer.WriteEndObject();
        }

        WriteAtomically(PathOf(StateFile), stream.ToArray());
    }

    private static void KeepPrevious(string path)
    {
        // An empty copy says «there was nothing», so a copy a kill has cut short must never stand under that name.
        WriteAtomically(path + PreviousSuffix, File.Exists(path) ? File.ReadAllBytes(path) : []);
    }

    private string PathOf(string name)
    {
        return Path.Combine(_directories.KeysDirectory, name);
    }

    private static void WriteAtomically(string path, byte[] bytes)
    {
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
    }
}
