namespace PocketMusic.Core.Platform;

/// <summary>
/// How a speech recognition attempt ended.
/// </summary>
public enum SpeechResult
{
    /// <summary>
    /// Text was recognised.
    /// </summary>
    Recognized,

    /// <summary>
    /// The owner did not allow the microphone.
    /// </summary>
    NoPermission,

    /// <summary>
    /// The phone has no speech recognition that works on the device for the language.
    /// </summary>
    Unavailable,

    /// <summary>
    /// Recognition ended without text.
    /// </summary>
    NothingHeard,
}

/// <summary>
/// The outcome of a recognition attempt.
/// </summary>
/// <param name="Result">
/// How it ended.
/// </param>
/// <param name="Text">
/// The recognised text for <see cref="SpeechResult.Recognized"/>; otherwise empty.
/// </param>
public readonly record struct SpeechOutcome(SpeechResult Result, string Text = "");

/// <summary>
/// Speech recognition that works on the phone only: audio never goes to a network service.
/// </summary>
public interface ISpeechInput
{
    /// <summary>
    /// Asks for the microphone if that has not been done yet, then listens until the owner stops speaking.
    /// </summary>
    /// <param name="language">
    /// BCP 47 language tag, for example <c>ru-RU</c>.
    /// </param>
    /// <param name="listening">
    /// Called when the recogniser has started and the owner can speak.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops listening.
    /// </param>
    /// <returns>
    /// The outcome.
    /// </returns>
    Task<SpeechOutcome> ListenAsync(string language, Action listening, CancellationToken cancellationToken = default);
}
