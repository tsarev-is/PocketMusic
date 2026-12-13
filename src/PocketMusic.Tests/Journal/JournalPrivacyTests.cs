using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Journal;

/// <summary>
/// Architectural and diagnostic-log privacy tests for <c>Playback/Journal</c>, <c>Library/Favorites</c>,
/// <c>Recommendations/Signals</c> and the Bluetooth permission boundary.
/// </summary>
public sealed class JournalPrivacyTests
{
    private static readonly string[] TargetNamespaces =
    [
        "PocketMusic.Core.Playback.Journal",
        "PocketMusic.Core.Library.Favorites",
        "PocketMusic.Core.Recommendations.Signals",
    ];

    [Test]
    public void JournalFavoritesAndSignalsTypes_NeverReferenceSystemNet()
    {
        var assembly = typeof(ListeningJournal).Assembly;
        var allTypes = assembly.GetTypes();

        foreach (var ns in TargetNamespaces)
        {
            var matching = allTypes.Where(t => IsInNamespaceOrNestedUnder(t, ns)).ToList();
            Assert.That(matching, Is.Not.Empty, $"Expected types in namespace {ns}.");

            var forbidden = new List<string>();
            foreach (var type in matching)
            {
                CollectSystemNetReferences(type, forbidden);
            }

            Assert.That(forbidden, Is.Empty, $"Types in {ns} must not reference System.Net.*: {string.Join(", ", forbidden)}");
        }
    }

    [Test]
    public void MonitoringTheJournalRouteNeverRequestsBluetoothAccess()
    {
        // Only the explicit car mode setting may request access. Service startup and route changes must work without it.
        var playback = RepositoryPaths.File("src", "PocketMusic.Android", "Playback");
        foreach (var file in new[] { "AudioOutputMonitor.cs", "PlaybackService.cs" })
        {
            var source = File.ReadAllText(Path.Combine(playback, file));
            Assert.That(source, Does.Not.Contain("RequestPermissions(").And.Not.Contain(".RequestAsync("), file);
        }
    }

