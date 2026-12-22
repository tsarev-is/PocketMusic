using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.Platform;

namespace PocketMusic.Tests.DataSafety;

/// <summary>
/// The phone's key for the tests: an AES key in memory that can be lost.
/// </summary>
internal sealed class FakeDeviceKeyWrapper : IDeviceKeyWrapper
{
    private readonly BclAeadCipher _cipher = new();
    private byte[]? _key;

    public bool IsAvailable => _key is not null;

    /// <summary>
    /// The phone's key store does not answer just now.
    /// </summary>
    public bool Busy { get; set; }

    public byte[] Wrap(byte[] key)
    {
        _key ??= RandomNumberGenerator.GetBytes(32);
        var nonce = RandomNumberGenerator.GetBytes(12);
        return [.. nonce, .. _cipher.Seal(_key, nonce, key, [])];
    }

    public byte[]? Unwrap(byte[] wrapped)
    {
        if (Busy) throw new CryptographicException("The key store is busy.");
        return _key is null ? null : _cipher.Open(_key, wrapped[..12], wrapped.AsSpan(12), []);
    }

    public void Delete()
    {
        _key = null;
    }
}

public sealed class KdfTests
{
    [Test]
    public void Argon2id_MatchesTheTestVectorOfRfc9106()
    {
        var tag = Kdf.DeriveArgon2id(
            Enumerable.Repeat((byte)0x01, 32).ToArray(),
            Enumerable.Repeat((byte)0x02, 16).ToArray(),
            memoryKiB: 32,
            iterations: 3,
            parallelism: 4,
            length: 32,
            secret: Enumerable.Repeat((byte)0x03, 8).ToArray(),
            associatedData: Enumerable.Repeat((byte)0x04, 12).ToArray());

        Assert.That(Convert.ToHexStringLower(tag), Is.EqualTo("0d640df58d78766c08c037a34a8b53c9d01ef0452d75b65eb52520e96b01e659"));
    }

    [Test]
    public void Pbkdf2Sha256_MatchesTheTestVectorOfRfc7914()
    {
        var key = Kdf.DeriveKey(Encoding.ASCII.GetBytes("passwd"), new KdfParameters(Kdf.Pbkdf2Sha256, 0, 1, 0, Encoding.ASCII.GetBytes("salt")));

        Assert.That(Convert.ToHexStringLower(key), Is.EqualTo("55ac046e56e3089fec1691c22544b605f94185216dde0465e68b9d57c20dacbc"));
    }

    [Test]
    public void Pbkdf2Sha256_ManyIterations_MatchesTheTestVector()
    {
        var key = Kdf.DeriveKey(Encoding.ASCII.GetBytes("Password"), new KdfParameters(Kdf.Pbkdf2Sha256, 0, 80000, 0, Encoding.ASCII.GetBytes("NaCl")));

        Assert.That(Convert.ToHexStringLower(key), Is.EqualTo("4ddcd8f60b98be21830cee5ef22701f9641a4418d04c0414aeff08876b34ab56"));
    }

    [Test]
    public void Argon2id_DefaultParameters_TimeIsReported()
    {
        var parameters = Kdf.NewDefault();
        var watch = Stopwatch.StartNew();
        var key = Kdf.DeriveKey(Encoding.UTF8.GetBytes("correct horse"), parameters);
        watch.Stop();

        TestContext.Out.WriteLine($"Argon2id m={parameters.MemoryKiB} KiB t={parameters.Iterations} p={parameters.Parallelism}: {watch.ElapsedMilliseconds} ms on this machine");
        Assert.Multiple(() =>
        {
            Assert.That(key, Has.Length.EqualTo(32));
            Assert.That(parameters, Has.Property("MemoryKiB").EqualTo(64 * 1024).And.Property("Iterations").EqualTo(3));
        });
    }

    [Test]
    public void UnknownAlgorithm_IsRejected()
    {
        Assert.Throws<NotSupportedException>(() => Kdf.DeriveKey([1], new KdfParameters("scrypt", 0, 1, 1, [1])));
    }
}

public sealed class PasswordWrapTests
{
    private static readonly BclAeadCipher Cipher = new();
    private static readonly Func<KdfParameters> Cheap = () => new KdfParameters(Kdf.Argon2id, 1024, 1, 1, RandomNumberGenerator.GetBytes(16));

    [Test]
    public void Unwrap_RightPassword_GivesTheSameKey()
    {
        var dek = RandomNumberGenerator.GetBytes(32);
        var block = PasswordWrap.Create(dek, "пароль из букв", Cipher, Cheap());

        Assert.That(PasswordWrap.Unwrap(block, "пароль из букв", Cipher), Is.EqualTo(dek));
    }

