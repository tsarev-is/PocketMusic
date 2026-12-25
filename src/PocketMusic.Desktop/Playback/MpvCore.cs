using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using PocketMusic.Core.NetworkTracks;

namespace PocketMusic.Desktop.Playback;

/// <summary>
/// The player over the client interface of libmpv, which the system provides: the library is looked for when the first player is made.
/// </summary>
internal sealed unsafe partial class MpvCore : IMpvCore
{
    private const string Library = "mpv";
    private const int FormatFlag = 3;
    private const int FormatInt64 = 4;
    private const int FormatDouble = 5;
    private const ulong PositionId = 1;
    private const ulong DurationId = 2;
    private const ulong WaitId = 3;

    // The addresses of the tracks outside the collection.
    private static readonly string TrackScheme = NetworkTrackIds.UriPrefix[..NetworkTrackIds.UriPrefix.IndexOf(':')];

    private readonly TimeProvider _clock;
    private readonly Func<string, NetworkSource?>? _streams;
    // A position that stands still for so long is no sound.
    private static readonly TimeSpan Still = TimeSpan.FromMilliseconds(700);

    // The open streams, and whether they are tracks outside the collection.
    private readonly ConcurrentDictionary<NetworkSource, bool> _open = new();
    private readonly ConcurrentDictionary<NetworkSource, string> _opening = new();
    private readonly GCHandle _self;
    private readonly Thread _events;
    private readonly bool _indexed;
    private nint _handle;
    private volatile bool _closing;
    private volatile MpvPlace? _place;
    private bool _dry;
    private long _goesOn;
    private volatile bool _paused = true;

    static MpvCore() => NativeLibrary.SetDllImportResolver(Assembly.GetExecutingAssembly(), Resolve);

    /// <summary>
    /// Creates a player.
    /// </summary>
    /// <param name="clock">
    /// The clock of the positions.
    /// </param>
    /// <param name="output">
    /// The audio output, or <c>null</c> for the usual one of the system.
    /// </param>
    /// <param name="name">
    /// The name the system shows in its mixer.
    /// </param>
    /// <param name="streams">
    /// Finds the stream of the app behind an address.
    /// </param>
    public MpvCore(TimeProvider clock, string? output, string name, Func<string, NetworkSource?>? streams = null)
    {
        _clock = clock;
        _streams = streams;
        // libmpv refuses to start under a locale with a decimal comma. The runtime of .NET does not use the setting itself.
        if (!OperatingSystem.IsWindows())
            SetLocale(OperatingSystem.IsMacOS() ? 4 : 1, "C");
        _handle = Create();
        if (_handle == 0)
            throw new InvalidOperationException("libmpv could not be started.");
        _indexed = ClientVersion() >= (2 << 16 | 3);

        // Nothing of the owner's own mpv: no configuration, scripts or saved positions.
        foreach (var (key, value) in new (string, string)[]
        {
            ("config", "no"), ("load-scripts", "no"), ("ytdl", "no"), ("terminal", "no"), ("input-default-bindings", "no"), ("idle", "yes"),
            ("vid", "no"), ("sid", "no"), ("audio-display", "no"), ("cover-art-auto", "no"), ("sub-auto", "no"), ("audio-file-auto", "no"),
            ("access-references", "no"), ("resume-playback", "no"), ("keep-open", "no"), ("replaygain", "no"), ("hr-seek", "yes"),
            ("gapless-audio", "weak"), ("prefetch-playlist", "yes"), ("volume-max", "100"), ("demuxer-max-bytes", "32MiB"),
            ("audio-client-name", name), ("media-controls", "no"),
        })
        {
            // An option another version does not know is left out.
            _ = SetOption(_handle, key, value);
        }

        if (!string.IsNullOrEmpty(output))
            Check(SetOption(_handle, "ao", output));
        Check(Initialize(_handle));
        _self = GCHandle.Alloc(this);
        foreach (var scheme in new[] { AppStreams.Scheme, TrackScheme })
            Check(AddStreams(_handle, scheme, GCHandle.ToIntPtr(_self), &OpenStream));
        Check(Observe(_handle, PositionId, "time-pos", FormatDouble));
        Check(Observe(_handle, DurationId, "duration", FormatDouble));
        Check(Observe(_handle, WaitId, "paused-for-cache", FormatFlag));
        _events = new Thread(Listen) { IsBackground = true, Name = "mpv events" };
        _events.Start();
    }

