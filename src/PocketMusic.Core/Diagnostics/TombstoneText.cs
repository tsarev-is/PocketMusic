using System.Globalization;
using System.Text;

namespace PocketMusic.Core.Diagnostics;

/// <summary>
/// Turns the protobuf tombstone that Android keeps for a native crash into short readable text.
/// </summary>
/// <remarks>
/// Field numbers follow <c>system/core/debuggerd/proto/tombstone.proto</c>. Unknown fields are skipped, so newer
/// Android versions that add fields still read.
/// </remarks>
public static class TombstoneText
{
    private const int CrashingFrames = 64;
    private const int OtherFrames = 6;
    private const int LogLines = 40;

    /// <summary>
    /// Formats a tombstone, or returns <see langword="null"/> when the bytes are not a tombstone.
    /// </summary>
    /// <remarks>
    /// A tombstone cut short (a read limit, a truncated stream) keeps every field read before the cut and says it is partial.
    /// </remarks>
    public static string? Format(ReadOnlySpan<byte> data)
    {
        try
        {
            var tombstone = ReadTombstone(data);
            if (tombstone.Pid == 0 && tombstone.Signal is null && tombstone.Threads.Count == 0) return null;
            return Write(tombstone);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string Write(Tombstone t)
    {
        var text = new StringBuilder();
        var invariant = CultureInfo.InvariantCulture;
        if (t.Fingerprint is { } build) text.Append("Build: ").AppendLine(build);
        if (t.Timestamp is { } time) text.Append("Timestamp: ").AppendLine(time);
        var crashing = t.Threads.FirstOrDefault(thread => thread.Id == t.Tid);
        text.Append(invariant, $"pid: {t.Pid}, tid: {t.Tid}, name: {crashing?.Name ?? "?"}");
        if (t.CommandLine.Count > 0) text.Append("  >>> ").Append(string.Join(' ', t.CommandLine)).Append(" <<<");
        text.AppendLine();
        if (t.Signal is { } signal)
        {
            text.Append(invariant, $"signal {signal.Number} ({signal.Name}), code {signal.Code} ({signal.CodeName}), fault addr ");
            text.AppendLine(signal.FaultAddress is { } address ? "0x" + address.ToString("x16", invariant) : "--------");
        }
        if (t.AbortMessage is { Length: > 0 } abort) text.Append("Abort message: '").Append(abort).AppendLine("'");
        foreach (var cause in t.Causes) text.Append("Cause: ").AppendLine(cause);
        if (crashing is not null)
        {
            text.AppendLine("backtrace:");
            AppendFrames(text, crashing, CrashingFrames);
        }
        foreach (var thread in t.Threads.Where(thread => thread.Id != t.Tid).OrderBy(thread => thread.Id))
        {
            text.Append(invariant, $"--- tid: {thread.Id}, name: {thread.Name}").AppendLine();
            AppendFrames(text, thread, OtherFrames);
        }
        if (t.Logs.Count > 0)
        {
            text.AppendLine("--- log:");
            foreach (var line in t.Logs.TakeLast(LogLines)) text.AppendLine(line);
        }
        if (t.Partial) text.AppendLine("[partial: the tombstone was cut, later fields are missing]");
        return text.ToString();
    }

    private static void AppendFrames(StringBuilder text, TombThread thread, int limit)
    {
        var invariant = CultureInfo.InvariantCulture;
        foreach (var note in thread.Notes) text.Append("  NOTE: ").AppendLine(note);
        for (var index = 0; index < thread.Frames.Count && index < limit; index++)
        {
            var frame = thread.Frames[index];
            text.Append(invariant, $"      #{index:00} pc {frame.RelPc:x16}  {frame.File}");
            if (frame.Function is { Length: > 0 } function) text.Append(invariant, $" ({function}+{frame.Offset})");
            if (frame.BuildId is { Length: > 0 } id) text.Append(" (BuildId: ").Append(id).Append(')');
            text.AppendLine();
        }
        if (thread.Frames.Count > limit)
            text.Append(invariant, $"      ... {thread.Frames.Count - limit} more frames").AppendLine();
    }

    private sealed class Tombstone
    {
        public string? Fingerprint;
        public string? Timestamp;
        public uint Pid;
        public uint Tid;
        public readonly List<string> CommandLine = [];
        public TombSignal? Signal;
        public string? AbortMessage;
        public readonly List<string> Causes = [];
        public readonly List<TombThread> Threads = [];
        public readonly List<string> Logs = [];
        public bool Partial;
    }

    private sealed record TombSignal(int Number, string Name, int Code, string CodeName, ulong? FaultAddress);

    private sealed class TombThread
    {
        public int Id;
        public string Name = "";
        public readonly List<string> Notes = [];
        public readonly List<TombFrame> Frames = [];
    }

    private sealed record TombFrame(ulong RelPc, string? Function, ulong Offset, string File, string? BuildId);

    private static Tombstone ReadTombstone(ReadOnlySpan<byte> data)
    {
        var t = new Tombstone();
        var reader = new ProtoReader(data);
        try
        {
            ReadFields(ref reader, t);
        }
        catch (FormatException)
        {
            // The fields read before the cut stay; the text says the rest is missing.
            t.Partial = true;
        }
        return t;
    }

    private static void ReadFields(ref ProtoReader reader, Tombstone t)
    {
        while (reader.Next(out var field, out var wire))
        {
            switch (field, wire)
            {
                case (2, 2): t.Fingerprint = reader.String(); break;
                case (4, 2): t.Timestamp = reader.String(); break;
                case (5, 0): t.Pid = (uint)reader.Varint(); break;
                case (6, 0): t.Tid = (uint)reader.Varint(); break;
                case (9, 2): t.CommandLine.Add(reader.String()); break;
                case (10, 2): t.Signal = ReadSignal(reader.Bytes()); break;
                case (14, 2): t.AbortMessage = reader.String(); break;
                case (15, 2): if (ReadCause(reader.Bytes()) is { } cause) t.Causes.Add(cause); break;
                case (16, 2): if (ReadMapThread(reader.Bytes()) is { } thread) t.Threads.Add(thread); break;
                case (18, 2): ReadLogBuffer(reader.Bytes(), t.Logs); break;
                default: reader.Skip(wire); break;
            }
        }
    }

    private static TombSignal ReadSignal(ReadOnlySpan<byte> data)
    {
        int number = 0, code = 0;
        string name = "", codeName = "";
        var hasFault = false;
        ulong fault = 0;
        var reader = new ProtoReader(data);
        while (reader.Next(out var field, out var wire))
        {
            switch (field, wire)
            {
                case (1, 0): number = (int)reader.Varint(); break;
                case (2, 2): name = reader.String(); break;
                case (3, 0): code = (int)reader.Varint(); break;
                case (4, 2): codeName = reader.String(); break;
                case (8, 0): hasFault = reader.Varint() != 0; break;
                case (9, 0): fault = reader.Varint(); break;
                default: reader.Skip(wire); break;
            }
        }
        return new TombSignal(number, name, code, codeName, hasFault ? fault : null);
    }

    private static string? ReadCause(ReadOnlySpan<byte> data)
    {
        var reader = new ProtoReader(data);
        string? description = null;
        while (reader.Next(out var field, out var wire))
        {
            if (field == 1 && wire == 2) description = reader.String();
            else reader.Skip(wire);
        }
        return description;
    }

    private static TombThread? ReadMapThread(ReadOnlySpan<byte> data)
    {
        var reader = new ProtoReader(data);
        TombThread? thread = null;
        while (reader.Next(out var field, out var wire))
        {
            if (field == 2 && wire == 2) thread = ReadThread(reader.Bytes());
            else reader.Skip(wire);
        }
        return thread;
    }

    private static TombThread ReadThread(ReadOnlySpan<byte> data)
    {
        var thread = new TombThread();
        var reader = new ProtoReader(data);
        while (reader.Next(out var field, out var wire))
        {
            switch (field, wire)
            {
                case (1, 0): thread.Id = (int)reader.Varint(); break;
                case (2, 2): thread.Name = reader.String(); break;
                case (4, 2): thread.Frames.Add(ReadFrame(reader.Bytes())); break;
                case (7, 2): thread.Notes.Add(reader.String()); break;
                default: reader.Skip(wire); break;
            }
        }
        return thread;
    }

    private static TombFrame ReadFrame(ReadOnlySpan<byte> data)
    {
        ulong relPc = 0, offset = 0;
        string? function = null, buildId = null;
        var file = "";
        var reader = new ProtoReader(data);
        while (reader.Next(out var field, out var wire))
        {
            switch (field, wire)
            {
                case (1, 0): relPc = reader.Varint(); break;
                case (4, 2): function = reader.String(); break;
                case (5, 0): offset = reader.Varint(); break;
                case (6, 2): file = reader.String(); break;
                case (8, 2): buildId = reader.String(); break;
                default: reader.Skip(wire); break;
            }
        }
        return new TombFrame(relPc, function, offset, file, buildId);
    }

    private static void ReadLogBuffer(ReadOnlySpan<byte> data, List<string> lines)
    {
        var reader = new ProtoReader(data);
        while (reader.Next(out var field, out var wire))
        {
            if (field != 2 || wire != 2)
            {
                reader.Skip(wire);
                continue;
            }
            var message = new ProtoReader(reader.Bytes());
            string time = "", tag = "", text = "";
            uint pid = 0, tid = 0, priority = 0;
            while (message.Next(out var inner, out var innerWire))
            {
                switch (inner, innerWire)
                {
                    case (1, 2): time = message.String(); break;
                    case (2, 0): pid = (uint)message.Varint(); break;
                    case (3, 0): tid = (uint)message.Varint(); break;
                    case (4, 0): priority = (uint)message.Varint(); break;
                    case (5, 2): tag = message.String(); break;
                    case (6, 2): text = message.String(); break;
                    default: message.Skip(innerWire); break;
                }
            }
            var level = priority switch { 2 => 'V', 3 => 'D', 4 => 'I', 5 => 'W', 6 => 'E', 7 => 'F', _ => '?' };
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"{time} {pid} {tid} {level} {tag}: {text.TrimEnd()}"));
        }
    }

