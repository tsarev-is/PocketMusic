using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PocketMusic.Desktop.Playback;

/// <summary>
/// The received parts of the stream of one track: a file with the bytes at their places, and beside it a map that tells which of them are
/// there. The map is written only after the bytes have reached the disk, so an app or a computer that ends at any moment leaves a map that
/// promises too little and never too much. Without room on the disk the bytes stay in memory while somebody reads them.
/// </summary>
internal sealed class TrackFile
{
    /// <summary>
    /// The end of the name of a map.
    /// </summary>
    public const string MapEnding = ".map";

    /// <summary>
    /// The end of the name of a file with bytes.
    /// </summary>
    public const string DataEnding = ".data";

    private const string Format = "1";
    private const string Last = "end";

    // So much may be lost when the app is killed.
    private const long SaveEvery = 1024 * 1024;

    // A reader so close behind another one waits for its bytes.
    private const long Near = 512 * 1024;
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(2);

    // Over everything that touches the disk but the bytes themselves: opening, closing, the map, the removal.
    private readonly Lock _disk = new();
    private readonly Lock _writing = new();

    // Over the state below; never held during work with the disk, because the rows of a list ask for it.
    private readonly Lock _state = new();
    private readonly ByteRanges _ranges = new();
    private readonly List<Incoming> _incoming = [];
    private readonly string _folder;
    private readonly string _data;
    private SafeFileHandle? _handle;
    private volatile Memory? _memory;
    private TaskCompletionSource? _moved;
    private long? _length;
    private long _unsaved;
    private int _leases;
    private volatile bool _discarded;

    private TrackFile(string folder, string id, string data) => (_folder, Id, _data) = (folder, id, data);

    /// <summary>
    /// The stable ID of the track.
    /// </summary>
    public string Id { get; }

    /// <summary>
    /// Whether the track was taken out of the cache: whoever reads it goes on, nobody else begins.
    /// </summary>
    public bool IsDiscarded => _discarded;

    /// <summary>
    /// Whether the bytes live in memory, because the disk takes none.
    /// </summary>
    public bool IsInMemory => _memory is not null;

    /// <summary>
    /// The length of the whole stream, or <c>null</c> before the source has told it.
    /// </summary>
    public long? Length
    {
        get
        {
            lock (_state)
                return _length;
        }
    }

    /// <summary>
    /// How many bytes are here.
    /// </summary>
    public long Total
    {
        get
        {
            lock (_state)
                return _ranges.Total;
        }
    }

    /// <summary>
    /// Whether nothing is missing.
    /// </summary>
    public bool IsWhole
    {
        get
        {
            lock (_state)
                return _length is > 0 and var length && _ranges.From(0) >= length;
        }
    }

    private string MapPath => Path.Combine(_folder, NameOf(Id) + MapEnding);

    private string DataPath => Path.Combine(_folder, _data);

    /// <summary>
    /// Prepares the place of a track nothing is here of.
    /// </summary>
    /// <param name="folder">
    /// The folder of the cache.
    /// </param>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <returns>
    /// The track.
    /// </returns>
    // The bytes get a new name every time: somebody may still read the ones that were removed.
    public static TrackFile Create(string folder, string id) => new(folder, id, $"{NameOf(id)}-{Guid.NewGuid():N}{DataEnding}");

