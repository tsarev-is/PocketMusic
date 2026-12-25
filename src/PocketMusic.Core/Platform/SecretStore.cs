using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.Platform;

internal sealed class SecretStore(string path, IDeviceKeyWrapper cipher, ILogger<SecretStore> logger) : ISecretStore
{
    private readonly Lock _gate = new();
    private volatile string[]? _redactions;

    // Under the lock, which the same thread may take again.
    private bool _loading;

    public bool IsUnavailable
    {
        get
        {
            try
            {
                lock (_gate)
                    Load();
                return false;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
            {
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }

    public string Save(string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        lock (_gate)
        {
            var values = Load();
            var reference = Guid.NewGuid().ToString("N");
            values.Add(reference, value);
            Write(values);
            return reference;
        }
    }

    public string? Read(string reference)
    {
        try
        {
            lock (_gate)
                return Load().GetValueOrDefault(reference);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            logger.LogWarning("Source credentials are unavailable ({ErrorType}).", exception.GetBaseException().GetType().Name);
            return null;
        }
    }

    public void Remove(string reference)
    {
        lock (_gate)
        {
            var values = Load();
            if (values.Remove(reference))
                Write(values);
        }
    }

    public void ForgetAll()
    {
        lock (_gate)
        {
            // The credentials first: without them the key opens nothing.
            File.Delete(path);
            cipher.Delete();
            _redactions = [];
        }
    }

    internal string Redact(string message)
    {
        var redactions = _redactions;
        if (redactions is null)
        {
            try
            {
                lock (_gate)
                {
                    // What the key store writes to the log while the secrets are being read cannot wait for them.
                    if (_loading)
                        return "[скрыто]";
                    redactions = _redactions ??= Redactions(Load());
                }
            }
            catch (Exception)
            {
                // Storage or Keystore can be temporarily unavailable. Suppress the message and retry next time.
                return "[скрыто]";
            }
        }

        foreach (var secret in redactions)
            message = message.Replace(secret, "[скрыто]", StringComparison.Ordinal);
        return message;
    }

    private Dictionary<string, string> Load()
    {
        _loading = true;
        try
        {
            return Decrypt();
        }
        finally
        {
            _loading = false;
        }
    }

    private Dictionary<string, string> Decrypt()
    {
        byte[] ciphertext;
        try
        {
            ciphertext = File.ReadAllBytes(path);
        }
        catch (FileNotFoundException)
        {
            return [];
        }

        if (ciphertext.Length < 28 || cipher.Unwrap(ciphertext) is not { } plaintext)
            return [];
        try
        {
            return JsonSerializer.Deserialize(plaintext, SecretJson.Default.DictionaryStringString) ?? [];
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private void Write(Dictionary<string, string> values)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(values, SecretJson.Default.DictionaryStringString);
        var temporary = path + ".tmp";
        try
        {
            using (var stream = File.Create(temporary))
            {
                stream.Write(cipher.Wrap(plaintext));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            _redactions = Redactions(values);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            File.Delete(temporary);
        }
    }

    private static string[] Redactions(Dictionary<string, string> values) =>
        values.Values.OrderByDescending(value => value.Length).ToArray();
}
