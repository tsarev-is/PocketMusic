using System.Globalization;

namespace PocketMusic.Core.DataSafety.Crypto;

/// <summary>
/// Result of setting the password of the private backup part.
/// </summary>
public enum PasswordResult
{
    /// <summary>
    /// The password is set; the private part is on.
    /// </summary>
    Accepted,

    /// <summary>
    /// «Не меньше 8 символов».
    /// </summary>
    TooShort,

    /// <summary>
    /// «Пароли не совпадают».
    /// </summary>
    Mismatch,
}

/// <summary>
/// Sets and changes the password of the private backup part: typed twice, not shorter than 8 characters as the owner sees
/// them, no rules for digits, case or signs. The screen of the settings shows the result; closing the screen without
/// calling <see cref="TrySet"/> changes nothing. A change needs no old password: the data key is available through the phone's key.
/// </summary>
public sealed class BackupPasswordService
{
    /// <summary>
    /// The shortest password in text elements (letters, digits, signs and spaces of any alphabet).
    /// </summary>
    public const int MinimumLength = 8;

    private readonly BackupKeys _keys;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="keys">
    /// The key store.
    /// </param>
    public BackupPasswordService(BackupKeys keys)
    {
        _keys = keys;
    }

    /// <summary>
    /// Checks the two entries without storing anything.
    /// </summary>
    /// <param name="password">
    /// The first entry.
    /// </param>
    /// <param name="confirmation">
    /// The second entry.
    /// </param>
    /// <returns>
    /// The result the screen shows.
    /// </returns>
    public static PasswordResult Validate(string password, string confirmation)
    {
        if (!string.Equals(password, confirmation, StringComparison.Ordinal))
        {
            return PasswordResult.Mismatch;
        }

        return new StringInfo(password).LengthInTextElements < MinimumLength ? PasswordResult.TooShort : PasswordResult.Accepted;
    }

    /// <summary>
    /// Sets (or changes) the password when both entries are valid; the private part is switched on.
    /// </summary>
    /// <param name="password">
    /// The first entry.
    /// </param>
    /// <param name="confirmation">
    /// The second entry.
    /// </param>
    /// <returns>
    /// <see cref="PasswordResult.Accepted"/> when the password was stored, otherwise the reason it was not.
    /// </returns>
    public PasswordResult TrySet(string password, string confirmation)
    {
        var result = Validate(password, confirmation);
        if (result == PasswordResult.Accepted)
        {
            _keys.SetPassword(password);
        }

        return result;
    }
}