    [Test]
    public void Unwrap_WrongPassword_IsRejectedByTheTag()
    {
        var block = PasswordWrap.Create(RandomNumberGenerator.GetBytes(32), "правильный", Cipher, Cheap());

        Assert.Throws<WrongPasswordException>(() => PasswordWrap.Unwrap(block, "неправильный", Cipher));
    }

    [Test]
    public void Block_SurvivesItsBytes()
    {
        var dek = RandomNumberGenerator.GetBytes(32);
        var block = PasswordWrap.Create(dek, "12345678", Cipher, Cheap());

        var parsed = PasswordWrapBlock.Parse(block.ToBytes());

        Assert.That(PasswordWrap.Unwrap(parsed, "12345678", Cipher), Is.EqualTo(dek));
    }

    [Test]
    public void NewPassword_GivesANewBlockForTheSameKey_AndTheOldBlockStillOpensWithTheOldPassword()
    {
        var dek = RandomNumberGenerator.GetBytes(32);
        var oldBlock = PasswordWrap.Create(dek, "старый пароль", Cipher, Cheap());
        var newBlock = PasswordWrap.Create(dek, "новый пароль", Cipher, Cheap());

        Assert.Multiple(() =>
        {
            Assert.That(newBlock.ToBytes(), Is.Not.EqualTo(oldBlock.ToBytes()));
            Assert.That(PasswordWrap.Unwrap(newBlock, "новый пароль", Cipher), Is.EqualTo(dek));
            Assert.That(PasswordWrap.Unwrap(oldBlock, "старый пароль", Cipher), Is.EqualTo(dek));
            Assert.Throws<WrongPasswordException>(() => PasswordWrap.Unwrap(oldBlock, "новый пароль", Cipher));
        });
    }

    [Test]
    public void Password_IsTreatedAsNormalisedUnicode()
    {
        var dek = RandomNumberGenerator.GetBytes(32);
        var block = PasswordWrap.Create(dek, "éééé", Cipher, Cheap());

        Assert.That(PasswordWrap.Unwrap(block, "éééé", Cipher), Is.EqualTo(dek));
    }
}

[Category("Smoke")]
public sealed class BackupKeysTests
{
    private string _folder = null!;
    private FakeDeviceKeyWrapper _device = null!;

    [SetUp]
    public void Create()
    {
        _folder = Path.Combine(Path.GetTempPath(), "pocketmusic-keys-" + Guid.NewGuid().ToString("N"));
        _device = new FakeDeviceKeyWrapper();
    }

