namespace PocketMusic.Core.Platform;

/// <summary>
/// Local sign-in state of a source account.
/// </summary>
public enum SourceSignInState
{
    /// <summary>
    /// The account has no credential reference.
    /// </summary>
    SignedOut,

    /// <summary>
    /// The referenced credential can be read.
    /// </summary>
    Ready,

    /// <summary>
    /// The account needs a new sign-in.
    /// </summary>
    NeedsSignIn,
}
