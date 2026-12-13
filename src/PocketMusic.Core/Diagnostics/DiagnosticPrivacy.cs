using System.Text.RegularExpressions;

namespace PocketMusic.Core.Diagnostics;

/// <summary>
/// Removes sensitive values from diagnostic messages and exported reports.
/// </summary>
public sealed partial class DiagnosticPrivacy(Func<string, string> redactSecrets, string filesDirectory)
{
    private const string Hidden = "[скрыто]";

    // Match a whole header, including separators inside cookie and authorization values.
    [GeneratedRegex("""(?im)\b(?:Authorization|Proxy-Authorization|Cookie|Set-Cookie)'?[ \t]*[:=][^\r\n]*(?:\r?\n[ \t]+[^\r\n]*)*""")]
    private static partial Regex Headers();

    [GeneratedRegex("""(?i)https?://[^\s"'<>]+""")]
    private static partial Regex Url();

    [GeneratedRegex("""(?i)([?&]|\b)(signature|sig|lsig|expire|token|key|pot|ip|sparams|lsparams|policy|X-Amz-[\w-]+|access_token|api_key)=([^&\s"'<>]*)""")]
    private static partial Regex SignedParameter();

    [GeneratedRegex("""(?i)([?&](?:q|query|search_query)=)([^&\s"'<>]+)""")]
    private static partial Regex SearchParameter();

    [GeneratedRegex("""(?im)\b(?:ytsearch\d*|search query|query)\s*:\s*[^\r\n]+""")]
    private static partial Regex SearchText();

    [GeneratedRegex("""(?im)(["']?\b(?:channel(?:[ _]?name)?|uploader|канал)["']?\s*[:=]\s*)("(?:\\.|[^"\\])*"|'[^']*'|[^\r\n;|]+)""")]
    private static partial Regex Channel();

    [GeneratedRegex("""(?i)("(?:query|search_query|searchQuery|password|token|key|session|secret|signature|cookie|set-cookie|authorization|proxy-authorization)"\s*:\s*)"(?:\\.|[^"\\])*" """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex PrivateJsonField();

    private readonly Regex _paths = PathPattern(filesDirectory);

    private static Regex PathPattern(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var root = directory.TrimEnd('/');
        ArgumentException.ThrowIfNullOrEmpty(root);
        var start = """(?:/(?:[^/\s"'<>]+/)*Music/PocketMusic|Music/PocketMusic|""" + Regex.Escape(root) + """)(?=/|\b)""";
        // Quotes delimit a complete path, even if a folder name looks like diagnostic text.
        var quoted = """(?<quote>["'])""" + start + """(?:/(?:(?!\k<quote>)[^\r\n])*)?\k<quote>""";
        var bare = start + """(?:/[^\r\n"'<>|]*?)?(?=$|[\r\n"'<>|]|[ ,;]+(?:[\w-]+[:=]|[A-Z]+-[0-9]+|(?i:reason|error|errno|status|code)\s+-?\d+\b))""";
        return new Regex(quoted + "|" + bare, RegexOptions.CultureInvariant | RegexOptions.Multiline);
    }

    /// <summary>
    /// Redacts credentials, search text and signed URL fields before a message reaches a log provider.
    /// </summary>
    public string ForLog(string message, IEnumerable<KeyValuePair<string, object?>>? properties = null)
    {
        if (properties is not null)
        {
            foreach (var (name, value) in properties)
            {
                if (value is not string { Length: > 0 } text)
                    continue;
                var replacement = IsSearchText(name) ? $"[длина: {text.Length}]" : name.ToLowerInvariant() switch
                {
                    "password" or "token" or "key" or "secret" or "session" or "cookie" or "authorization" => Hidden,
                    _ => null,
                };
                if (replacement is not null)
                    message = message.Replace(text, replacement, StringComparison.Ordinal);
            }
        }

        message = redactSecrets(message);
        message = Url().Replace(message, match =>
        {
            var url = match.Value;
            var query = url.IndexOf('?');
            if (query < 0 || !SignedParameter().IsMatch(url, query))
                return url;

            // Preserve ordinary metadata such as format ID. Drop signature and expiry fields entirely.
            var safe = url[(query + 1)..].Split('&').Where(field => !SignedParameter().IsMatch(field));
            var remaining = string.Join('&', safe);
            return remaining.Length == 0 ? url[..query] : url[..(query + 1)] + remaining;
        });
        message = PrivateJsonField().Replace(message, "$1\"" + Hidden + "\"");
        message = Headers().Replace(message, Hidden);
        message = SignedParameter().Replace(message, "$1$2=" + Hidden);
        message = SearchParameter().Replace(message, m => m.Groups[1].Value + Hidden);
        return SearchText().Replace(message, Hidden);
    }

    internal static bool IsSearchText(string name) =>
        name.ToLowerInvariant() is "query" or "search_query" or "searchquery" or "searchtext";

    /// <summary>
    /// Applies log redaction and optionally hides local paths and channel names.
    /// </summary>
    public string ForExport(string report, bool hidePathsAndChannels = true)
    {
        var safe = ForLog(report);
        return hidePathsAndChannels ? HideIdentifiers(safe) : safe;
    }

    internal string HideIdentifiers(string text)
    {
        var withoutPaths = _paths.Replace(text, match => match.Groups["quote"].Value + "<путь>" + match.Groups["quote"].Value);
        return Channel().Replace(withoutPaths, match =>
        {
            var quote = match.Groups[2].Value[0];
            var channel = quote is '\'' or '"' ? $"{quote}<канал>{quote}" : "<канал>";
            return match.Groups[1].Value + channel;
        });
    }
}
