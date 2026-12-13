namespace PocketMusic.Core.Metadata.AcoustId;

/// <summary>
/// Lookup outcomes used by the worker, catalogue and track details.
/// </summary>
public static class VerificationState
{
    /// <summary>
    /// No lookup has completed.
    /// </summary>
    public const string None = "none";
    /// <summary>
    /// The recording matched.
    /// </summary>
    public const string Confirmed = "confirmed";
    /// <summary>
    /// A confident match conflicts with the expected recording.
    /// </summary>
    public const string OtherRecording = "other_recording";
    /// <summary>
    /// No confident identification was available.
    /// </summary>
    public const string Unrecognized = "unrecognized";
    /// <summary>
    /// A network or service failure requires a later retry.
    /// </summary>
    public const string Deferred = "deferred";
    /// <summary>
    /// The owner disabled lookup.
    /// </summary>
    public const string Disabled = "disabled";
    /// <summary>
    /// The service needs a valid application or owner key.
    /// </summary>
    public const string KeyRequired = "key_required";
    /// <summary>
    /// The service rejected this fingerprint request permanently.
    /// </summary>
    public const string InvalidRequest = "invalid_request";
    /// <summary>
    /// This build lacks a usable application credential.
    /// </summary>
    public const string UnavailableInBuild = "application_key_unavailable";
}