    /// <summary>
    /// Reads a map of an earlier run.
    /// </summary>
    /// <param name="map">
    /// Its path.
    /// </param>
    /// <returns>
    /// The track, or <c>null</c> when the map is damaged or promises more than there is.
    /// </returns>
    public static TrackFile? Read(string map)
    {
        var lines = File.ReadAllLines(map);
        if (lines.Length < 5 || lines[0] != Format || lines[^1] != Last || Path.GetFileNameWithoutExtension(map) != NameOf(lines[1])
            || Path.GetFileName(lines[2]) != lines[2] || !long.TryParse(lines[3], NumberStyles.None, CultureInfo.InvariantCulture, out var length))
            return null;
        var file = new TrackFile(Path.GetDirectoryName(map)!, lines[1], lines[2]) { _length = length };
        foreach (var line in lines[4..^1])
        {
            if (line.Split('-') is not [var first, var last] || !long.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var start)
                || !long.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out var end) || end <= start || end > length)
                return null;
            file._ranges.Add(start, end);
        }

        var data = new FileInfo(file.DataPath);
        return data.Exists && file._ranges.Parts is [.., var tail] && data.Length >= tail.End ? file : null;
    }

    /// <summary>
    /// The name of the files of a track: the IDs of two tracks may differ only in the case of a letter, the names of two files may not.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <returns>
    /// The name without an ending.
    /// </returns>
    public static string NameOf(string id) => Convert.ToHexString(Encoding.UTF8.GetBytes(id));

    /// <summary>
    /// Whether a file of the folder can only have come from this cache.
    /// </summary>
    /// <param name="name">
    /// Its name.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for bytes and maps, finished or not.
    /// </returns>
    public static bool IsOwn(string name)
    {
        var end = name.IndexOfAny(['-', '.']);
        return end > 0 && name.AsSpan(0, end).IndexOfAnyExcept("0123456789ABCDEF") < 0
            && (name.EndsWith(MapEnding, StringComparison.Ordinal) || name.EndsWith(DataEnding, StringComparison.Ordinal) || name.EndsWith(MapEnding + ".part", StringComparison.Ordinal));
    }

    /// <summary>
    /// The name of the file with the bytes.
    /// </summary>
    public string DataName => _data;

    /// <summary>
    /// How much is here from a position on without a gap.
    /// </summary>
    /// <param name="position">
    /// The position.
    /// </param>
    /// <returns>
    /// The bytes.
    /// </returns>
    public long From(long position)
    {
        lock (_state)
            return _ranges.From(position);
    }

    /// <summary>
    /// Keeps the bytes open for a reader. Every lease is returned by <see cref="Release" />.
    /// </summary>
    /// <returns>
    /// <see langword="false" /> when the track was removed, or its bytes are gone from the disk.
    /// </returns>
    public bool Lease()
    {
        lock (_disk)
        {
            if (_discarded)
                return false;
            if (_handle is null && _memory is null)
            {
                var known = Total > 0;
                try
                {
                    _handle = File.OpenHandle(DataPath, known ? FileMode.Open : FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                    if (!known)
                        SparseFile.Allow(_handle);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    if (known)
                        return false;
                    _memory = new();
                }
            }

            lock (_state)
                _leases++;
            try
            {
                // The time of the last use outlives the app: it decides what leaves first.
                File.SetLastWriteTimeUtc(MapPath, DateTime.UtcNow);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // There is no map yet.
            }

            return true;
        }
    }

    /// <summary>
    /// Ends a lease.
    /// </summary>
    /// <returns>
    /// Whether it was the last one: then <see cref="Close" /> is to follow.
    /// </returns>
    public bool Release()
    {
        lock (_state)
            return --_leases == 0;
    }

    /// <summary>
    /// Writes the map and closes the bytes when nobody reads them.
    /// </summary>
    /// <returns>
    /// Whether nobody does.
    /// </returns>
    public bool Close()
    {
        lock (_disk)
        {
            Save();
            lock (_state)
            {
                if (_leases > 0)
                    return false;
            }

            _handle?.Dispose();
            _handle = null;
            return true;
        }
    }

    /// <summary>
    /// Takes the track out of the cache.
    /// </summary>
    public void Discard()
    {
        lock (_disk)
        {
            if (_discarded)
                return;
            _discarded = true;
            // The map goes first: bytes without a map are nothing.
            Delete(MapPath);
            Delete(DataPath);
            lock (_state)
            {
                if (_leases > 0)
                    return;
            }

            _handle?.Dispose();
            _handle = null;
        }
    }

    /// <summary>
    /// Takes note of the length the source has told.
    /// </summary>
    /// <param name="length">
    /// The length.
    /// </param>
    public void Tell(long length)
    {
        lock (_state)
            _length = length;
    }

    /// <summary>
    /// Reads bytes that are here.
    /// </summary>
    /// <param name="position">
    /// Where from.
    /// </param>
    /// <param name="buffer">
    /// The place for them.
    /// </param>
    /// <returns>
    /// How many were read; 0 when the one at the position is missing.
    /// </returns>
    /// <exception cref="IOException">
    /// The disk does not give what it was given.
    /// </exception>
    public int Read(long position, Span<byte> buffer)
    {
        var here = (int)Math.Min(buffer.Length, From(position));
        if (here == 0)
            return 0;
        var read = _memory is { } memory ? memory.Read(position, buffer[..here]) : RandomAccess.Read(_handle!, buffer[..here], position);
        return read > 0 ? read : throw new IOException("The received bytes are gone.");
    }

    /// <summary>
    /// Writes received bytes.
    /// </summary>
    /// <param name="from">
    /// The reader they come through.
    /// </param>
    /// <param name="bytes">
    /// The bytes.
    /// </param>
    /// <returns>
    /// How many of them were not here before.
    /// </returns>
    public long Write(Incoming from, ReadOnlySpan<byte> bytes)
    {
        long added;
        bool save;
        lock (_writing)
        {
            if (_memory is null)
            {
                try
                {
                    RandomAccess.Write(_handle!, bytes, from.Position);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // The disk is full: the track goes on, and nothing of it is kept.
                    _memory = MoveToMemory();
                }
            }

            _memory?.Write(from.Position, bytes);
            lock (_state)
            {
                added = _ranges.Add(from.Position, from.Position + bytes.Length);
                from.Position += bytes.Length;
                _unsaved += added;
                save = _unsaved >= SaveEvery || added > 0 && _length is { } length && _ranges.From(0) >= length;
                Pulse();
            }
        }

        if (save)
        {
            lock (_disk)
                Save();
        }

        return added;
    }

    /// <summary>
    /// Takes note of a request that brings bytes.
    /// </summary>
    /// <param name="position">
    /// Where they begin.
    /// </param>
    /// <returns>
    /// The request; it is ended by <see cref="End" />.
    /// </returns>
    public Incoming Begin(long position)
    {
        var incoming = new Incoming { Position = position };
        lock (_state)
            _incoming.Add(incoming);
        return incoming;
    }

    /// <summary>
    /// Takes note of the end of a request.
    /// </summary>
    /// <param name="incoming">
    /// The request.
    /// </param>
    public void End(Incoming incoming)
    {
        lock (_state)
        {
            _incoming.Remove(incoming);
            Pulse();
        }
    }

    /// <summary>
    /// Waits for bytes another reader is about to bring, so that two players of a crossfade do not ask for them twice.
    /// </summary>
    /// <param name="position">
    /// The position.
    /// </param>
    /// <param name="clock">
    /// The clock.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// Whether the byte at the position is here now; <see langword="false" /> when nobody brings it or the other reader stands still.
    /// </returns>
    public async Task<bool> WaitForOthersAsync(long position, TimeProvider clock, CancellationToken token)
    {
        while (true)
        {
            Task moved;
            lock (_state)
            {
                if (_ranges.From(position) > 0)
                    return true;
                if (!_incoming.Exists(other => other.Position <= position && position - other.Position <= Near))
                    return false;
                moved = (_moved ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }

            try
            {
                await moved.WaitAsync(Silence, clock, token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return false;
            }
        }
    }

    private static void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A file that stays without its map is deleted at the next start.
        }
    }

    // Under the lock of the state.
    private void Pulse()
    {
        _moved?.TrySetResult();
        _moved = null;
    }

    // Under the lock of the writing: everything the disk has goes along, so that a reader finds all of it in one place.
    private Memory MoveToMemory()
    {
        (long Start, long End)[] parts;
        lock (_state)
            parts = [.. _ranges.Parts];
        var memory = new Memory();
        var buffer = new byte[64 * 1024];
        foreach (var (start, end) in parts)
        {
            for (var position = start; position < end;)
            {
                var read = RandomAccess.Read(_handle!, buffer.AsSpan(0, (int)Math.Min(buffer.Length, end - position)), position);
                if (read == 0)
                    throw new IOException("The received bytes are gone.");
                memory.Write(position, buffer.AsSpan(0, read));
                position += read;
            }
        }

        return memory;
    }

    // Under the lock of the disk.
    private void Save()
    {
        if (_discarded || _handle is null || _memory is not null)
            return;
        var text = new StringBuilder();
        long saved;
        lock (_state)
        {
            // A length that is not known yet says nothing about what is missing.
            if (_unsaved == 0 || _length is not { } length)
                return;
            saved = _unsaved;
            text.Append(CultureInfo.InvariantCulture, $"{Format}\n{Id}\n{_data}\n{length}\n");
            foreach (var (start, end) in _ranges.Parts)
                text.Append(CultureInfo.InvariantCulture, $"{start}-{end}\n");
        }

        var part = MapPath + ".part";
        try
        {
            RandomAccess.FlushToDisk(_handle);
            using (var map = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                map.Write(Encoding.UTF8.GetBytes(text.Append(Last).Append('\n').ToString()));
                map.Flush(flushToDisk: true);
            }

            File.Move(part, MapPath, overwrite: true);
            lock (_state)
                _unsaved -= saved;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The map of before still tells the truth; the next one tells more.
            Delete(part);
        }
    }

    /// <summary>
    /// A request that brings bytes.
    /// </summary>
    internal sealed class Incoming
    {
        /// <summary>
        /// Where its next bytes go.
        /// </summary>
        public long Position { get; set; }
    }

    private sealed class Memory
    {
        private const int Size = 64 * 1024;
        private readonly ConcurrentDictionary<long, byte[]> _blocks = new();

        public int Read(long position, Span<byte> buffer)
        {
            var at = (int)(position % Size);
            var count = Math.Min(buffer.Length, Size - at);
            if (!_blocks.TryGetValue(position / Size, out var block))
                return 0;
            block.AsSpan(at, count).CopyTo(buffer);
            return count;
        }

        public void Write(long position, ReadOnlySpan<byte> bytes)
        {
            while (bytes.Length > 0)
            {
                var at = (int)(position % Size);
                var count = Math.Min(bytes.Length, Size - at);
                bytes[..count].CopyTo(_blocks.GetOrAdd(position / Size, static _ => new byte[Size]).AsSpan(at));
                bytes = bytes[count..];
                position += count;
            }
        }
    }
}
