using PocketMusic.Core.Platform;
using PocketMusic.Core.Text;
using PocketMusic.ViewModels;

namespace PocketMusic.Search;

/// <summary>
/// Listens for the search field, one attempt at a time. An attempt that was stopped or has ended changes nothing any more, however late
/// the recogniser answers.
/// </summary>
/// <param name="speech">
/// The recogniser.
/// </param>
/// <param name="listening">
/// Told when the owner can speak and when the attempt is over.
/// </param>
internal sealed class VoiceSession(ISpeechInput speech, Action<bool> listening)
{
    private CancellationTokenSource? _attempt;

    /// <summary>
    /// Starts an attempt. A second touch stops the one that runs instead, also before the recogniser is ready.
    /// </summary>
    /// <returns>
    /// What came of the attempt, or <see langword="null"/> when it was stopped.
    /// </returns>
    internal async Task<SpeechOutcome?> ListenAsync()
    {
        if (_attempt is { } running)
        {
            await running.CancelAsync();
            return null;
        }

        using var attempt = _attempt = new CancellationTokenSource();
        try
        {
            var outcome = await speech.ListenAsync(TextFormat.Current.Culture.Name, () => UiThread.Run(Ready), attempt.Token);
            return attempt.IsCancellationRequested ? null : outcome;
        }
        catch (OperationCanceledException)
        {
            return attempt.IsCancellationRequested ? null : new SpeechOutcome(SpeechResult.NothingHeard);
        }
        finally
        {
            _attempt = null;
            listening(false);
        }

        void Ready()
        {
            if (_attempt == attempt && !attempt.IsCancellationRequested) listening(true);
        }
    }

    /// <summary>
    /// Stops the attempt.
    /// </summary>
    internal void Cancel() => _attempt?.Cancel();
}
