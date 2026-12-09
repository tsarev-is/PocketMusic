#if DEBUG
using Android.Content;
using Com.Pocketmusic.Playback;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Playback;

namespace PocketMusic.Android.Playback;

internal static class PlaybackDebug
{
    public static void Handle(Intent? intent)
    {
        if (intent is null)
            return;
        _ = Run(intent);
    }

    private static async Task Run(Intent intent)
    {
        var services = MainApplication.Services;
        var log = services.GetRequiredService<ILogger<PlaybackService>>();
        try
        {
            if (intent.GetStringExtra("selftest") == "replaygain")
                log.LogInformation("RG_SELFTEST {Result}", ReplayGainAudioProcessor.SelfTest());

            var transport = services.GetRequiredService<MediaControllerPlaybackService>();
            if (Enum.TryParse<LoudnessMode>(intent.GetStringExtra("pm.loudness"), ignoreCase: true, out var loudness))
                await transport.SetLoudness(loudness);
            if (intent.GetStringExtra("pm.capture") is { } capture)
                await transport.DebugCapture(capture);
            if (Enum.TryParse<RepeatMode>(intent.GetStringExtra("pm.repeat"), ignoreCase: true, out var repeat))
                await transport.DebugRepeat(repeat);

            if (intent.GetStringExtra("pm.play-path") is { } path)
            {
                await transport.Rescan();
                var database = services.GetRequiredService<LibraryDatabase>();
                using var connection = database.OpenConnection();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT track_id FROM v_track_playable_file WHERE path = $path";
                using var mediaFile = new Java.IO.File(path);
                command.Parameters.AddWithValue("$path", mediaFile.CanonicalPath ?? path);
                if (command.ExecuteScalar() is long trackId)
                    await PlayTrack(transport, services.GetRequiredService<LibraryQueries>(), trackId);
                else
                    log.LogWarning("No published track for debug path {Path}", path);
            }

            if (intent.HasExtra("pm.shuffle"))
                await transport.SetShuffle(intent.GetBooleanExtra("pm.shuffle", false));
            if (intent.GetIntExtra("pm.seek-ms", -1) is >= 0 and var positionMs)
                await transport.SeekTo(positionMs);
            if (intent.GetBooleanExtra("pm.rescan", false))
                await transport.Rescan();
            if (intent.GetBooleanExtra("pm.play", false))
                await transport.Play();
            if (intent.GetBooleanExtra("pm.pause", false))
                await transport.Pause();
            if (intent.GetBooleanExtra("pm.close", false))
                MainActivity.Current?.FinishAndRemoveTask();

            if (intent.GetIntExtra("pm.sleep-seconds", 0) is > 0 and var seconds)
                await transport.DebugTimer(seconds);
            if (intent.GetBooleanExtra("pm.sleep-track", false))
                await transport.SetSleepTimer(SleepChoice.EndOfTrack);
            if (intent.GetBooleanExtra("pm.output-switcher", false))
                await transport.ShowOutputSwitcher();
            if (intent.GetBooleanExtra("pm.dump-playback", false))
            {
                var store = services.GetRequiredService<IPlaybackSnapshotStore>();
                var snapshot = await store.ReadAsync();
                var tracks = await services.GetRequiredService<LibraryDatabase>().ReadAsync(connection =>
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = "SELECT count(*) FROM track";
                    return (long)command.ExecuteScalar()!;
                });
                log.LogInformation("PM_PLAYBACK queue={Queue} tracks={Tracks} current={Current} position={Position} repeat={Repeat} shuffle={Shuffle} timer={Timer}",
                    snapshot.Queue.Entries.Length, tracks, snapshot.Queue.Current?.TrackId, snapshot.PositionMs,
                    snapshot.Queue.Repeat, snapshot.Queue.Shuffle, transport.State.Sleep.Choice);
            }
        }
        catch (Exception exception)
        {
            log.LogError(exception, "Playback debug command failed");
        }
    }

    private static async Task PlayTrack(IPlaybackService transport, LibraryQueries library, long id)
    {
        if (await library.GetTrackAsync(id) is { ReleaseId: { } release, Album: var title })
        {
            var album = await library.GetReleaseTracksAsync(release);
            var ids = album.Select(track => track.Id).ToArray();
            var index = Array.IndexOf(ids, id);
            if (index >= 0)
            {
                await transport.PlayContext(new(new("album", release.ToString(), title), ids, index));
                return;
            }
        }

        await transport.PlayContext(new(new("tracks"), [id]));
    }
}
#endif
