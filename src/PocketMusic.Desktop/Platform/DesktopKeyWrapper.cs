using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using PocketMusic.Core.Platform;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// Where the key of the secrets lives.
/// </summary>
internal interface IKeyPlace
{
    /// <summary>
    /// Reads the key.
    /// </summary>
    /// <returns>
    /// The key, or <c>null</c> when the place answered that there is none.
    /// </returns>
    /// <exception cref="NoKeyPlaceException">
    /// The system has no such place, or it does not run now.
    /// </exception>
    /// <exception cref="CryptographicException">
    /// The place is locked or did not answer: it may keep a key, and a new one must not replace it.
    /// </exception>
    byte[]? Read();

    /// <summary>
    /// Keeps the key.
    /// </summary>
    /// <param name="key">
    /// The key.
    /// </param>
    /// <returns>
    /// Whether it was kept.
    /// </returns>
    bool Write(byte[] key);

    /// <summary>
    /// Removes the key.
    /// </summary>
    void Delete();
}

/// <summary>
/// The system has no store for secrets, or it does not run now.
/// </summary>
internal sealed class NoKeyPlaceException() : CryptographicException("There is no keyring.");

/// <summary>
/// Encrypts with a random key that is kept by the system where it has a store for secrets, and otherwise in a file only the owner of the
/// account can read.
/// </summary>
internal sealed class DesktopKeyWrapper : IDeviceKeyWrapper
{
    private const int KeySize = 32, NonceSize = 12, TagSize = 16;

    // Every line of the log needs the secrets in order to hide them: a keyring that cannot be read is not asked for each of them.
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LongPause = TimeSpan.FromMinutes(10);

    private readonly IKeyPlace _keyring;
    private readonly KeyFile _file;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private byte[]? _key;
    private (long Since, TimeSpan Pause)? _failed;

    /// <summary>
    /// Creates the wrapper.
    /// </summary>
    /// <param name="keyring">
    /// The store of the system.
    /// </param>
    /// <param name="file">
    /// The file used when the system has no store.
    /// </param>
    /// <param name="clock">
    /// The clock of the pauses between the questions to a store that cannot be read.
    /// </param>
    public DesktopKeyWrapper(IKeyPlace keyring, KeyFile file, TimeProvider clock)
    {
        _clock = clock;
        _keyring = keyring;
        _file = file;
    }

    /// <inheritdoc />
    public bool IsAvailable
    {
        get
        {
            try
            {
                return Key(create: false) is not null;
            }
            catch (CryptographicException)
            {
                return false;
            }
        }
    }

    /// <inheritdoc />
    public byte[] Wrap(byte[] key)
    {
        var secret = Key(create: true) ?? throw new CryptographicException("The key of the secrets could not be kept.");
        var result = new byte[NonceSize + key.Length + TagSize];
        RandomNumberGenerator.Fill(result.AsSpan(0, NonceSize));
        using var cipher = new AesGcm(secret, TagSize);
        cipher.Encrypt(result.AsSpan(0, NonceSize), key, result.AsSpan(NonceSize, key.Length), result.AsSpan(NonceSize + key.Length));
        return result;
    }

