namespace PocketMusic.Core.Platform;

/// <summary>
/// Stores source credentials on this device and exposes only opaque references to the database.
/// </summary>
public interface ISecretStore
{
    /// <summary>
    /// Atomically stores the credential and returns an opaque reference.
    /// </summary>
    string Save(string value);

    /// <summary>
    /// Returns the credential, or null when the file or device key is unavailable.
    /// </summary>
    string? Read(string reference);

    /// <summary>
    /// Whether there are stored credentials that cannot be read now, though they are not lost: the key store of the system is locked or
    /// does not answer.
    /// </summary>
    bool IsUnavailable => false;

    /// <summary>
    /// Removes the credential associated with the reference.
    /// </summary>
    void Remove(string reference);

    /// <summary>
    /// Distinguishes an account that has never signed in from one that must sign in again.
    /// </summary>
    SourceSignInState GetState(string? reference) => reference is null ? SourceSignInState.SignedOut :
        Read(reference) is null ? SourceSignInState.NeedsSignIn : SourceSignInState.Ready;
}
