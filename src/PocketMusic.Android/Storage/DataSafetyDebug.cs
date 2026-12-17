#if DEBUG
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Android.Content;
using Android.Util;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Storage;

/// <summary>
/// Debug-only commands for the device checks of the data safety change, given as <c>--es pm.ds &lt;command&gt; --es pm.arg &lt;argument&gt;</c>
/// on the launch intent. The result goes to logcat under the tag <c>PM_DS</c>. Absent from Release builds.
/// </summary>
internal static class DataSafetyDebug
{
    private const string Tag = "PM_DS";

    public static void Handle(Intent? intent)
    {
        if (intent?.GetStringExtra("pm.ds") is not { } command)
        {
            return;
        }

        var argument = intent.GetStringExtra("pm.arg") ?? string.Empty;
        _ = Task.Run(async () =>
        {
            try
            {
                await RunAsync(command, argument).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Log.Error(Tag, $"{command} failed: {exception}");
            }
        });
    }

    /// <summary>
    /// Runs every background decode path over the files in <c>files/verify-samples</c>: the download probe, the analysis and the
    /// copy comparison. <c>parallel</c> runs the files at the same time, as the analysis job, a download and a copy check can.
    /// </summary>
    private static async Task DecodeSamplesAsync(IServiceProvider services, string argument)
    {
        var directory = Path.Combine(global::Android.App.Application.Context.FilesDir!.AbsolutePath, "verify-samples");
        var probe = services.GetRequiredService<IMediaVerifier>();
        var analyzer = services.GetRequiredService<PocketMusic.Core.Analysis.IAudioAnalyzer>();
        var copies = services.GetRequiredService<PocketMusic.Core.Analysis.ICopyAudioAnalyzer>();
        var rounds = int.TryParse(argument.Split(',').LastOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) ? count : 1;
        async Task One(string path)
        {
            var name = Path.GetFileName(path);
            async Task Step(string step, Func<string> work)
            {
                var watch = Stopwatch.StartNew();
                Log.Info(Tag, $"decode {name} {step} start tid={(global::Android.OS.Process.MyTid())}");
                string outcome;
                try { outcome = await Task.Run(work).ConfigureAwait(false); }
                catch (Exception exception) { outcome = "error " + exception.GetType().Name + ": " + exception.Message; }
                Log.Info(Tag, $"decode {name} {step} {outcome} ms={watch.ElapsedMilliseconds}");
            }
            await Step("probe", () => probe.ProbeAsync(path, CancellationToken.None).GetAwaiter().GetResult().ToString()).ConfigureAwait(false);
            await Step("analyze", () => analyzer.Analyze(path, CancellationToken.None) is var m
                ? $"durationMs={m.DurationMs} lufs={m.LoudnessLufs} profile={m.Profile}" : "").ConfigureAwait(false);
            await Step("compare", () => copies.Compare(path, path, PocketMusic.Core.Analysis.CopyComparison.WholeTrack, null, () => { }, CancellationToken.None).Alignment.Coverage.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
            await Step("opening", () => copies.CompareOpening(path, path, () => { }, CancellationToken.None)?.Alignment.Coverage.ToString(CultureInfo.InvariantCulture) ?? "none").ConfigureAwait(false);
        }
        for (var round = 0; round < rounds; round++)
        {
            var files = Directory.EnumerateFiles(directory).Order(StringComparer.Ordinal).ToArray();
            if (argument.StartsWith("parallel", StringComparison.Ordinal)) await Task.WhenAll(files.Select(One)).ConfigureAwait(false);
            else foreach (var file in files) await One(file).ConfigureAwait(false);
        }
        Log.Info(Tag, "decode-samples: done");
    }

    private static async Task RunAsync(string command, string argument)
    {
        var services = MainApplication.Services;
        switch (command)
        {
            case "verify-samples":
                var directory = Path.Combine(global::Android.App.Application.Context.FilesDir!.AbsolutePath, "verify-samples");
                foreach (var path in Directory.EnumerateFiles(directory))
                {
                    var probe = await services.GetRequiredService<IMediaVerifier>().ProbeAsync(path, CancellationToken.None).ConfigureAwait(false);
                    Log.Info(Tag, $"verify {Path.GetFileName(path)} decodes={probe.Decodes} durationMs={probe.DurationMs} code={probe.Code}");
                }
                break;
            case "exit":
                // The process ends itself, as Android records it for EXIT_SELF.
                Java.Lang.JavaSystem.Exit(int.TryParse(argument, NumberStyles.Integer, CultureInfo.InvariantCulture, out var status) ? status : 255);
                break;
            case "java-crash":
                // A Java thread dies of an exception whose cause is a DNS failure.
                var thread = new Java.Lang.Thread(() => throw new Java.Lang.IllegalStateException("Probe of the Java handler",
                    new Java.Net.UnknownHostException("probe.invalid")), "pm-java-probe");
                thread.Start();
                break;
            case "decode-samples":
                await DecodeSamplesAsync(services, argument).ConfigureAwait(false);
                break;
            case "rename-probe":
                RenameProbe(Path.Combine(services.GetRequiredService<IAppDirectories>().WorkDirectory, "rename-probe"));
                break;
            case "kdf":
                KdfTiming();
                break;
            case "cipher":
                CipherCheck();
                break;
            case "seed":
                await SeedAsync(services).ConfigureAwait(false);
                break;
            case "counts":
                await CountsAsync(services).ConfigureAwait(false);
                break;
            case "password":
                Log.Info(Tag, "password: " + services.GetRequiredService<BackupService>().SetPassword(argument, argument));
                break;
            case "unlock":
                Log.Info(Tag, "unlock: " + services.GetRequiredService<BackupService>().UnlockWithPassword(argument));
                break;
            case "private":
                Log.Info(Tag, "private: " + services.GetRequiredService<BackupService>().SetPrivateEnabled(argument == "on"));
                break;
            case "now":
                var watch = Stopwatch.StartNew();
                var result = await services.GetRequiredService<BackupService>().RunNowAsync().ConfigureAwait(false);
                Log.Info(Tag, $"now: id={result.SnapshotId} open={result.Open} private={result.Private} good={result.IsGoodPair} ms={watch.ElapsedMilliseconds}");
                break;
            case "status":
                var backups = services.GetRequiredService<BackupService>();
                foreach (var part in await backups.GetStatusAsync().ConfigureAwait(false))
                {
                    Log.Info(Tag, $"status: {part.Part} success={part.LastSuccessAt} attempt={part.LastAttemptAt} code={part.ErrorCode}");
                }

                Log.Info(Tag, $"keystate: {backups.KeyState} privateEnabled={backups.PrivateEnabled}");
                break;
            case "drop-key":
                ((AndroidDeviceKeyWrapper)services.GetRequiredService<IDeviceKeyWrapper>()).Delete();
                Log.Info(Tag, "drop-key: the Keystore key is deleted");
                break;
            case "stage":
                await StageAsync(services, argument).ConfigureAwait(false);
                break;
            case "swap":
                await SwapAsync(services, argument).ConfigureAwait(false);
                break;
            case "swap-undo":
                var undone = await services.GetRequiredService<FileSwapService>().UndoAsync(long.Parse(argument, CultureInfo.InvariantCulture))
                    .ConfigureAwait(false);
                Log.Info(Tag, $"swap-undo: {undone}");
                break;
            case "swap-reconcile":
                await services.GetRequiredService<FileSwapService>().ReconcileAsync().ConfigureAwait(false);
                Log.Info(Tag, "swap-reconcile: done");
                break;
            case "sql":
                Query(services, argument);
                break;
            case "playlist":
                // "<name>|<track ID>,<track ID>,...": a playlist made as the owner would, then the managed M3U8 export.
                var spec = argument.Split('|');
                var playlist = await services.GetRequiredService<PocketMusic.Core.Library.Ui.PlaylistService>()
                    .CreateAsync(spec[0], spec[1].Split(',').Select(id => long.Parse(id, CultureInfo.InvariantCulture)).ToArray()).ConfigureAwait(false);
                var written = await services.GetRequiredService<M3u8Exporter>()
                    .ExportAsync(services.GetRequiredService<IStorageAccess>().CollectionRoot).ConfigureAwait(false);
                Log.Info(Tag, $"playlist: id={playlist} exported files={written}");
                break;
            case "webm-check":
                await WebmCheckAsync(services).ConfigureAwait(false);
                break;
            default:
                Log.Warn(Tag, "unknown command " + command);
                break;
        }
    }

    private static void RenameProbe(string directory)
    {
        var seen = new List<string>();
        AtomicRename.Observer = seen.Add;
        try
        {
            Directory.CreateDirectory(directory);
            var source = Path.Combine(directory, "probe-source.tmp");
            var free = Path.Combine(directory, "probe-free-target.mp3");
            var taken = Path.Combine(directory, "probe-taken-target.mp3");
            File.WriteAllText(source, "new bytes");
            AtomicRename.Move(source, free);
            Log.Info(Tag, $"rename-probe free target: moved={File.Exists(free) && !File.Exists(source)} text={File.ReadAllText(free)} way=[{string.Join("; ", seen)}]");

            seen.Clear();
            File.WriteAllText(source, "bytes that must not win");
            File.WriteAllText(taken, "existing bytes");
            string outcome;
            try
            {
                AtomicRename.Move(source, taken);
                outcome = "NO EXCEPTION";
            }
            catch (IOException exception)
            {
                outcome = "IOException: " + exception.Message;
            }

            Log.Info(Tag, $"rename-probe taken target: {outcome}; destination text={File.ReadAllText(taken)}; source still there={File.Exists(source)}; way=[{string.Join("; ", seen)}]");
            File.Delete(source);
            File.Delete(free);
            File.Delete(taken);
        }
        finally
        {
            AtomicRename.Observer = null;
        }
    }

    private static void CipherCheck()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var data = System.Text.Encoding.UTF8.GetBytes("проверка шифра");
        var aad = new byte[] { 1, 2, 3 };
        Log.Info(Tag, $"cipher: AesGcm.IsSupported={AesGcm.IsSupported} registered={MainApplication.Services.GetRequiredService<IAeadCipher>().GetType().Name}");
        var javax = new JavaxAeadCipher();
        var sealedByJavax = javax.Seal(key, nonce, data, aad);
        Log.Info(Tag, $"cipher: javax seal ok, {sealedByJavax.Length} bytes");
        if (AesGcm.IsSupported)
        {
            var bcl = new BclAeadCipher();
            var sealedByBcl = bcl.Seal(key, nonce, data, aad);
            Log.Info(Tag, $"cipher: same bytes from both ciphers={sealedByBcl.AsSpan().SequenceEqual(sealedByJavax)}");
        }
    }

