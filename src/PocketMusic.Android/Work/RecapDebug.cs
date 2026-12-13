#if DEBUG
using Android.Content;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Recommendations.Recaps;

namespace PocketMusic.Android.Work;

/// <summary>
/// Debug builds only: <c>adb shell am start -n com.pocketmusic/... --ez pm.recap-measure true</c> counts this year until today without saving it
/// and writes the time to the log.
/// </summary>
internal static class RecapDebug
{
    private const string Extra = "pm.recap-measure";

    /// <summary>
    /// Runs the measurement when the intent asks for it.
    /// </summary>
    /// <param name="intent">
    /// The intent that started or came to the activity.
    /// </param>
    public static void Handle(Intent? intent)
    {
        if (intent?.GetBooleanExtra(Extra, false) != true)
        {
            return;
        }

        intent.RemoveExtra(Extra);
        var services = MainApplication.Services;
        _ = Task.Run(async () =>
        {
            try
            {
                await services.GetRequiredService<RecapService>().MeasureYearAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                services.GetRequiredService<ILogger<RecapService>>().LogWarning(exception, "The year could not be measured.");
            }
        });
    }
}
#endif