    /// <inheritdoc />
    /// <exception cref="CryptographicException">
    /// The key exists but cannot be read now: what it encrypts is not lost and must not be replaced.
    /// </exception>
    public byte[]? Unwrap(byte[] wrapped)
    {
        if (wrapped.Length < NonceSize + TagSize || Key(create: false) is not { } secret)
            return null;
        var result = new byte[wrapped.Length - NonceSize - TagSize];
        try
        {
            using var cipher = new AesGcm(secret, TagSize);
            cipher.Decrypt(wrapped.AsSpan(0, NonceSize), wrapped.AsSpan(NonceSize, result.Length), wrapped.AsSpan(wrapped.Length - TagSize), result);
            return result;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public void Delete()
    {
        lock (_gate)
        {
            _key = null;
            _failed = null;
            _keyring.Delete();
            _file.Delete();
            _file.IsElsewhere = false;
            try
            {
                if (_keyring.Read() is null)
                    return;
            }
            catch (CryptographicException)
            {
                // A keyring that cannot be read takes no new key either: the next one is kept in the file.
            }

            _file.Write(RandomNumberGenerator.GetBytes(KeySize));
        }
    }

    private byte[]? Key(bool create)
    {
        lock (_gate)
        {
            // The file first: a key once put there stays the key, also after a keyring appeared.
            if ((_key ??= Whole(_file.Read())) is not null)
                return _key;
            if ((_key = Whole(Ask(create))) is not null)
            {
                _file.IsElsewhere = true;
                return _key;
            }

            if (!create)
                return null;
            var key = RandomNumberGenerator.GetBytes(KeySize);
            if (_keyring.Write(key))
                _file.IsElsewhere = true;
            else if (!_file.Write(key))
                return null;
            return _key = key;
        }

        static byte[]? Whole(byte[]? key) => key is { Length: KeySize } ? key : null;
    }

    private byte[]? Ask(bool create)
    {
        if (_failed is { } failed && _clock.GetElapsedTime(failed.Since) < failed.Pause)
            throw new CryptographicException("The keyring could not be read a moment ago.");
        _failed = null;
        var started = _clock.GetTimestamp();
        try
        {
            return _keyring.Read();
        }
        catch (NoKeyPlaceException) when (create && !_file.IsElsewhere)
        {
            // Nothing was ever kept in a keyring here: the file is the place. For what is already encrypted without a key in the file the
            // key can only be in the keyring.
            return null;
        }
        catch (CryptographicException)
        {
            // One that keeps the caller waiting is left alone longer than one that says at once that it is locked.
            _failed = (_clock.GetTimestamp(), _clock.GetElapsedTime(started) > TimeSpan.FromSeconds(1) ? LongPause : Pause);
            throw;
        }
    }
}

/// <summary>
/// The key in a file. On Windows it is encrypted by the account of the owner (DPAPI); elsewhere only the rights of the file protect it.
/// </summary>
/// <param name="path">
/// The file.
/// </param>
internal sealed class KeyFile(string path) : IKeyPlace
{
    private readonly string _elsewhere = path + ".in-keyring";

    /// <summary>
    /// Whether the key was once kept in the keyring instead: when that cannot be read, another key must not be made here.
    /// </summary>
    public bool IsElsewhere
    {
        get => File.Exists(_elsewhere);
        set
        {
            if (value == File.Exists(_elsewhere))
                return;
            try
            {
                if (value)
                    File.WriteAllBytes(_elsewhere, []);
                else
                    File.Delete(_elsewhere);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // It is written the next time the key is read.
            }
        }
    }

    /// <inheritdoc />
    public byte[]? Read()
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            return OperatingSystem.IsWindows() ? Dpapi.Unprotect(bytes) : bytes;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // There is a key: what it encrypts is not lost.
            throw new CryptographicException("The key file cannot be read.", exception);
        }
    }

    /// <inheritdoc />
    public bool Write(byte[] key)
    {
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            var bytes = key;
            if (OperatingSystem.IsWindows())
                bytes = Dpapi.Protect(key) ?? throw new IOException("The key could not be encrypted by the system.");
            else
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var stream = new FileStream(path, options);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public void Delete() => File.Delete(path);
}

/// <summary>
/// The encryption Windows offers to the programs of an account.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class Dpapi
{
    // No window may appear.
    private const int Silent = 1;
    private const int InvalidData = 13;

    /// <summary>
    /// Encrypts for the current account.
    /// </summary>
    /// <param name="data">
    /// The bytes.
    /// </param>
    /// <returns>
    /// The encrypted bytes, or <c>null</c> when the system refused.
    /// </returns>
    public static byte[]? Protect(byte[] data) => Run(data, protect: true);

    /// <summary>
    /// Decrypts what this account has encrypted.
    /// </summary>
    /// <param name="data">
    /// The encrypted bytes.
    /// </param>
    /// <returns>
    /// The bytes, or <c>null</c> when they are damaged.
    /// </returns>
    /// <exception cref="CryptographicException">
    /// The system does not decrypt them now.
    /// </exception>
    public static byte[]? Unprotect(byte[] data) =>
        Run(data, protect: false) ?? (Marshal.GetLastPInvokeError() == InvalidData ? null : throw new CryptographicException("Windows did not decrypt the key."));

    private static unsafe byte[]? Run(byte[] data, bool protect)
    {
        fixed (byte* bytes = data)
        {
            var input = new Blob { Size = data.Length, Data = (nint)bytes };
            var done = protect ? CryptProtectData(input, 0, 0, 0, 0, Silent, out var output) : CryptUnprotectData(input, 0, 0, 0, 0, Silent, out output);
            if (!done)
                return null;
            try
            {
                return new ReadOnlySpan<byte>((void*)output.Data, output.Size).ToArray();
            }
            finally
            {
                LocalFree(output.Data);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Size;
        public nint Data;
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(in Blob input, nint description, nint entropy, nint reserved, nint prompt, int flags, out Blob output);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(in Blob input, nint description, nint entropy, nint reserved, nint prompt, int flags, out Blob output);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);
}