    private static void KdfTiming()
    {
        var parameters = Kdf.NewDefault();
        var password = System.Text.Encoding.UTF8.GetBytes("correct horse battery");
        for (var i = 0; i < 3; i++)
        {
            var watch = Stopwatch.StartNew();
            Kdf.DeriveKey(password, parameters);
            Log.Info(Tag, $"kdf run {i + 1}: {parameters.Algorithm} m={parameters.MemoryKiB} KiB t={parameters.Iterations} p={parameters.Parallelism} took {watch.ElapsedMilliseconds} ms");
        }
    }

    private static async Task SeedAsync(IServiceProvider services)
    {
        // The playlist and search tables belong to later changes: here they are made in the shape the registry expects so that
        // the backup and restore checks have rows of every class. History and ♥ come from the listening journal itself.
        var writer = services.GetRequiredService<LibraryDbWriter>();
        await writer.ExecuteAsync(connection =>
        {
            Exec(connection, "CREATE TABLE IF NOT EXISTS playlist (id INTEGER PRIMARY KEY, name TEXT NOT NULL, name_norm TEXT, kind TEXT NOT NULL DEFAULT 'manual', created_at INTEGER)");
            Exec(connection, "CREATE TABLE IF NOT EXISTS playlist_item (playlist_id INTEGER NOT NULL, pos INTEGER NOT NULL, track_id INTEGER NOT NULL, added_at INTEGER, PRIMARY KEY (playlist_id, pos))");
            Exec(connection, "CREATE TABLE IF NOT EXISTS search_history (id INTEGER PRIMARY KEY, query TEXT NOT NULL, at INTEGER)");
            if (Count(connection, "SELECT COUNT(*) FROM playlist") > 0)
            {
                return;
            }

            var tracks = Ids(connection, "SELECT id FROM track ORDER BY id LIMIT 3");
            Exec(connection, "INSERT INTO playlist (id, name, name_norm, kind, created_at) VALUES (1, 'Дорога: в путь', 'дорога: в путь', 'manual', 1)");
            Exec(connection, "INSERT INTO playlist (id, name, name_norm, kind, created_at) VALUES (2, 'Подборка дня', 'подборка дня', 'generated', 1)");
            var position = 1;
            foreach (var id in tracks)
            {
                Exec(connection, "INSERT INTO playlist_item (playlist_id, pos, track_id, added_at) VALUES (1, @p, @t, 1)", ("@p", position++), ("@t", id));
                Exec(connection, "INSERT INTO playlist_item (playlist_id, pos, track_id, added_at) VALUES (2, @p, @t, 1)", ("@p", position++), ("@t", id));
            }

            Exec(connection, "INSERT INTO search_history (query, at) VALUES ('секретный запрос', 1)");
        }).ConfigureAwait(false);
        Log.Info(Tag, "seed: done");
    }