    /// <inheritdoc />
    public event Action<MpvEvent>? Reported;

    /// <inheritdoc />
    public MpvPlace? Place => _place;

    /// <summary>
    /// Whether the library is installed.
    /// </summary>
    /// <returns>
    /// <see langword="true" /> when a player can be made.
    /// </returns>
    public static bool IsInstalled() => IsInstalled(out _);

    /// <summary>
    /// Whether the library is installed, and what keeps it from being loaded.
    /// </summary>
    /// <param name="problem">
    /// What the system says about a library it cannot load: it may be there and miss another one.
    /// </param>
    /// <returns>
    /// <see langword="true" /> when a player can be made.
    /// </returns>
    public static bool IsInstalled(out string? problem)
    {
        try
        {
            var version = ClientVersion();
            problem = version >> 16 >= 2 ? null : $"Its client interface {version >> 16}.{version & 0xFFFF} is too old.";
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            problem = exception.Message;
        }

        return problem is null;
    }

    /// <inheritdoc />
    public long Load(string address, IReadOnlyDictionary<string, string> options)
    {
        CancelStreams();
        Open(address, "replace", options);
        return Number("playlist/0/id") ?? 0;
    }

    /// <inheritdoc />
    public long? Follow(string? address, IReadOnlyDictionary<string, string> options)
    {
        Command("playlist-clear");
        // The player begins to open the next entry ahead and listens to nothing until that has ended: a wait for a stream that is not the
        // next one any more would hold everything up.
        foreach (var (source, waiting) in _opening)
        {
            if (waiting != address)
                source.Cancel();
        }

        if (address is null || Number("playlist-count") is not 1)
            return null;
        Open(address, "append", options);
        // The playing entry may have ended while the next one was added: the player stands idle then and does not begin the new one.
        return Number("playlist-count") is 2 && Number("playlist-playing-pos") is 0 ? Number("playlist/1/id") : null;
    }

    /// <inheritdoc />
    public bool Seek(long id, long positionMs)
    {
        if (Playing() != id)
            return false;
        Command("seek", IMpvCore.Seconds(positionMs), "absolute+exact");
        // The player goes on by itself: the entry may have ended between the question and the command.
        return Playing() == id;
    }

    /// <inheritdoc />
    public void Stop()
    {
        CancelStreams();
        Command("stop");
    }

