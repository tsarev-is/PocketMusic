#if DEBUG
using System.Globalization;
using Android.Content;
using Com.Pocketmusic.Playback;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;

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
            if (intent.GetBooleanExtra("pm.pin-widget", false) && MainActivity.Current is { } activity)
            {
                intent.RemoveExtra("pm.pin-widget");
                activity.Window?.DecorView?.Post(() => Widget.PlaybackWidgetProvider.RequestPin(activity));
            }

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

            // A long queue for the drag and scroll checks: the published tracks repeated to the asked length.
            if (intent.GetIntExtra("pm.long-queue", 0) is > 0 and var length)
            {
                var database = services.GetRequiredService<LibraryDatabase>();
                using var connection = database.OpenConnection();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT DISTINCT track_id FROM v_track_playable_file ORDER BY track_id";
                var published = new List<long>();
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                        published.Add(reader.GetInt64(0));
                }

                if (published.Count > 0)
                {
                    var ids = Enumerable.Range(0, length).Select(i => published[i % published.Count]).ToArray();
                    await transport.PlayContext(new(new("tracks"), ids, 0));
                    log.LogInformation("Debug queue of {Length} tracks", length);
                }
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

            // Browses the tree as Android Auto does: --es pm.car AndroidAuto|Stranger [--es pm.car-query test]; the answer is under PM_CAR.
            if (intent.GetStringExtra("pm.car") is { } kind)
            {
                using var hints = new global::Android.OS.Bundle();
                hints.PutString(LibraryCallback.DebugKind, kind);
                CarProbe.Run(global::Android.App.Application.Context, PlaybackService.JavaName, hints, intent.GetStringExtra("pm.car-query"));
            }

            if (intent.GetStringExtra("debug") is { Length: > 0 } debugCommand)
            {
                await HandleJournalDebugAsync(services, transport, debugCommand.Trim());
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

    private static async Task HandleJournalDebugAsync(
        IServiceProvider services,
        MediaControllerPlaybackService transport,
        string command)
    {
        const string JournalTag = "PM_JOURNAL";
        var journal = services.GetRequiredService<ListeningJournal>();
        var resumeStore = services.GetRequiredService<ResumePointStore>();

        if (string.Equals(command, "dump-journal", StringComparison.OrdinalIgnoreCase))
        {
            await journal.RecoverAsync();
            await transport.DebugJournalCheckPause();
            await journal.FlushAsync();
            await resumeStore.FlushAsync();

            var events = await services.GetRequiredService<PlayEventRepository>().GetRecentAsync(20);
            var points = await services.GetRequiredService<ResumePointRepository>().ListRecentAsync();
            foreach (var line in JournalDumpFormatter.Format(events, points))
            {
                global::Android.Util.Log.Info(JournalTag, line);
            }

            return;
        }

        if (command.StartsWith("journal-thresholds", StringComparison.OrdinalIgnoreCase))
        {
            var arg = command["journal-thresholds".Length..].Trim();
            var tuning = services.GetRequiredService<JournalTuning>();
            if (arg.Length == 0 || string.Equals(arg, "default", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "reset", StringComparison.OrdinalIgnoreCase))
            {
                tuning.ResetDefaults();
            }
            else if (double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
            {
                var threshold = TimeSpan.FromSeconds(seconds);
                tuning.LongPauseThreshold = threshold;
                tuning.SessionTimeout = threshold;
            }

            await transport.DebugJournalCheckPause();
            global::Android.Util.Log.Info(
                JournalTag,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"thresholds long_pause_s={tuning.LongPauseThreshold.TotalSeconds:0.#} session_s={tuning.SessionTimeout.TotalSeconds:0.#}"));
            return;
        }

        if (command.StartsWith("favorite ", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(command["favorite ".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var likedTrack))
        {
            var result = await services.GetRequiredService<IFavoritesService>().AddAsync(likedTrack, PlaybackSurfaces.NowPlaying);
            global::Android.Util.Log.Info(JournalTag, $"favorite track={likedTrack} favorite={result.IsFavorite} changed={result.Changed}");
            return;
        }

        if (string.Equals(command, "dump-favorites", StringComparison.OrdinalIgnoreCase))
        {
            var favorites = services.GetRequiredService<IFavoritesService>();
            await favorites.EnsureLoadedAsync();
            var rows = await favorites.GetFavoriteTracksAsync();
            global::Android.Util.Log.Info(JournalTag, $"favorites count={rows.Count}");
            foreach (var row in rows)
            {
                global::Android.Util.Log.Info(
                    JournalTag,
                    $"favorite track={row.Track.Id} liked_at={row.LikedAtUtc} surface={row.Surface} in_memory={favorites.IsTrackFavorite(row.Track.Id)}");
            }

            return;
        }

        if (command.StartsWith("continue ", StringComparison.OrdinalIgnoreCase))
        {
            var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                var type = JournalCodes.ParseResumeObjectType(parts[1].ToLowerInvariant());
                var id = parts.Length >= 3 && long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : 0;
                var ok = await services.GetRequiredService<IContinueProvider>().ResumeAsync(new ContinueObjectRef(type, id));
                global::Android.Util.Log.Info(JournalTag, $"continue type={type.ToCode()} id={id} ok={ok}");
            }
        }
    }
}
#endif