    [TearDown]
    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Test]
    public void Fresh_PasswordNotSet_PrivatePartIsOffAndCannotBeSwitchedOn()
    {
        var keys = Keys();

        Assert.Multiple(() =>
        {
            Assert.That(keys.State, Is.EqualTo(BackupKeyState.NotSet));
            Assert.That(keys.PrivateEnabled, Is.False);
            Assert.That(keys.SetPrivateEnabled(true), Is.False);
            Assert.That(keys.PrivateEnabled, Is.False);
        });
    }

    [Test]
    public void SetPassword_SwitchesThePrivatePartOnAndNeedsNoPasswordAfterwards()
    {
        var keys = Keys();

        keys.SetPassword("восемь букв");

        var dek = keys.TryGetDataKey();
        Assert.Multiple(() =>
        {
            Assert.That(keys.State, Is.EqualTo(BackupKeyState.Ready));
            Assert.That(keys.PrivateEnabled, Is.True);
            Assert.That(dek, Has.Length.EqualTo(32));
            Assert.That(PasswordWrap.Unwrap(keys.GetPasswordBlock()!, "восемь букв", keys.Cipher), Is.EqualTo(dek));
        });
    }

    [Test]
    public void SetPrivateEnabled_OffAndOn_KeepsTheKeysAndNeedsNoPassword()
    {
        var keys = Keys();
        keys.SetPassword("восемь букв");
        var dek = keys.TryGetDataKey();

        keys.SetPrivateEnabled(false);
        var disabledState = (keys.PrivateEnabled, keys.State, keys.TryGetDataKey());
        keys.SetPrivateEnabled(true);

        Assert.Multiple(() =>
        {
            Assert.That(disabledState.PrivateEnabled, Is.False);
            Assert.That(disabledState.State, Is.EqualTo(BackupKeyState.Ready));
            Assert.That(disabledState.Item3, Is.EqualTo(dek));
            Assert.That(keys.PrivateEnabled, Is.True);
            Assert.That(keys.TryGetDataKey(), Is.EqualTo(dek));
        });
    }

    [Test]
    public void ChangePassword_KeepsTheDataKey_AndNeedsNoOldPassword()
    {
        var keys = Keys();
        keys.SetPassword("первый пароль");
        var dek = keys.TryGetDataKey();
        var oldBlock = keys.GetPasswordBlock()!;

        keys.SetPassword("второй пароль");

        Assert.Multiple(() =>
        {
            Assert.That(keys.TryGetDataKey(), Is.EqualTo(dek));
            Assert.That(PasswordWrap.Unwrap(keys.GetPasswordBlock()!, "второй пароль", keys.Cipher), Is.EqualTo(dek));
            Assert.That(PasswordWrap.Unwrap(oldBlock, "первый пароль", keys.Cipher), Is.EqualTo(dek));
        });
    }

    [Test]
    public void PhoneKeyLost_StateIsNeedPassword_AndThePasswordGivesTheKeyBack()
    {
        var keys = Keys();
        keys.SetPassword("восемь букв");
        var dek = keys.TryGetDataKey();
        _device.Delete();

        Assert.That(keys.State, Is.EqualTo(BackupKeyState.NeedPassword));
        Assert.Throws<WrongPasswordException>(() => keys.UnlockWithPassword("не тот пароль"));
        Assert.That(keys.State, Is.EqualTo(BackupKeyState.NeedPassword), "a wrong password changes nothing");

        keys.UnlockWithPassword("восемь букв");

        Assert.Multiple(() =>
        {
            Assert.That(keys.State, Is.EqualTo(BackupKeyState.Ready));
            Assert.That(keys.TryGetDataKey(), Is.EqualTo(dek), "the same data key, wrapped by the new phone key");
        });
    }

    [Test]
    public void Adopt_MakesARestoredKeyThePhonesKey()
    {
        var keys = Keys();
        var dek = RandomNumberGenerator.GetBytes(32);
        var block = PasswordWrap.Create(dek, "из копии пароль", keys.Cipher, new KdfParameters(Kdf.Argon2id, 1024, 1, 1, RandomNumberGenerator.GetBytes(16)));

        keys.Adopt(dek, block);

        Assert.Multiple(() =>
        {
            Assert.That(keys.State, Is.EqualTo(BackupKeyState.Ready));
            Assert.That(keys.PrivateEnabled, Is.True);
            Assert.That(keys.TryGetDataKey(), Is.EqualTo(dek));
        });
    }

    [Test]
    public void State_IsThePhonesOwn_AndSurvivesANewInstance()
    {
        var keys = Keys();
        keys.SetPassword("восемь букв");
        keys.SetPrivateEnabled(false);

        Assert.That(Keys().PrivateEnabled, Is.False);
    }

    [Test]
    public void BackupPasswordService_Rules()
    {
        var keys = Keys();
        var service = new BackupPasswordService(keys);

        Assert.Multiple(() =>
        {
            Assert.That(service.TrySet("1234567", "1234567"), Is.EqualTo(PasswordResult.TooShort));
            Assert.That(keys.State, Is.EqualTo(BackupKeyState.NotSet), "7 characters are not stored");
            Assert.That(service.TrySet("12345678", "1234567"), Is.EqualTo(PasswordResult.Mismatch));
            Assert.That(keys.PrivateEnabled, Is.False);
            Assert.That(BackupPasswordService.Validate("", ""), Is.EqualTo(PasswordResult.TooShort));
        });

        Assert.That(service.TrySet("абвгдежз", "абвгдежз"), Is.EqualTo(PasswordResult.Accepted), "8 Cyrillic letters");
        Assert.That(keys.PrivateEnabled, Is.True);
    }

    [Test]
    public void BackupPasswordService_EightLowercaseLetters_AreAccepted()
    {
        var keys = Keys();

        Assert.Multiple(() =>
        {
            Assert.That(new BackupPasswordService(keys).TrySet("abcdefgh", "abcdefgh"), Is.EqualTo(PasswordResult.Accepted));
            Assert.That(keys.PrivateEnabled, Is.True);
        });
    }

    [Test]
    public void BackupPasswordService_LengthIsCountedInCharactersTheOwnerSees()
    {
        Assert.Multiple(() =>
        {
            Assert.That(BackupPasswordService.Validate("👍👍👍👍👍👍👍", "👍👍👍👍👍👍👍"), Is.EqualTo(PasswordResult.TooShort), "7 emoji, 14 UTF-16 units");
            Assert.That(BackupPasswordService.Validate("👍👍👍👍👍👍👍👍", "👍👍👍👍👍👍👍👍"), Is.EqualTo(PasswordResult.Accepted));
            Assert.That(BackupPasswordService.Validate("        ", "        "), Is.EqualTo(PasswordResult.Accepted), "spaces count, no composition rules");
        });
    }

    private BackupKeys Keys()
    {
        var keys = new BackupKeys(new AppDirectories(Path.Combine(_folder, "files"), Path.Combine(_folder, "nobackup")), _device, new BclAeadCipher(), NullLogger<BackupKeys>.Instance);
        keys.NewKdf = () => new KdfParameters(Kdf.Argon2id, 1024, 1, 1, RandomNumberGenerator.GetBytes(16));
        return keys;
    }
}
