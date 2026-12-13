using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.Diagnostics;

/// <summary>
/// One earlier end of the app process, as Android reported it (<c>ApplicationExitInfo</c>).
/// </summary>
/// <param name="Time">
/// When the process ended.
/// </param>
/// <param name="Pid">
/// The process id.
/// </param>
/// <param name="Reason">
/// The <c>ApplicationExitInfo.REASON_*</c> code.
/// </param>
/// <param name="Status">
/// The exit status or the signal number.
/// </param>
/// <param name="Description">
/// The system's description, if any.
/// </param>
/// <param name="PssKb">
/// The last proportional set size, in kilobytes.
/// </param>
/// <param name="RssKb">
/// The last resident set size, in kilobytes.
/// </param>
/// <param name="Importance">
/// The process importance at the time of death.
/// </param>
public sealed record ProcessExit(DateTimeOffset Time, int Pid, int Reason, int Status, string? Description, long PssKb, long RssKb,
    int Importance)
{
    /// <summary>
    /// <c>REASON_EXIT_SELF</c>.
    /// </summary>
    public const int ExitSelf = 1;
    /// <summary>
    /// <c>REASON_SIGNALED</c>.
    /// </summary>
    public const int Signaled = 2;
    /// <summary>
    /// <c>REASON_LOW_MEMORY</c>.
    /// </summary>
    public const int LowMemory = 3;
    /// <summary>
    /// <c>REASON_CRASH</c>.
    /// </summary>
    public const int Crash = 4;
    /// <summary>
    /// <c>REASON_CRASH_NATIVE</c>.
    /// </summary>
    public const int CrashNative = 5;
    /// <summary>
    /// <c>REASON_ANR</c>.
    /// </summary>
    public const int Anr = 6;
    /// <summary>
    /// <c>REASON_PERMISSION_CHANGE</c>.
    /// </summary>
    public const int PermissionChange = 8;
    /// <summary>
    /// <c>REASON_EXCESSIVE_RESOURCE_USAGE</c>.
    /// </summary>
    public const int ExcessiveResourceUsage = 9;
    /// <summary>
    /// <c>REASON_USER_REQUESTED</c>.
    /// </summary>
    public const int UserRequested = 10;
    /// <summary>
    /// <c>REASON_USER_STOPPED</c>.
    /// </summary>
    public const int UserStopped = 11;
    /// <summary>
    /// <c>REASON_DEPENDENCY_DIED</c>.
    /// </summary>
    public const int DependencyDied = 12;
    /// <summary>
    /// <c>REASON_OTHER</c>: the system ended the process for a reason of its own.
    /// </summary>
    public const int Other = 13;
    /// <summary>
    /// <c>REASON_FREEZER</c>.
    /// </summary>
    public const int Freezer = 14;
    /// <summary>
    /// <c>REASON_PACKAGE_STATE_CHANGE</c>.
    /// </summary>
    public const int PackageStateChange = 15;
    /// <summary>
    /// <c>REASON_PACKAGE_UPDATED</c>.
    /// </summary>
    public const int PackageUpdated = 16;

    private const int Kill = 9;

    /// <summary>
    /// Whether the owner (force stop, removed task) or an app update ended the process.
    /// </summary>
    [JsonIgnore]
    public bool IsStoppedFromOutside => Reason is UserRequested or UserStopped or PackageUpdated;

    /// <summary>
    /// Whether the system ended the process to have its memory or for another reason of its own. A phone that cannot report a lack of memory
    /// reports the signal <c>SIGKILL</c> instead; a crash never ends with that one.
    /// </summary>
    [JsonIgnore]
    public bool IsReclaimedBySystem => Reason is LowMemory or PermissionChange or ExcessiveResourceUsage or DependencyDied or Other or Freezer
        or PackageStateChange || Reason == Signaled && Status == Kill;

    /// <summary>
    /// The Android name of the reason, for the log.
    /// </summary>
    [JsonIgnore]
    public string ReasonName => Reason switch
    {
        0 => "UNKNOWN",
        ExitSelf => "EXIT_SELF",
        Signaled => "SIGNALED",
        LowMemory => "LOW_MEMORY",
        Crash => "CRASH",
        CrashNative => "CRASH_NATIVE",
        Anr => "ANR",
        7 => "INITIALIZATION_FAILURE",
        8 => "PERMISSION_CHANGE",
        9 => "EXCESSIVE_RESOURCE_USAGE",
        UserRequested => "USER_REQUESTED",
        UserStopped => "USER_STOPPED",
        12 => "DEPENDENCY_DIED",
        13 => "OTHER",
        14 => "FREEZER",
        15 => "PACKAGE_STATE_CHANGE",
        16 => "PACKAGE_UPDATED",
        _ => "REASON_" + Reason.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// Whether the app ended against the owner's will: a crash, a signal, an ANR or an unexplained exit.
    /// </summary>
    [JsonIgnore]
    public bool Unexpected => Reason is ExitSelf or Signaled or Crash or CrashNative or Anr or 0 or 7;
}

/// <summary>
/// Records new process exits in the diagnostic log once and keeps the latest for the Diagnostics screen.
/// </summary>
public sealed class ProcessExitLog(string directory, FileLoggerProvider logs, ILogger<ProcessExitLog> logger)
{
    /// <summary>
    /// How many exits the Diagnostics screen keeps.
    /// </summary>
    public const int Kept = 20;

    internal const int TraceLimit = 64 * 1024;
    private const int DescriptionLimit = 512;
    // Serializes recordings; the screen never waits for it.
    private readonly Lock _record = new();
    private volatile IReadOnlyList<ProcessExit>? _snapshot;

    private string StatePath => Path.Combine(directory, "exits.json");

    /// <summary>
    /// Raised after new exits are recorded, on the recording thread.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// The latest exits, newest first.
    /// </summary>
    /// <remarks>
    /// Returns the published snapshot at once: it never waits for a recording that reads traces.
    /// </remarks>
    public IReadOnlyList<ProcessExit> Recent() => _snapshot ??= Load().Exits.ToArray();

    /// <summary>
    /// Writes exits that are newer than the last recorded one to the crash log, with their traces, and remembers them.
    /// </summary>
    /// <remarks>
    /// Each exit counts as recorded only after its redacted record is on disk; an exit whose record could not be written is
    /// tried again at the next start.
    /// </remarks>
    /// <param name="exits">
    /// The exits Android reports, in any order.
    /// </param>
    /// <param name="trace">
    /// Reads the raw trace of an exit, or returns <see langword="null"/> when there is none.
    /// </param>
    /// <returns>
    /// The exits that were recorded now, oldest first.
    /// </returns>
    public IReadOnlyList<ProcessExit> Record(IEnumerable<ProcessExit> exits, Func<ProcessExit, byte[]?> trace)
    {
        var recorded = new List<ProcessExit>();
        lock (_record)
        {
            var state = Load();
            var known = state.Exits.Select(Key).ToHashSet();
            var fresh = exits.Where(exit => exit.Time > state.LastSeen || (exit.Time == state.LastSeen && !known.Contains(Key(exit))))
                .OrderBy(exit => exit.Time).ThenBy(exit => exit.Pid).ToList();
            foreach (var exit in fresh)
            {
                var safe = exit with { Description = Sanitize(exit.Description) };
                string? text = null;
                try
                {
                    if (trace(exit) is { Length: > 0 } bytes) text = TraceText(exit.Reason, bytes);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    logger.LogWarning("The trace of an earlier exit could not be read ({ErrorType}).", exception.GetType().Name);
                }
                var time = safe.Time.ToString("O", CultureInfo.InvariantCulture);
                var props = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Reason"] = safe.ReasonName,
                    ["Status"] = safe.Status.ToString(CultureInfo.InvariantCulture),
                    ["ExitTime"] = time,
                    ["Pid"] = safe.Pid.ToString(CultureInfo.InvariantCulture),
                    ["RssKb"] = safe.RssKb.ToString(CultureInfo.InvariantCulture),
                    ["PssKb"] = safe.PssKb.ToString(CultureInfo.InvariantCulture),
                    ["Description"] = safe.Description ?? "",
                };
                if (text is not null) props["Trace"] = LogRedactor.DiagnosticText(text, logs.Privacy);
                var entry = new DiagnosticEntry(logs.Clock.GetUtcNow(), "Warning", typeof(ProcessExitLog).FullName!, "process_exit",
                    $"Earlier process exit: {safe.ReasonName}, status {safe.Status}, at {time}, pid {safe.Pid}, rss {safe.RssKb} KB, pss {safe.PssKb} KB: {safe.Description}",
                    props);
                if (!logs.WriteNow(entry))
                {
                    logger.LogWarning("An earlier process exit could not be written; it is recorded at the next start.");
                    break;
                }
                state.Exits.Insert(0, safe);
                state.Exits = state.Exits.OrderByDescending(item => item.Time).Take(Kept).ToList();
                state.LastSeen = exit.Time;
                if (!Save(state)) break;
                recorded.Add(exit);
                _snapshot = state.Exits.ToArray();
            }
        }
        if (recorded.Count > 0) Changed?.Invoke();
        return recorded;
    }

    /// <summary>
    /// Formats a raw <c>ApplicationExitInfo</c> trace: a protobuf tombstone for native crashes, text for ANRs.
    /// </summary>
    public static string TraceText(int reason, byte[] bytes)
    {
        string text;
        if (reason == ProcessExit.CrashNative)
            text = TombstoneText.Format(bytes) ?? $"Unreadable tombstone, {bytes.Length} bytes.";
        else
            text = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, TraceLimit + 4));
        return text.Length > TraceLimit ? text[..TraceLimit] + Environment.NewLine + "[truncated]" : text;
    }

    private string? Sanitize(string? text)
    {
        if (text is null) return null;
        var safe = LogRedactor.DiagnosticText(text, logs.Privacy);
        return safe.Length > DescriptionLimit ? safe[..DescriptionLimit] : safe;
    }

    private static (long, int) Key(ProcessExit exit) => (exit.Time.ToUnixTimeMilliseconds(), exit.Pid);

    private ExitState Load()
    {
        try
        {
            if (File.Exists(StatePath))
                return JsonSerializer.Deserialize(File.ReadAllBytes(StatePath), ExitJson.Default.ExitState) ?? new ExitState();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning("The list of earlier exits could not be read ({ErrorType}).", exception.GetType().Name);
        }
        return new ExitState();
    }

    private bool Save(ExitState state)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var temporary = StatePath + ".tmp";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(state, ExitJson.Default.ExitState));
            File.Move(temporary, StatePath, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("The list of earlier exits could not be saved ({ErrorType}).", exception.GetType().Name);
            return false;
        }
    }

    internal sealed class ExitState
    {
        public DateTimeOffset LastSeen { get; set; } = DateTimeOffset.MinValue;
        public List<ProcessExit> Exits { get; set; } = [];
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ProcessExitLog.ExitState))]
internal sealed partial class ExitJson : JsonSerializerContext;
