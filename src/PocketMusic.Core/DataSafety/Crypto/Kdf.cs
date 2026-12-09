using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;

namespace PocketMusic.Core.DataSafety.Crypto;

/// <summary>
/// Parameters of a password-based key derivation, as they are written into the backup header.
/// </summary>
/// <param name="Algorithm">
/// <see cref="Kdf.Argon2id"/> or <see cref="Kdf.Pbkdf2Sha256"/>.
/// </param>
/// <param name="MemoryKiB">
/// Argon2 memory in KiB (unused by PBKDF2).
/// </param>
/// <param name="Iterations">
/// Argon2 passes or PBKDF2 iterations.
/// </param>
/// <param name="Parallelism">
/// Argon2 lanes (unused by PBKDF2).
/// </param>
/// <param name="Salt">
/// Random salt.
/// </param>
public sealed record KdfParameters(string Algorithm, int MemoryKiB, int Iterations, int Parallelism, byte[] Salt);

/// <summary>
/// Turns a password into a 256-bit key: Argon2id (<c>BouncyCastle.Cryptography</c>) with the parameters of the header;
/// <c>pbkdf2-sha256</c> is read as well, in case Argon2 turns out too slow on a phone and the writer has to change.
/// </summary>
public static class Kdf
{
    /// <summary>
    /// Identifier of Argon2id (version 1.3).
    /// </summary>
    public const string Argon2id = "argon2id";

    /// <summary>
    /// Identifier of PBKDF2 with HMAC-SHA256.
    /// </summary>
    public const string Pbkdf2Sha256 = "pbkdf2-sha256";

    /// <summary>
    /// Length of the derived key.
    /// </summary>
    public const int KeySize = 32;

    /// <summary>
    /// Largest Argon2 memory a backup may ask for, in KiB (256 MiB; the app itself uses 64 MiB).
    /// </summary>
    public const int MaxMemoryKiB = 256 * 1024;

    private const int MaxArgonIterations = 16;
    private const int MaxParallelism = 16;
    private const int MaxPbkdf2Iterations = 10_000_000;

    /// <summary>
    /// Parameters for a new password wrap: Argon2id, 64 MiB, 3 passes, 1 lane, a fresh 16-byte salt.
    /// </summary>
    /// <returns>
    /// The parameters.
    /// </returns>
    public static KdfParameters NewDefault()
    {
        return new KdfParameters(Argon2id, 64 * 1024, 3, 1, RandomNumberGenerator.GetBytes(16));
    }

    /// <summary>
    /// Derives the key with the algorithm named in <paramref name="parameters"/>.
    /// </summary>
    /// <param name="password">
    /// The password as bytes.
    /// </param>
    /// <param name="parameters">
    /// The parameters of the header.
    /// </param>
    /// <returns>
    /// A 32-byte key.
    /// </returns>
    public static byte[] DeriveKey(byte[] password, KdfParameters parameters)
    {
        Validate(parameters);
        return parameters.Algorithm switch
        {
            Argon2id => DeriveArgon2id(password, parameters.Salt, parameters.MemoryKiB, parameters.Iterations, parameters.Parallelism, KeySize),
            Pbkdf2Sha256 => Rfc2898DeriveBytes.Pbkdf2(password, parameters.Salt, parameters.Iterations, HashAlgorithmName.SHA256, KeySize),
            _ => throw new NotSupportedException("Unknown key derivation: " + parameters.Algorithm),
        };
    }

    /// <summary>
    /// Refuses settings read from a backup that no honest phone writes: the header of a damaged or planted part must not make
    /// the phone allocate gigabytes or compute for hours.
    /// </summary>
    /// <param name="parameters">
    /// The settings.
    /// </param>
    /// <exception cref="Backup.BackupCorruptException">
    /// The algorithm is unknown or a value is out of bounds.
    /// </exception>
    public static void Validate(KdfParameters parameters)
    {
        if (parameters.Algorithm is not (Argon2id or Pbkdf2Sha256))
        {
            throw new NotSupportedException("Unknown key derivation: " + parameters.Algorithm);
        }

        var ok = parameters.Salt is { Length: >= 4 and <= 64 }
            && parameters.Algorithm switch
            {
                Argon2id => parameters.MemoryKiB is >= 8 and <= MaxMemoryKiB
                    && parameters.Iterations is >= 1 and <= MaxArgonIterations
                    && parameters.Parallelism is >= 1 and <= MaxParallelism
                    && parameters.MemoryKiB >= 8 * parameters.Parallelism,
                Pbkdf2Sha256 => parameters.Iterations is >= 1 and <= MaxPbkdf2Iterations,
                _ => false,
            };
        if (!ok)
        {
            throw new Backup.BackupCorruptException("The key derivation settings of the backup are not valid.");
        }
    }

    /// <summary>
    /// Argon2id version 1.3.
    /// </summary>
    /// <param name="password">
    /// The password.
    /// </param>
    /// <param name="salt">
    /// The salt.
    /// </param>
    /// <param name="memoryKiB">
    /// Memory in KiB.
    /// </param>
    /// <param name="iterations">
    /// Passes.
    /// </param>
    /// <param name="parallelism">
    /// Lanes.
    /// </param>
    /// <param name="length">
    /// Length of the result.
    /// </param>
    /// <param name="secret">
    /// Optional secret value (only the test vector of RFC 9106 uses it).
    /// </param>
    /// <param name="associatedData">
    /// Optional associated data (only the test vector of RFC 9106 uses it).
    /// </param>
    /// <returns>
    /// The derived bytes.
    /// </returns>
    public static byte[] DeriveArgon2id(byte[] password, byte[] salt, int memoryKiB, int iterations, int parallelism, int length, byte[]? secret = null, byte[]? associatedData = null)
    {
        var builder = new Argon2Parameters.Builder(Argon2Parameters.Argon2id)
            .WithVersion(Argon2Parameters.Version13)
            .WithIterations(iterations)
            .WithMemoryAsKB(memoryKiB)
            .WithParallelism(parallelism)
            .WithSalt(salt);
        if (secret is not null)
        {
            builder.WithSecret(secret);
        }

        if (associatedData is not null)
        {
            builder.WithAdditional(associatedData);
        }

        var generator = new Argon2BytesGenerator();
        generator.Init(builder.Build());
        var result = new byte[length];
        generator.GenerateBytes(password, result);
        return result;
    }
}
