using System.Globalization;
using System.Text.RegularExpressions;

namespace PocketMusic.Core.Diagnostics;

/// <summary>
/// Removes secrets from log records and optional identifying text from exports.
/// </summary>
public static partial class LogRedactor
{
    private const string Mask = "***";

    private static readonly HashSet<string> SecretSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "passwd", "secret", "token", "key", "session", "cookie", "authorization", "signature", "credential",
        "apikey", "accesskey", "privatekey", "signingkey", "encryptionkey", "clientsecret", "accesstoken", "refreshtoken",
    };

    [GeneratedRegex(@"\p{Lu}+(?=\p{Lu}\p{Ll}|[^\p{L}]|$)|\p{Lu}?\p{Ll}+|\p{L}+")]
    private static partial Regex NameSegments();

    [GeneratedRegex(@"\b(?:proxy-authorization|authorization|set-cookie|cookie)[ \t]*:[^\r\n]*(?:\r?\n[ \t]+[^\r\n]*)*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Headers();

    // A credential header with its folded continuation lines, but never the stack frames (.NET «at», Java «\tat», tombstone
    // «#00 pc», «--- End of inner exception», «... 12 more») that follow a header quoted in an exception message.
    [GeneratedRegex(@"\b(?:proxy-authorization|authorization|set-cookie|cookie)'?[ \t]*[:=][^\r\n]*(?:\r?\n(?![ \t]*(?:at[ \t]|---|\.\.\.|#\d))[ \t]+[^\r\n]*)*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StackHeaders();

    [GeneratedRegex("""(?<address>\bhttps?://[^\s<>"'?#]+)\?(?<query>[^\s<>"'#]*)(?:\#[^\s<>"']*)?""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlQueries();

    [GeneratedRegex(@"(?:^|[&;])(?:token|access_token|sig|signature|key|expire|expires|policy|x-amz-[\w-]+|x-goog-[\w-]+)=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SignedQuery();

    [GeneratedRegex("""([?&;](?:token|access_token|sig|signature|key|expire|expires|policy)=)[^\s&#;<>"']*""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QueryValues();

    [GeneratedRegex("""(?:/(?:storage|data|sdcard|mnt)/)[^\r\n<>"'|]*""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DevicePaths();

    [GeneratedRegex("""(?<![^\r\n"'<>:,;|=])[^\r\n"'<>:,;|=]+\.(?:mp3|m4a|flac|ogg|opus|webm|wav|wma|oga|aac|zip|m3u8)(?![\p{L}\p{N}])""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MediaNames();

    /// <summary>
    /// Recognizes setting and log property names that carry secrets.
    /// </summary>
    public static bool IsSecret(string name)
    {
        var segments = NameSegments().Matches(name);
        for (var index = 0; index < segments.Count; index++)
        {
            var segment = segments[index].Value;
            if (!SecretSegments.Contains(segment)) continue;
            if (segment.Equals("key", StringComparison.OrdinalIgnoreCase) && index + 1 < segments.Count &&
                segments[index + 1].Value.Equals("count", StringComparison.OrdinalIgnoreCase)) continue;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Redacts authorization headers and signed query data.
    /// </summary>
    public static string Secrets(string text)
    {
        text = Headers().Replace(text, Mask);
        text = UrlQueries().Replace(text, match => SignedQuery().IsMatch(Uri.UnescapeDataString(match.Groups["query"].Value))
            ? match.Groups["address"].Value + "?" + Mask : match.Value);
        return QueryValues().Replace(text, "$1" + Mask);
    }

    internal static string? PrivacyMask(string name)
    {
        if (name.EndsWith("Path", StringComparison.OrdinalIgnoreCase) || name.Equals("Folder", StringComparison.OrdinalIgnoreCase))
            return "<path>";
        if (name.EndsWith("Name", StringComparison.OrdinalIgnoreCase) || name.EndsWith("Title", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Channel", StringComparison.OrdinalIgnoreCase) || name.Equals("Uploader", StringComparison.OrdinalIgnoreCase)
            || name.Equals("File", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Album", StringComparison.OrdinalIgnoreCase) || name.Equals("Artist", StringComparison.OrdinalIgnoreCase))
            return "<name>";
        return null;
    }

    internal static string PathsAndNames(string text) => MediaNames().Replace(DevicePaths().Replace(text, "<path>"), "<name>");

    private static string ReplaceValues(string text, IEnumerable<(string Value, string Mask)> replacements)
    {
        foreach (var (value, mask) in replacements.Where(entry => entry.Value.Length > 0).OrderByDescending(entry => entry.Value.Length))
            text = text.Replace(value, mask, StringComparison.Ordinal);
        return text;
    }

    internal static DiagnosticEntry Scrub(DiagnosticEntry entry, DiagnosticPrivacy? privacy = null)
    {
        var replacements = entry.Props.Where(prop => PrivacyMask(prop.Key) is not null)
            .Select(prop => (prop.Value, PrivacyMask(prop.Key)!)).ToArray();
        string ScrubText(string text)
        {
            var masked = ReplaceValues(text, replacements);
            return PathsAndNames(privacy?.HideIdentifiers(masked) ?? masked);
        }
        return entry with
        {
            Message = ScrubText(entry.Message),
            Props = entry.Props.ToDictionary(prop => prop.Key, prop => PrivacyMask(prop.Key) ?? ScrubText(prop.Value), StringComparer.Ordinal),
        };
    }

    /// <summary>
    /// Formats a Release logcat line with redacted text, exception type and stack frames.
    /// </summary>
    /// <remarks>
    /// Exception messages and inner exception text can carry unstructured secrets.
    /// </remarks>
    public static string ForLogcat<T>(T state, string message, Exception? exception, DiagnosticPrivacy? privacy = null)
    {
        var sanitized = Capture(state, message, privacy).Message;
        if (exception is null) return sanitized;
        sanitized += $" ({exception.GetType().Name})";
        return exception.StackTrace is { } stack ? sanitized + Environment.NewLine + SafeText(stack, privacy) : sanitized;
    }

    /// <summary>
    /// Redacts a whole stack or trace: complete credential headers first (with their continuation lines, but not the stack
    /// frames after them), then every other secret, over the full text so that no value is split across lines.
    /// </summary>
    internal static string DiagnosticText(string text, DiagnosticPrivacy? privacy) =>
        SafeText(StackHeaders().Replace(text, Mask), privacy);

    internal static string SafeText(string text, DiagnosticPrivacy? privacy,
        IEnumerable<KeyValuePair<string, object?>>? properties = null)
    {
        var safe = Secrets(text);
        return privacy?.ForLog(safe, properties) ?? safe;
    }

    internal static (string Message, Dictionary<string, string> Props) Capture<T>(T state, string message, DiagnosticPrivacy? privacy = null)
    {
        var props = state is IEnumerable<KeyValuePair<string, object?>> values
            ? values.Where(pair => pair.Key != "{OriginalFormat}").ToArray()
            : [];
        var strings = props.Select(pair =>
            (pair.Key, Value: Convert.ToString(pair.Value, CultureInfo.InvariantCulture) ?? "")).ToArray();
        var secrets = strings.Where(prop => IsSecret(prop.Key)).Select(prop => (prop.Value, Mask)).ToArray();
        var sanitized = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in strings)
        {
            if (privacy is null || !DiagnosticPrivacy.IsSearchText(prop.Key))
                sanitized[prop.Key] = IsSecret(prop.Key) ? Mask : SafeText(ReplaceValues(prop.Value, secrets), privacy, props);
        }
        return (SafeText(ReplaceValues(message, secrets), privacy, props), sanitized);
    }
}
