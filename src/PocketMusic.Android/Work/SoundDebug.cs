#if DEBUG || SOUND_MEASURE
using Android.Content;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Android.Work;

/// <summary>
/// Debug builds and builds with <c>-p:SoundMeasure=true</c> only: <c>adb shell am start -n com.pocketmusic/... --ei pm.sound-measure 200</c> times the
/// sound analysis on that many tracks of the collection and writes the stages to the log, for all tracks and for each format.
/// <c>--es pm.sound-mode whole</c> times the first analysis of a track, which decodes the whole file; <c>compare</c> also compares the vector of
/// the windows with the one of the whole file.
/// </summary>
internal static class SoundDebug
{
    private const string Tracks = "pm.sound-measure", Mode = "pm.sound-mode";
    private static int s_running;

    /// <summary>
    /// Runs the measurement when the intent asks for it.
    /// </summary>
    /// <param name="intent">
    /// The intent that started or came to the activity.
    /// </param>
    public static void Handle(Intent? intent)
    {
        if (intent?.GetIntExtra(Tracks, 0) is not (> 0 and var tracks)) return;
        var mode = intent.GetStringExtra(Mode) switch
        {
            "whole" => SoundMeasureMode.Whole,
            "compare" => SoundMeasureMode.Compare,
            _ => SoundMeasureMode.Windows,
        };
        // The activity may be created again with the same intent.
        intent.RemoveExtra(Tracks);
        if (Interlocked.Exchange(ref s_running, 1) != 0) return;
        var services = MainApplication.Services;
        _ = Task.Run(async () =>
        {
            try
            {
                await services.GetRequiredService<LibraryDbWriter>().Ready.ConfigureAwait(false);
                await services.GetRequiredService<SoundMeasure>().RunAsync(tracks, mode, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                services.GetRequiredService<ILogger<SoundMeasure>>().LogWarning("The sound analysis could not be measured ({ErrorType}).", exception.GetType().Name);
            }
            finally
            {
                Interlocked.Exchange(ref s_running, 0);
            }
        });
    }
}
#endif