    /// <inheritdoc />
    public void Set(string name, string value)
    {
        if (name == "pause")
        {
            Volatile.Write(ref _goesOn, _clock.GetTimestamp());
            _paused = value == "yes";
        }

        if (_handle == 0)
            return;
        _ = SetProperty(_handle, name, value);
        // A stream may be dry already when it is to go on, and then nothing else is reported.
        if (name == "pause")
            Wakeup(_handle);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_handle == 0)
            return;
        _closing = true;
        CancelStreams();
        Wakeup(_handle);
        if (Thread.CurrentThread != _events)
            _events.Join();
        Terminate(_handle);
        _handle = 0;
        // The player has closed its streams by now: nothing calls back any more.
        _self.Free();
    }

    /// <summary>
    /// The options of one entry as one argument. Every value is written with its length, so no character of it has a meaning.
    /// </summary>
    /// <param name="options">
    /// The options.
    /// </param>
    /// <returns>
    /// The argument.
    /// </returns>
    internal static string Join(IReadOnlyDictionary<string, string> options) =>
        string.Join(',', options.Select(option => $"{option.Key}=%{Encoding.UTF8.GetByteCount(option.Value)}%{option.Value}"));

    private void Open(string address, string mode, IReadOnlyDictionary<string, string> options)
    {
        var joined = Join(options);
        if (_indexed)
            Command("loadfile", address, mode, "-1", joined);
        else
            Command("loadfile", address, mode, joined);
    }

    // The player opens a stream without listening to anything else, and can cancel it itself only once it is open.
    private void CancelStreams()
    {
        foreach (var source in _open.Keys)
            source.Cancel();
    }

    private void Command(params string[] arguments)
    {
        if (_handle == 0)
            return;
        var pointers = stackalloc nint[arguments.Length + 1];
        try
        {
            for (var index = 0; index < arguments.Length; index++)
                pointers[index] = Marshal.StringToCoTaskMemUTF8(arguments[index]);
            pointers[arguments.Length] = 0;
            _ = RunCommand(_handle, pointers);
        }
        finally
        {
            for (var index = 0; index < arguments.Length; index++)
                Marshal.FreeCoTaskMem(pointers[index]);
        }
    }

    private long? Playing() => Number("playlist-playing-pos") is >= 0 and var place ? Number($"playlist/{place}/id") : null;

    private long? Number(string name)
    {
        long value;
        return _handle != 0 && GetProperty(_handle, name, FormatInt64, &value) >= 0 ? value : null;
    }

    private void Listen()
    {
        long current = 0;
        while (!_closing)
        {
            var report = Wait(_handle, !_paused && _open.Values.Contains(true) ? Still.TotalSeconds / 2 : -1);
            switch (report->Id)
            {
                case 1:
                    return;
                case 6:
                    current = *(long*)report->Data;
                    _place = new(current, null, null, 0);
                    Reported?.Invoke(new(MpvEventKind.Started, current));
                    break;
                case 7:
                    var end = (EndFile*)report->Data;
                    if (end->Reason == 0)
                        Reported?.Invoke(new(MpvEventKind.Finished, end->Entry));
                    else if (end->Reason == 4)
                        Reported?.Invoke(new(MpvEventKind.Failed, end->Entry, Marshal.PtrToStringUTF8(ErrorText(end->Error))));
                    break;
                case 8:
                    Reported?.Invoke(new(MpvEventKind.Loaded, current));
                    break;
                case 21:
                    Reported?.Invoke(new(MpvEventKind.Restarted, current));
                    break;
                case 22:
                    OnProperty(report, current);
                    break;
            }

            LookForSilence(current);
        }
    }

    // The player tells of a wait for data only for the protocols it knows itself. A stream of the app that has run dry is known by the
    // position, which stands still.
    private void LookForSilence(long current)
    {
        if (_place is not { PositionMs: not null } place)
        {
            _dry = false;
            return;
        }

        var dry = !_paused && _open.Values.Contains(true) && _clock.GetElapsedTime(Math.Max(place.Stamp, Volatile.Read(ref _goesOn))) > Still;
        if (dry == _dry)
            return;
        _dry = dry;
        Reported?.Invoke(new(MpvEventKind.Waiting, current, Waits: dry));
    }

    private void OnProperty(Event* report, long current)
    {
        var property = (Property*)report->Data;
        if (report->Reply == WaitId)
        {
            if (property->Format == FormatFlag)
                Reported?.Invoke(new(MpvEventKind.Waiting, current, Waits: *(int*)property->Data != 0));
            return;
        }

        // Without a value the entry is closing: its last place stays known.
        if (property->Format != FormatDouble || _place is not { } place)
            return;
        var milliseconds = (long)Math.Round(*(double*)property->Data * 1000);
        _place = report->Reply == DurationId
            ? place with { DurationMs = milliseconds }
            : place with { PositionMs = Math.Max(0, milliseconds), Stamp = _clock.GetTimestamp() };
    }

    private static void Check(int result)
    {
        if (result < 0)
            throw new InvalidOperationException($"libmpv: {Marshal.PtrToStringUTF8(ErrorText(result))}");
    }

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (name != Library)
            return 0;
        string[] names = OperatingSystem.IsWindows() ? ["libmpv-2.dll", "mpv-2.dll"]
            : OperatingSystem.IsMacOS() ? ["libmpv.2.dylib", "libmpv.dylib"] : ["libmpv.so.2", "libmpv.so"];
        foreach (var candidate in names)
        {
            // The library beside the app goes first.
            if (NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, candidate), out var handle) || NativeLibrary.TryLoad(candidate, out handle))
                return handle;
        }

        return 0;
    }

    // The callbacks run on the threads of the player. No exception may leave them.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OpenStream(nint user, byte* address, StreamCallbacks* callbacks)
    {
        const int failed = -13;
        try
        {
            if (GCHandle.FromIntPtr(user).Target is not MpvCore core || Marshal.PtrToStringUTF8((nint)address) is not { } text ||
                core._streams?.Invoke(text) is not { } source)
                return failed;
            core._open[source] = NetworkTrackIds.IdOf(text) is not null;
            core._opening[source] = text;
            source.Closed = () => core._open.TryRemove(source, out _);
            source.Broken = () => core.Reported?.Invoke(new(MpvEventKind.Broken, 0, Address: text));
            var open = !core._closing && source.Open();
            core._opening.TryRemove(source, out _);
            if (!open)
            {
                source.Dispose();
                return failed;
            }

            callbacks->Cookie = GCHandle.ToIntPtr(GCHandle.Alloc(source));
            callbacks->Read = &ReadStream;
            callbacks->Seek = source.CanSeek ? &SeekStream : null;
            callbacks->Size = &SizeOfStream;
            callbacks->Close = &CloseStream;
            callbacks->Cancel = &CancelStream;
            return 0;
        }
        catch (Exception)
        {
            return failed;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long ReadStream(nint cookie, byte* buffer, ulong size)
    {
        try
        {
            return Source(cookie).Read(new Span<byte>(buffer, (int)Math.Min(size, int.MaxValue)));
        }
        catch (Exception)
        {
            return -1;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long SeekStream(nint cookie, long offset)
    {
        try
        {
            return Source(cookie).Seek(offset) is >= 0 and var position ? position : -20;
        }
        catch (Exception)
        {
            return -20;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long SizeOfStream(nint cookie) => Source(cookie).Length ?? -18;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void CancelStream(nint cookie) => Source(cookie).Cancel();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void CloseStream(nint cookie)
    {
        var handle = GCHandle.FromIntPtr(cookie);
        (handle.Target as NetworkSource)?.Dispose();
        handle.Free();
    }

    private static NetworkSource Source(nint cookie) => (NetworkSource)GCHandle.FromIntPtr(cookie).Target!;

    [StructLayout(LayoutKind.Sequential)]
    private struct StreamCallbacks
    {
        public nint Cookie;
        public delegate* unmanaged[Cdecl]<nint, byte*, ulong, long> Read;
        public delegate* unmanaged[Cdecl]<nint, long, long> Seek;
        public delegate* unmanaged[Cdecl]<nint, long> Size;
        public delegate* unmanaged[Cdecl]<nint, void> Close;
        public delegate* unmanaged[Cdecl]<nint, void> Cancel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Event
    {
        public int Id;
        public int Error;
        public ulong Reply;
        public nint Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EndFile
    {
        public int Reason;
        public int Error;
        public long Entry;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Property
    {
        public nint Name;
        public int Format;
        public nint Data;
    }

    [LibraryImport("libc", EntryPoint = "setlocale", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint SetLocale(int category, string locale);

    [LibraryImport(Library, EntryPoint = "mpv_client_api_version")]
    private static partial uint ClientVersion();

    [LibraryImport(Library, EntryPoint = "mpv_error_string")]
    private static partial nint ErrorText(int error);

    [LibraryImport(Library, EntryPoint = "mpv_create")]
    private static partial nint Create();

    [LibraryImport(Library, EntryPoint = "mpv_initialize")]
    private static partial int Initialize(nint handle);

    [LibraryImport(Library, EntryPoint = "mpv_terminate_destroy")]
    private static partial void Terminate(nint handle);

    [LibraryImport(Library, EntryPoint = "mpv_wakeup")]
    private static partial void Wakeup(nint handle);

    [LibraryImport(Library, EntryPoint = "mpv_set_option_string", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SetOption(nint handle, string name, string value);

    [LibraryImport(Library, EntryPoint = "mpv_set_property_string", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SetProperty(nint handle, string name, string value);

    [LibraryImport(Library, EntryPoint = "mpv_get_property", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int GetProperty(nint handle, string name, int format, void* data);

    [LibraryImport(Library, EntryPoint = "mpv_observe_property", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Observe(nint handle, ulong reply, string name, int format);

    [LibraryImport(Library, EntryPoint = "mpv_stream_cb_add_ro", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int AddStreams(nint handle, string scheme, nint user, delegate* unmanaged[Cdecl]<nint, byte*, StreamCallbacks*, int> open);

    [LibraryImport(Library, EntryPoint = "mpv_command")]
    private static partial int RunCommand(nint handle, nint* arguments);

    [LibraryImport(Library, EntryPoint = "mpv_wait_event")]
    private static partial Event* Wait(nint handle, double timeout);
}
