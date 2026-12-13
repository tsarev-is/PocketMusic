using Android.Content;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.NetworkTracks;

namespace PocketMusic.Android.Playback;

/// <summary>
/// <c>adb shell am start -n com.pocketmusic/... --es pm.net-start report</c> writes the p50 and p95 of each stage of the last starts of tracks
/// from the network to the log (<c>PLAY-NET-START</c>); <c>reset</c> forgets the starts, so that a series is measured alone. The report
/// holds durations only, so the command is there in every build: the check on the phone of the owner runs on a release build.
/// </summary>
internal static class NetworkStartDebug
{
    private const string Extra = "pm.net-start";

    /// <summary>
    /// Writes or resets the report when the intent asks for it.
    /// </summary>
    /// <param name="intent">
    /// The intent that started or came to the activity.
    /// </param>
    public static void Handle(Intent? intent)
    {
        if (intent?.GetStringExtra(Extra) is not { } command)
            return;
        // The activity may be created again with the same intent.
        intent.RemoveExtra(Extra);
        var services = MainApplication.Services;
        var timeline = services.GetRequiredService<NetworkStartTimeline>();
        var logger = services.GetRequiredService<ILogger<NetworkStartTimeline>>();
        if (command == "reset")
        {
            timeline.Clear();
            logger.LogInformation("{Code} reset", NetworkStartTimeline.Code);
            return;
        }

        foreach (var line in timeline.Report())
            logger.LogInformation("{Report}", line);
    }
}