    private ref struct ProtoReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _position;

        public bool Next(out int field, out int wire)
        {
            if (_position >= _data.Length)
            {
                field = wire = 0;
                return false;
            }
            var key = Varint();
            field = (int)(key >> 3);
            wire = (int)(key & 7);
            if (field == 0) throw new FormatException("Field number 0.");
            return true;
        }

        public ulong Varint()
        {
            ulong value = 0;
            for (var shift = 0; shift < 64; shift += 7)
            {
                if (_position >= _data.Length) throw new FormatException("Truncated varint.");
                var b = _data[_position++];
                value |= (ulong)(b & 0x7f) << shift;
                if ((b & 0x80) == 0) return value;
            }
            throw new FormatException("Varint too long.");
        }

        public ReadOnlySpan<byte> Bytes()
        {
            var length = Varint();
            if (length > (ulong)(_data.Length - _position)) throw new FormatException("Truncated field.");
            var slice = _data.Slice(_position, (int)length);
            _position += (int)length;
            return slice;
        }

        public string String() => Encoding.UTF8.GetString(Bytes());

        public void Skip(int wire)
        {
            switch (wire)
            {
                case 0: Varint(); break;
                case 1: Advance(8); break;
                case 2: Bytes(); break;
                case 5: Advance(4); break;
                default: throw new FormatException("Unsupported wire type.");
            }
        }

        private void Advance(int count)
        {
            if (count > _data.Length - _position) throw new FormatException("Truncated field.");
            _position += count;
        }
    }
}