    [TestCase(OutputKind.Bluetooth)]
    [TestCase(OutputKind.Car)]
    public async Task RecordedListeningScenario_NeverLogsTrackIdsTrackTitlesAlbumTitlesOrDeviceNames(OutputKind output)
    {
        await using var library = await TempLibrary.CreateAsync();
        const long sentinelTrack1 = 739_182;
        const long sentinelTrack2 = 846_291;
        const long sentinelRec1 = 918_273;
        const long sentinelRec2 = 627_384;
        const long sentinelRelease = 514_233;
        const string sentinelTitle1 = "СекретныйТрекОдин";
        const string sentinelTitle2 = "СекретныйТрекДва";
        const string sentinelAlbum = "СекретныйАльбомВладельца";
        const string sentinelArtist = "СекретныйИсполнитель";
        const string sentinelBtDevice = "SecretHeadset-XM5";

        var p1 = library.Lib("Secret", "01.mp3");
        var p2 = library.Lib("Secret", "02.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(p1)!);
        await File.WriteAllBytesAsync(p1, [1, 2, 3]);
        await File.WriteAllBytesAsync(p2, [4, 5, 6]);

        await library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO artist (id, name, name_norm, sort_name) VALUES (401, @n, 'секретныйисполнитель', '0секретныйисполнитель')",
                ("@n", sentinelArtist));
            c.Execute("INSERT INTO release (id, title, title_norm, album_artist_id, disc_count, created_at) VALUES (@id, @t, 'секретныйальбомвладельца', 401, 1, 1000)",
                ("@id", sentinelRelease), ("@t", sentinelAlbum));
            c.Execute("INSERT INTO recording (id, title, duration_ms) VALUES (@r1, @t1, 180000), (@r2, @t2, 200000)",
                ("@r1", sentinelRec1), ("@t1", sentinelTitle1), ("@r2", sentinelRec2), ("@t2", sentinelTitle2));
            c.Execute("INSERT INTO recording_artist (recording_id, artist_id, role, position) VALUES (@r1, 401, 'primary', 0), (@r2, 401, 'primary', 0)",
                ("@r1", sentinelRec1), ("@r2", sentinelRec2));
            c.Execute("INSERT INTO track (id, recording_id, release_id, track_no, title_norm, added_at, state) VALUES (@id1, @r1, @rel, 1, 't1', 1000, 'active'), (@id2, @r2, @rel, 2, 't2', 1000, 'active')",
                ("@id1", sentinelTrack1), ("@r1", sentinelRec1), ("@id2", sentinelTrack2), ("@r2", sentinelRec2), ("@rel", sentinelRelease));
            c.Execute("INSERT INTO file (id, path, size, mtime, container, codec, duration_ms, publish_state, tags_read_at) VALUES (501, @p1, 3, 1, 'mp3', 'mp3', 180000, 'published', 1000), (502, @p2, 3, 1, 'mp3', 'mp3', 200000, 'published', 1000)",
                ("@p1", p1), ("@p2", p2));
            c.Execute("INSERT INTO track_file (track_id, file_id, is_primary) VALUES (@id1, 501, 1), (@id2, 502, 1)",
                ("@id1", sentinelTrack1), ("@id2", sentinelTrack2));
        });

        var privacyLog = new PrivacyInterceptingLoggerFactory();
        var eventsRepo = new PlayEventRepository(library.Writer);
        var resumeRepo = new ResumePointRepository(library.Writer);
        var feedbackRepo = new FeedbackRepository(library.Writer);

        // Leave one dangling open event so RecoverAsync() exercises startup recovery logging too!
        await eventsRepo.InsertOpenAsync(new NewPlayEvent(
            sentinelTrack1, sentinelRec1, "dangling", 1_000_000, 180, 180_000, 0,
            PlaybackSurfaces.Album, sentinelRelease.ToString(CultureInfo.InvariantCulture), "user",
            EventRoute.BtHeadphones, sentinelBtDevice, null));

        var journal = new ListeningJournal(eventsRepo, library.Time, privacyLog.CreateLogger<ListeningJournal>());
        await journal.RecoverAsync();

        var resumeStore = new ResumePointStore(resumeRepo, library.Time, privacyLog.CreateLogger<ResumePointStore>());
        var snapshotStore = new PlaybackSnapshotStore(library.Writer, library.Time, privacyLog.CreateLogger<PlaybackSnapshotStore>());
        var catalogue = new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, new Core.Platform.LocalFileSystem());
        var player = new SimplePlayer();
        var coordinator = new PlaybackCoordinator(
            player,
            catalogue,
            playlists: null,
            snapshotStore,
            library.Time,
            privacyLog.CreateLogger<PlaybackCoordinator>(),
            journal: journal,
            resumePoints: resumeStore);

        var favorites = new FavoritesService(library.Writer, new ReactionSignalService(feedbackRepo, library.Time), library.Events);
        using var continueService = new ContinueService(
            library.Database,
            resumeRepo,
            resumeStore,
            library.Events,
            new DatabaseContinuePlaylistSource(library.Database),
            catalogue,
            new NoOpPlaybackService(coordinator, privacyLog.CreateLogger("PocketMusic.Android.Playback.MediaControllerPlaybackService")),
            privacyLog.CreateLogger<ContinueService>());

        var transport = new NoOpPlaybackService(coordinator, privacyLog.CreateLogger("PocketMusic.Android.Playback.MediaControllerPlaybackService"));

        // Exercise full listening session: Bluetooth route, PlayContext, Play tap, ticks, 5s checkpoints, seek, skip, long pause, Continue, Favorites.
        coordinator.SetOutput(new OutputDevice(output, sentinelBtDevice));
        await transport.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Album, sentinelRelease.ToString(CultureInfo.InvariantCulture), sentinelAlbum),
            [sentinelTrack1, sentinelTrack2],
            StartIndex: 0));
        await transport.Play();

        for (var sec = 1; sec <= 15; sec++)
        {
            library.Time.Advance(TimeSpan.FromSeconds(1));
            player.PositionMs = sec * 1_000L;
            coordinator.Tick();
        }

        coordinator.SeekTo(5_000);
        coordinator.Next();
        for (var sec = 1; sec <= 10; sec++)
        {
            library.Time.Advance(TimeSpan.FromSeconds(1));
            player.PositionMs = sec * 1_000L;
            coordinator.Tick();
        }

        coordinator.Pause();
        library.Time.Advance(TimeSpan.FromMinutes(35));
        journal.CheckPauseTimeout();

        await favorites.ToggleAsync(sentinelTrack1, PlaybackSurfaces.NowPlaying);
        var removed = await favorites.RemoveAsync(sentinelTrack1);
        await favorites.UndoAsync(removed.UndoToken!.Value);

        await journal.FlushAsync();
        await resumeStore.FlushAsync();
        _ = await continueService.GetRecentAsync();
        await continueService.ResumeAsync(new ContinueObjectRef(ResumeObjectType.Album, sentinelRelease));
        await journal.FlushAsync();
        await resumeStore.FlushAsync();

        string[] forbiddenSecrets =
        [
            sentinelTrack1.ToString(CultureInfo.InvariantCulture),
            sentinelTrack2.ToString(CultureInfo.InvariantCulture),
            sentinelRec1.ToString(CultureInfo.InvariantCulture),
            sentinelRec2.ToString(CultureInfo.InvariantCulture),
            sentinelRelease.ToString(CultureInfo.InvariantCulture),
            sentinelTitle1,
            sentinelTitle2,
            sentinelAlbum,
            sentinelArtist,
            sentinelBtDevice,
        ];

        var journalEntries = privacyLog.Entries
            .Where(e => e.Category.Contains("Journal", StringComparison.OrdinalIgnoreCase)
                     || e.Category.Contains("ResumePoint", StringComparison.OrdinalIgnoreCase)
                     || e.Category.Contains("Continue", StringComparison.OrdinalIgnoreCase)
                     || e.Category.Contains("Favorites", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var perfEntries = privacyLog.Entries
            .Where(e => e.Text.Contains("PM_PERF tap", StringComparison.Ordinal))
            .ToList();

        Assert.Multiple(() =>
        {
            Assert.That(journalEntries, Is.Not.Empty, "Startup recovery of the dangling event logs the closed event counter.");
            Assert.That(perfEntries, Has.Count.GreaterThanOrEqualTo(2), "Transport Play and PlayContext diagnostic logs were exercised.");
            foreach (var entry in privacyLog.Entries)
            {
                foreach (var secret in forbiddenSecrets)
                {
                    Assert.That(entry.Text, Does.Not.Contain(secret),
                        $"Logger '{entry.Category}' leaked sensitive value '{secret}' in log entry: {entry.Text}");
                }
            }
        });

        // Also assert the Android transport source delegates Play/Context perf logging strictly through PlaybackDiagnostics without track=.
        var androidTransportSource = await File.ReadAllTextAsync(
            RepositoryPaths.File("src", "PocketMusic.Android", "Playback", "MediaControllerPlaybackService.cs"));
        Assert.Multiple(() =>
        {
            Assert.That(androidTransportSource, Does.Contain("PlaybackDiagnostics.LogPlayTap"));
            Assert.That(androidTransportSource, Does.Contain("PlaybackDiagnostics.LogContextTap"));
            Assert.That(androidTransportSource, Does.Not.Contain("track={Track}"));
        });

        favorites.Dispose();
    }

    [Test]
    public void SystemNetDetector_CatchesDirectStaticNetworkCallInMethodBodyInstructions()
    {
        var forbidden = new List<string>();
        CollectSystemNetReferences(typeof(StaticNetworkCallFixture), forbidden);

        Assert.That(forbidden, Is.Not.Empty);
        Assert.That(forbidden.Any(entry => entry.Contains("System.Net.WebUtility", StringComparison.Ordinal)), Is.True);
    }

    private static bool IsInNamespaceOrNestedUnder(Type type, string targetNamespace)
    {
        var root = type;
        while (root.DeclaringType is not null)
        {
            root = root.DeclaringType;
        }

        return root.Namespace is not null
            && (root.Namespace == targetNamespace || root.Namespace.StartsWith(targetNamespace + ".", StringComparison.Ordinal));
    }

    private static void CollectSystemNetReferences(Type type, List<string> forbidden)
    {
        const BindingFlags AllMembers = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        CheckType(type.BaseType, type.FullName!, forbidden);
        foreach (var iface in type.GetInterfaces())
        {
            CheckType(iface, type.FullName!, forbidden);
        }

        foreach (var field in type.GetFields(AllMembers))
        {
            CheckType(field.FieldType, $"{type.Name}.{field.Name}", forbidden);
        }

        foreach (var prop in type.GetProperties(AllMembers))
        {
            CheckType(prop.PropertyType, $"{type.Name}.{prop.Name}", forbidden);
        }

        foreach (var ctor in type.GetConstructors(AllMembers))
        {
            InspectMethodBase(ctor, $"{type.Name}..ctor", forbidden);
        }

        foreach (var method in type.GetMethods(AllMembers))
        {
            CheckType(method.ReturnType, $"{type.Name}.{method.Name}", forbidden);
            InspectMethodBase(method, $"{type.Name}.{method.Name}", forbidden);
        }
    }

    private static void InspectMethodBase(MethodBase method, string owner, List<string> forbidden)
    {
        foreach (var param in method.GetParameters())
        {
            CheckType(param.ParameterType, $"{owner}({param.Name})", forbidden);
        }

        var body = method.GetMethodBody();
        if (body is null)
        {
            return;
        }

        foreach (var local in body.LocalVariables)
        {
            CheckType(local.LocalType, $"{owner}[local]", forbidden);
        }

        InspectMethodInstructions(method, body.GetILAsByteArray(), owner, forbidden);
    }

    private static readonly OpCode[] SingleByteOpCodes = BuildOpCodeTable(twoByte: false);
    private static readonly OpCode[] TwoByteOpCodes = BuildOpCodeTable(twoByte: true);

    private static OpCode[] BuildOpCodeTable(bool twoByte)
    {
        var table = new OpCode[256];
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is not OpCode op)
            {
                continue;
            }

            var value = unchecked((ushort)op.Value);
            if (!twoByte && value < 0x100)
            {
                table[value] = op;
            }
            else if (twoByte && (value >> 8) == 0xFE)
            {
                table[value & 0xFF] = op;
            }
        }

        return table;
    }

    private static void InspectMethodInstructions(MethodBase method, byte[]? il, string owner, List<string> forbidden)
    {
        if (il is null || il.Length == 0)
        {
            return;
        }

        var module = method.Module;
        var typeArgs = method.DeclaringType is { IsGenericType: true } dt ? dt.GetGenericArguments() : Type.EmptyTypes;
        var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : Type.EmptyTypes;

        var offset = 0;
        while (offset < il.Length)
        {
            var code = il[offset++];
            OpCode op;
            if (code == 0xFE)
            {
                if (offset >= il.Length)
                {
                    break;
                }

                op = TwoByteOpCodes[il[offset++]];
            }
            else
            {
                op = SingleByteOpCodes[code];
            }

            switch (op.OperandType)
            {
                case OperandType.InlineNone:
                    break;

                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    offset += 1;
                    break;

                case OperandType.InlineVar:
                    offset += 2;
                    break;

                case OperandType.InlineBrTarget:
                case OperandType.InlineI:
                case OperandType.InlineSig:
                case OperandType.InlineString:
                case OperandType.ShortInlineR:
                    offset += 4;
                    break;

                case OperandType.InlineI8:
                case OperandType.InlineR:
                    offset += 8;
                    break;

                case OperandType.InlineSwitch:
                    if (offset + 4 > il.Length)
                    {
                        return;
                    }

                    var count = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(offset, 4));
                    offset += 4 + (count * 4);
                    break;

                case OperandType.InlineMethod:
                case OperandType.InlineType:
                case OperandType.InlineField:
                case OperandType.InlineTok:
                    if (offset + 4 > il.Length)
                    {
                        return;
                    }

                    var token = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(offset, 4));
                    offset += 4;
                    InspectMetadataToken(module, token, typeArgs, methodArgs, $"{owner}[IL]", forbidden);
                    break;
            }
        }
    }

    private static void InspectMetadataToken(
        Module module,
        int token,
        Type[] typeArgs,
        Type[] methodArgs,
        string context,
        List<string> forbidden)
    {
        MemberInfo? member;
        try
        {
            member = module.ResolveMember(token, typeArgs, methodArgs);
        }
        catch
        {
            return;
        }

        switch (member)
        {
            case Type resolvedType:
                CheckType(resolvedType, context, forbidden);
                break;

            case MethodBase resolvedMethod:
                CheckType(resolvedMethod.DeclaringType, context, forbidden);
                if (resolvedMethod is MethodInfo mi)
                {
                    CheckType(mi.ReturnType, context, forbidden);
                    if (mi.IsGenericMethod)
                    {
                        foreach (var arg in mi.GetGenericArguments())
                        {
                            CheckType(arg, context, forbidden);
                        }
                    }
                }

                foreach (var p in resolvedMethod.GetParameters())
                {
                    CheckType(p.ParameterType, context, forbidden);
                }

                break;

            case FieldInfo resolvedField:
                CheckType(resolvedField.DeclaringType, context, forbidden);
                CheckType(resolvedField.FieldType, context, forbidden);
                break;
        }
    }

    private static void CheckType(Type? candidate, string context, List<string> forbidden)
    {
        if (candidate is null)
        {
            return;
        }

        if (candidate.IsArray || candidate.IsByRef || candidate.IsPointer)
        {
            CheckType(candidate.GetElementType(), context, forbidden);
            return;
        }

        if (candidate.IsGenericType)
        {
            foreach (var arg in candidate.GetGenericArguments())
            {
                CheckType(arg, context, forbidden);
            }
        }

        var ns = candidate.Namespace;
        if (ns is not null && (ns == "System.Net" || ns.StartsWith("System.Net.", StringComparison.Ordinal)))
        {
            forbidden.Add($"{context} -> {candidate.FullName}");
        }
    }

    private sealed class PrivacyInterceptingLoggerFactory : ILoggerFactory
    {
        public ConcurrentQueue<(string Category, string Text)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class Logger(PrivacyInterceptingLoggerFactory owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var parts = new List<string> { formatter(state, exception) };
                if (state is IEnumerable<KeyValuePair<string, object?>> props)
                {
                    foreach (var (key, value) in props)
                    {
                        parts.Add($"{key}={value}");
                    }
                }

                if (exception is not null)
                {
                    parts.Add(exception.ToString());
                }

                owner.Entries.Enqueue((category, string.Join(" | ", parts)));
            }
        }
    }

    private sealed class SimplePlayer : IPlaybackPlayer
    {
        public List<WindowItem> Items { get; private set; } = [];

        public int CurrentIndex { get; private set; } = -1;

        public long PositionMs { get; set; }

        public long? DurationMs => 180_000;

        public bool IsPlaying { get; private set; }

        public bool WantsPlayback { get; private set; }

        public bool LoudnessAvailable => true;

        public void SetWindow(PlaybackWindow window, long positionMs)
        {
            Items = window.Items.ToList();
            CurrentIndex = window.CurrentIndex;
            PositionMs = positionMs;
        }

        public void AddItems(int index, IReadOnlyList<WindowItem> items) => Items.InsertRange(index, items);

        public void RemoveItems(int start, int end) => Items.RemoveRange(start, end - start);

        public void Seek(int index, long positionMs)
        {
            CurrentIndex = index;
            PositionMs = positionMs;
        }

        public void Pause() => IsPlaying = WantsPlayback = false;

        public void Play() => IsPlaying = WantsPlayback = Items.Count > 0;

        public void SetRepeatOne(bool enabled)
        {
        }

        public void SetPauseAtEnd(bool enabled)
        {
        }

        public void SetVolume(float volume)
        {
        }

        public void SetGains(IReadOnlyDictionary<long, LoudnessInfo> gains)
        {
        }
    }

    private static class StaticNetworkCallFixture
    {
        public static string InvokeWithoutNetworkFieldsOrLocals(string input)
        {
            return System.Net.WebUtility.UrlEncode(input);
        }
    }

    private sealed class NoOpPlaybackService(PlaybackCoordinator coordinator, ILogger? transportLogger = null) : IPlaybackService
    {
        public PlaybackState State => coordinator.State;

        public long PositionMs => coordinator.PositionMs;

        public event EventHandler<PlaybackState>? StateChanged
        {
            add => coordinator.StateChanged += value;
            remove => coordinator.StateChanged -= value;
        }

        public event EventHandler<PlaybackMessage>? Message
        {
            add => coordinator.Message += value;
            remove => coordinator.Message -= value;
        }

        public Task PlayContext(QueueContext context)
        {
            if (transportLogger is not null)
            {
                PlaybackDiagnostics.LogContextTap(transportLogger, 1_234, context.TrackIds.Count);
            }

            coordinator.PlayContext(context);
            return Task.CompletedTask;
        }

        public Task ReplaceQueue(QueueContext context) => Task.CompletedTask;
        public Task PlayNext(IReadOnlyList<long> trackIds, string? title = null) => Task.CompletedTask;
        public Task AddToEnd(IReadOnlyList<long> trackIds) => Task.CompletedTask;
        public Task Remove(long entryId) => Task.CompletedTask;
        public Task MoveUp(long entryId) => Task.CompletedTask;
        public Task MoveDown(long entryId) => Task.CompletedTask;
        public Task Move(long entryId, int upcomingIndex) => Task.CompletedTask;
        public Task Refill(QueueRefill refill) => Task.CompletedTask;
        public Task SetAutoplay(bool enabled) => Task.CompletedTask;
        public Task Clear() => Task.CompletedTask;
        public Task JumpTo(long entryId) => Task.CompletedTask;
        public Task Next() => Task.CompletedTask;

        public Task SkipForReaction(long entryId) => Task.CompletedTask;
        public Task Previous() => Task.CompletedTask;
        public Task SeekTo(long positionMs) => Task.CompletedTask;
        public Task Play()
        {
            if (transportLogger is not null)
            {
                PlaybackDiagnostics.LogPlayTap(transportLogger, 1_250);
            }

            coordinator.Play();
            return Task.CompletedTask;
        }
        public Task Pause() => Task.CompletedTask;
        public Task SetShuffle(bool enabled) => Task.CompletedTask;
        public Task CycleRepeat() => Task.CompletedTask;
        public Task SetLoudness(LoudnessMode mode, double preampDb = 0) => Task.CompletedTask;
        public Task SetSleepTimer(SleepChoice choice) => Task.CompletedTask;
        public Task CancelSleepTimer() => Task.CompletedTask;
        public Task ShowOutputSwitcher() => Task.CompletedTask;
        public Task Undo(Guid token) => Task.CompletedTask;
        public Task SaveQueueAsPlaylist(string name) => Task.CompletedTask;
        public Task Rescan() => Task.CompletedTask;
    }
}
