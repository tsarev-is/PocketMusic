using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Speech;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Search;

/// <summary>
/// Speech recognition that runs on the phone only: <c>createOnDeviceSpeechRecognizer</c>, never the
/// cloud recogniser, and no language model is downloaded from the app. The microphone is requested at the first touch of the button.
/// </summary>
internal sealed class AndroidSpeechInput(ILogger<AndroidSpeechInput> logger, IAppSettings settings) : ISpeechInput
{
    internal const int PermissionRequest = 10474;
    private const string Microphone = "android.permission.RECORD_AUDIO";

    private const string AskedKey = "search.microphone_asked";

    private TaskCompletionSource<bool>? _permission;
    private CancellationTokenSource? _attempt;

    /// <inheritdoc />
    public async Task<SpeechOutcome> ListenAsync(string language, Action listening, CancellationToken cancellationToken = default)
    {
        if (MainActivity.Current is not { } activity)
        {
            return new SpeechOutcome(SpeechResult.Unavailable);
        }

        // One attempt at a time, from the first touch to the end; the activity leaving the foreground cancels it too.
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _attempt = attempt;
        try
        {
            if (!await EnsurePermissionAsync(activity, attempt.Token).ConfigureAwait(true))
            {
                return new SpeechOutcome(SpeechResult.NoPermission);
            }

            return await Dispatcher.UIThread.InvokeAsync(() => RecogniseAsync(activity, language, listening, attempt.Token));
        }
        finally
        {
            _attempt = null;
        }
    }

    /// <summary>
    /// Stops the attempt that waits for the permission or listens (the activity left the foreground).
    /// </summary>
    internal void CancelAttempt() => _attempt?.Cancel();

    /// <summary>
    /// Passes the answer of the system dialog on.
    /// </summary>
    /// <param name="granted">
    /// <see langword="true"/> when the owner allowed the microphone.
    /// </param>
    internal void CompletePermission(bool granted) => _permission?.TrySetResult(granted);

    private async Task<bool> EnsurePermissionAsync(Context activity, CancellationToken cancellationToken)
    {
        // The grant is read at every touch: the owner may have changed it in the system settings.
        if (activity.CheckSelfPermission(Microphone) == Permission.Granted)
        {
            return true;
        }

        // The dialog is shown once, at the first touch; after a refusal the owner is told and gets the keyboard.
        if (settings.Get(AskedKey) == "1" || _permission is not null || MainActivity.Current is not { } current)
        {
            return false;
        }

        settings.Set(AskedKey, "1");
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _permission = result;
        try
        {
            current.RequestPermissions([Microphone], PermissionRequest);
            return await result.Task.WaitAsync(cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            _permission = null;
        }
    }

    private async Task<SpeechOutcome> RecogniseAsync(Context context, string language, Action listening, CancellationToken cancellationToken)
    {
        if (!SpeechRecognizer.IsOnDeviceRecognitionAvailable(context))
        {
            return new SpeechOutcome(SpeechResult.Unavailable);
        }

        using var intent = new Intent(RecognizerIntent.ActionRecognizeSpeech);
        intent.PutExtra(RecognizerIntent.ExtraLanguageModel, RecognizerIntent.LanguageModelFreeForm);
        intent.PutExtra(RecognizerIntent.ExtraLanguage, language);
        intent.PutExtra(RecognizerIntent.ExtraPreferOffline, true);
        intent.PutExtra(RecognizerIntent.ExtraPartialResults, false);
        var recognizer = SpeechRecognizer.CreateOnDeviceSpeechRecognizer(context);
        try
        {
            if (!await IsInstalledAsync(context, recognizer, intent, language, cancellationToken).ConfigureAwait(true))
            {
                return new SpeechOutcome(SpeechResult.Unavailable);
            }

            var result = new TaskCompletionSource<SpeechOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            recognizer.SetRecognitionListener(new Listener(listening, result, logger));
            using var registration = cancellationToken.Register(() => Dispatcher.UIThread.Post(() =>
            {
                // After an answer the recogniser may be destroyed already.
                if (result.TrySetResult(new SpeechOutcome(SpeechResult.NothingHeard)))
                {
                    recognizer.Cancel();
                }
            }));
            recognizer.StartListening(intent);
            return await result.Task.ConfigureAwait(true);
        }
        finally
        {
            recognizer.Destroy();
            recognizer.Dispose();
        }
    }

    // The language must be installed already: nothing is downloaded from the app.
    private static async Task<bool> IsInstalledAsync(Context context, SpeechRecognizer recognizer, Intent intent, string language, CancellationToken cancellationToken)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        recognizer.CheckRecognitionSupport(intent, context.MainExecutor!, new SupportCallback(answer, language));
        return await answer.Task.WaitAsync(cancellationToken).ConfigureAwait(true);
    }

    private sealed class SupportCallback(TaskCompletionSource<bool> answer, string language) : Java.Lang.Object, IRecognitionSupportCallback
    {
        public void OnError(int error) => answer.TrySetResult(false);

        public void OnSupportResult(RecognitionSupport recognitionSupport)
        {
            var installed = recognitionSupport.InstalledOnDeviceLanguages ?? [];
            answer.TrySetResult(installed.Any(l => string.Equals(l, language, StringComparison.OrdinalIgnoreCase)));
        }
    }

    private sealed class Listener(Action listening, TaskCompletionSource<SpeechOutcome> result, ILogger logger) : Java.Lang.Object, IRecognitionListener
    {
        public void OnReadyForSpeech(Bundle? @params) => listening();

        public void OnResults(Bundle? results)
        {
            var texts = results?.GetStringArrayList(SpeechRecognizer.ResultsRecognition);
            var text = texts?.FirstOrDefault();
            result.TrySetResult(string.IsNullOrWhiteSpace(text)
                ? new SpeechOutcome(SpeechResult.NothingHeard)
                : new SpeechOutcome(SpeechResult.Recognized, text));
        }

        public void OnError([global::Android.Runtime.GeneratedEnum] SpeechRecognizerError error)
        {
            logger.LogInformation("Speech recognition ended with {Error}.", error);
            result.TrySetResult(error switch
            {
                SpeechRecognizerError.InsufficientPermissions => new SpeechOutcome(SpeechResult.NoPermission),
                SpeechRecognizerError.LanguageNotSupported or SpeechRecognizerError.LanguageUnavailable
                    or SpeechRecognizerError.ServerDisconnected or SpeechRecognizerError.Network
                    or SpeechRecognizerError.NetworkTimeout or SpeechRecognizerError.Server => new SpeechOutcome(SpeechResult.Unavailable),
                _ => new SpeechOutcome(SpeechResult.NothingHeard),
            });
        }

        public void OnBeginningOfSpeech()
        {
        }

        public void OnBufferReceived(byte[]? buffer)
        {
        }

        public void OnEndOfSpeech()
        {
        }

        public void OnEvent(int eventType, Bundle? @params)
        {
        }

        public void OnPartialResults(Bundle? partialResults)
        {
        }

        public void OnRmsChanged(float rmsdB)
        {
        }
    }
}