    private static async Task CountsAsync(IServiceProvider services)
    {
        var database = services.GetRequiredService<LibraryDatabase>();
        var counts = database.Read(connection =>
        {
            var tables = Names(connection);
            return tables.Select(t => $"{t}={Count(connection, $"SELECT COUNT(*) FROM \"{t}\"")}").ToList();
        });
        Log.Info(Tag, "counts: " + string.Join(" ", counts));
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static async Task StageAsync(IServiceProvider services, string argument)
    {
        // "<path>|<seconds>": the file is copied to the staging folder (as a content:// import would), and the publication starts
        // after the delay, so that the system can be asked to trim caches in between.
        var parts = argument.Split('|');
        var directories = services.GetRequiredService<IAppDirectories>();
        var folder = Path.Combine(directories.StagingDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var staged = Path.Combine(folder, Path.GetFileName(parts[0]));
        services.GetRequiredService<IPublishFileSystem>().Copy(parts[0], staged, null, CancellationToken.None);
        Log.Info(Tag, $"stage: staged {staged} ({new FileInfo(staged).Length} bytes)");
        if (parts.Length > 1 && int.TryParse(parts[1], out var seconds))
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds)).ConfigureAwait(false);
        }

        Log.Info(Tag, $"stage: before publishing the staged file exists={File.Exists(staged)}");
        var result = await services.GetRequiredService<IPublishRequests>().PublishAsync(new PublishRequest(PublishKind.Share, staged, Staging: true)).ConfigureAwait(false);
        Log.Info(Tag, $"stage: outcome={result.Outcome} track={result.TrackId} code={result.ErrorCode} path={result.TargetPath} staging folder exists afterwards={Directory.Exists(folder)}");
    }

    private static async Task SwapAsync(IServiceProvider services, string argument)
    {
        // "<track ID>|<path of the new copy>[|review]": the copy is put in private staging, as a verified candidate would be, and
        // the track is replaced through the logical journal.
        var parts = argument.Split('|');
        var track = long.Parse(parts[0], CultureInfo.InvariantCulture);
        var swaps = services.GetRequiredService<FileSwapService>();
        var files = services.GetRequiredService<IPublishFileSystem>();
        var folder = Path.Combine(services.GetRequiredService<IAppDirectories>().StagingDirectory, "swap-" + Guid.NewGuid().ToString("N"));
        files.CreateDirectory(folder);
        var staged = Path.Combine(folder, Path.GetFileName(parts[1]));
        files.Copy(parts[1], staged, null, CancellationToken.None);
        if (await swaps.GetVersionAsync(track).ConfigureAwait(false) is not { } version)
        {
            Log.Warn(Tag, $"swap: track {track} has no current version");
            return;
        }

        Log.Info(Tag, $"swap: track {track} expected file {version.FileId}, staged {staged}");
        var result = await swaps.ReplaceAsync(new(FileSwapKind.Manual, [new(track, version, staged, parts.Length > 2 && parts[2] == "review")]))
            .ConfigureAwait(false);
        Log.Info(Tag, $"swap: {result}");
    }

    private static void Query(IServiceProvider services, string sql)
    {
        var rows = services.GetRequiredService<LibraryDatabase>().Read(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            var result = new List<string>();
            while (reader.Read())
            {
                result.Add(string.Join(" | ", Enumerable.Range(0, reader.FieldCount)
                    .Select(i => reader.IsDBNull(i) ? "NULL" : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
            }

            return result;
        });
        Log.Info(Tag, $"sql: {rows.Count} rows");
        foreach (var row in rows)
        {
            Log.Info(Tag, "sql: " + row);
        }
    }

    private static async Task WebmCheckAsync(IServiceProvider services)
    {
        // Runs the one-time check of downloaded WebM copies again, as after an upgrade, without waiting for the batch scheduler.
        await services.GetRequiredService<LibraryDbWriter>().ExecuteAsync(connection =>
            Exec(connection, "DELETE FROM app_state WHERE key='downloads.webm-index-check-completed'")).ConfigureAwait(false);
        var work = services.GetServices<IMaintenanceWork>().Single(w => w.Name == "webm-download-check");
        long? after = null;
        while (await work.NextAsync(after, 50, CancellationToken.None).ConfigureAwait(false) is { Count: > 0 } batch)
        {
            foreach (var item in batch)
            {
                await work.ProcessAsync(item, CancellationToken.None).ConfigureAwait(false);
                Log.Info(Tag, $"webm-check: file {item} checked");
                after = item;
            }
        }

        Log.Info(Tag, "webm-check: done");
    }

    private static void Exec(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        command.ExecuteNonQuery();
    }

    private static long Count(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static List<long> Ids(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var result = new List<long>();
        while (reader.Read())
        {
            result.Add(reader.GetInt64(0));
        }

        return result;
    }

    private static List<string> Names(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE '%_fts%' ORDER BY name";
        using var reader = command.ExecuteReader();
        var result = new List<string>();
        while (reader.Read())
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }
}
#endif
