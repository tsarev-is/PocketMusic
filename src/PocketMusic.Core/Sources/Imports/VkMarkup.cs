using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using PocketMusic.Core.Resources;

namespace PocketMusic.Core.Sources.Imports;

/// <summary>
/// Scans a page without a browser or resource loader. Only the current block and
/// its open elements are retained. The class vocabulary is provisional until the device check.
/// </summary>
internal sealed class VkMarkup
{
    private static readonly string[] Rows = ["audio", "audio_row", "audio_item", "track", "track_row", "audio-row", "item", "row"];
    private static readonly string[] Artists = ["artist", "performer", "author", "audio_artist", "audio__artist", "audio_performer", "audio__performer", "audio_row__performers", "track_artist"];
    private static readonly string[] Titles = ["title", "track_title", "audio_title", "audio__title", "audio_row__title_inner", "song"];
    private static readonly string[] Times = ["duration", "time", "audio_duration", "audio__duration", "audio_row__duration"];
    private static readonly string[] Headings = ["playlist_title", "playlist__title", "playlist-name", "playlist_name", "playlist-title"];
    private static readonly string[] Ignored = ["date", "owner", "owner_id", "profile", "user", "audio_id", "audio_date", "added_at", "cover", "item__tertiary", "user_name", "owner_name"];
    private static readonly string[] KnownClasses = [.. Rows, .. Artists, .. Titles, .. Times, .. Headings, .. Ignored,
        "audio_list", "playlist", "page_block", "item__main", "item__header", "item__content", "data", "value"];
    private static readonly Regex Attributes = new("""(?i)\s(class|href)\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s>]+))""");
    private static readonly Regex Duration = new(@"(?:^|\s)(?:([0-9]{1,3}):)?([0-9]{1,3}):([0-5][0-9])$");
    private static readonly Regex Separator = new(@"(?:^|\s)[-\u2013\u2014](?:\s|$)");
    private static readonly Regex PlaylistPath = new(@"(?i)/(?:audio_)?playlists?[/_]?-?[0-9]+_(?<number>[0-9]+)/?$");
    private static readonly Regex PlaylistParameter = new(@"(?i)(?:^\?|&)playlist_id=(?:-?[0-9]+_)?(?<number>[0-9]+)(?:&|$)");

    internal List<ExportTrack> Tracks { get; } = [];
    internal List<string> Samples { get; } = [];
    internal int Missing { get; private set; }
    internal int Invalid { get; private set; }
    internal string? Title { get; private set; }
    internal string? Id { get; private set; }
    internal int RowCount => Tracks.Count + Missing + Invalid;
    internal bool HasRows => RowCount > 0;
    internal bool LinksOnly => _links && !HasRows;

    private readonly Stack<Element> _stack = [];
    private bool _links;
    private bool _playlist;
    private bool _conflictingIds;

    private enum Role { Inline, Block, Row, Artist, Title, Duration, Heading, Ignore }

    private sealed class Element(string tag, Role role)
    {
        internal readonly string Tag = tag;
        internal readonly Role Role = role;
        internal readonly StringBuilder Text = new();
        internal readonly StringBuilder Sample = new();
        internal string? Artist;
        internal string? Title;
        internal string? Time;
        internal bool Link;
        internal bool Plain;
        internal bool NestedRows;
    }

    internal static VkMarkup Parse(string html, bool playlist, CancellationToken token)
    {
        var page = new VkMarkup { _playlist = playlist };
        page._stack.Push(new("body", Role.Block));
        for (var i = 0; i < html.Length;)
        {
            token.ThrowIfCancellationRequested();
            var start = html.IndexOf('<', i);
            if (start < 0)
                start = html.Length;
            page.Text(html[i..start]);
            if (start == html.Length)
                break;
            if (html.AsSpan(start).StartsWith("<!--"))
            {
                var end = html.IndexOf("-->", start + 4, StringComparison.Ordinal);
                if (end < 0) break;
                i = end + 3;
                continue;
            }

            var close = TagEnd(html, start + 1);
            if (close == html.Length)
                break;
            i = close + 1;
            var raw = html[(start + 1)..close].Trim();
            var tag = raw.AsSpan().TrimStart('/');
            var boundary = tag.IndexOfAny(" \t\n\r/");
            var name = (boundary < 0 ? tag : tag[..boundary]).ToString().ToLowerInvariant();
            if (name.Length == 0 || name[0] is '!' or '?')
                continue;
            if (raw.StartsWith('/'))
            {
                if (page._stack.Any(element => element.Tag == name))
                    while (page._stack.Count > 1 && page.Close() != name) { }
                continue;
            }
            if (name is "script" or "style")
            {
                var end = html.IndexOf("</" + name, i, StringComparison.OrdinalIgnoreCase);
                if (end < 0) break;
                i = TagEnd(html, end) + 1;
                continue;
            }
            if (name is "img" or "meta" or "link" or "hr" or "br" or "input" or "source" or "wbr" || raw.EndsWith('/'))
                continue;
            // HTML permits an omitted end tag on successive list items and table rows.
            if (name is "li" or "tr" or "p" && page._stack.Peek().Tag == name)
                page.Close();
            if (page._stack.Count >= 128)
            {
                page.Invalid++;
                break;
            }
            page.Open(name, raw);
        }
        while (page._stack.Count > 0)
            page.Close();
        return page;
    }

    private static int TagEnd(string html, int start)
    {
        char quote = '\0';
        for (var i = start; i < html.Length; i++)
        {
            if (quote != '\0')
            {
                if (html[i] == quote) quote = '\0';
            }
            else if (html[i] is '"' or '\'') quote = html[i];
            else if (html[i] == '>') return i;
        }
        return html.Length;
    }

    private static string? PlaylistKey(string href)
    {
        // Relative navigation and page numbers are local to one export.
        if (!Uri.TryCreate(href, UriKind.Absolute, out var address) ||
            address.Scheme is not ("https" or "http") || address.Host is not ("vk.com" or "vk.ru") ||
            address.UserInfo.Length != 0 || !address.IsDefaultPort)
            return null;

        var match = PlaylistPath.Match(address.AbsolutePath);
        if (!match.Success)
            match = PlaylistParameter.Match(address.Query);
        if (!match.Success)
            return null;

        // Only the playlist number is stable across renames and independent of the owner.
        var bytes = Encoding.UTF8.GetBytes(match.Groups["number"].Value);
        return "vkh:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private static string SafeTag(string tag) => tag is "div" or "li" or "tr" or "td" or "span" or "p" or "b"
        or "strong" or "a" or "section" or "article" ? tag : "?";

    private void Open(string tag, string raw)
    {
        string[] classes = [];
        string? href = null;
        foreach (Match attribute in Attributes.Matches(raw))
        {
            var value = attribute.Groups.Cast<Group>().Skip(2).First(g => g.Success).Value;
            if (attribute.Groups[1].Value.Equals("class", StringComparison.OrdinalIgnoreCase))
                classes = value.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            else if (tag == "a")
                href = WebUtility.HtmlDecode(value);
        }

        bool Has(string[] aliases) => classes.Any(aliases.Contains);
        var parent = _stack.Peek();
        var inRow = _stack.Any(element => element.Role == Role.Row);
        var role = parent.Role == Role.Ignore || tag is "head" or "nav" or "footer" || Has(Ignored) ? Role.Ignore
            : Has(Headings) || !inRow && tag is "h1" or "h2" ? Role.Heading
            : Has(Artists) ? Role.Artist
            : Has(Titles) ? Role.Title
            : Has(Times) ? Role.Duration
            : tag == "time" ? Role.Ignore
            : !inRow && Has(Rows) ? Role.Row
            : !inRow && tag is "li" or "tr" or "p" or "div" or "section" or "article" ? Role.Block
            : Role.Inline;

        if (role == Role.Heading && Has(Headings))
            _playlist = true;
        if (href is not null && role != Role.Ignore && !inRow && _playlist && !_conflictingIds &&
            PlaylistKey(href) is { } key)
        {
            // Conflicting links cannot identify this page. Fall back to the alias and owner choice.
            _conflictingIds = Id is not null && Id != key;
            Id = _conflictingIds ? null : key;
        }

        var element = new Element(tag, role) { Link = href is not null };
        if (Samples.Count < 3)
        {
            element.Sample.Append('<').Append(SafeTag(tag));
            foreach (var name in classes.Take(4))
                element.Sample.Append('.').Append(KnownClasses.Contains(name) ? name : "?");
            element.Sample.Append('>');
        }
        _stack.Push(element);
    }

    private void Text(string raw)
    {
        var element = _stack.Peek();
        if (element.Role == Role.Ignore || string.IsNullOrWhiteSpace(raw))
            return;
        var text = Regex.Replace(WebUtility.HtmlDecode(raw).Trim(), @"\s+", " ");
        if (text.Length == 0) return;
        if (element.Text.Length > 0) element.Text.Append(' ');
        element.Text.Append(text);
        element.Plain = true;
        if (Samples.Count < 3 && element.Sample.Length < 512)
        {
            var time = Duration.Match(text);
            var length = time.Success ? time.Index : text.Length;
            if (length > 0)
                element.Sample.Append(CoreText.Format(CoreStrings.Imports_VkText, length));
            if (time.Success)
                element.Sample.Append(time.Groups[1].Success ? "[h:mm:ss]" : "[m:ss]");
        }
    }

    private string Close()
    {
        var child = _stack.Pop();
        if (child.Role == Role.Ignore) return child.Tag;
        if (Samples.Count < 3 && child.Sample.Length > 0)
            child.Sample.Append("</").Append(SafeTag(child.Tag)).Append('>');
        var text = child.Text.ToString().Trim();
        if (child.Role == Role.Heading)
        {
            if (_playlist && Usable(text))
                Title ??= text;
            return child.Tag;
        }
        var parent = _stack.Count > 0 ? _stack.Peek() : null;
        if (child.Role is Role.Row or Role.Block && !child.NestedRows)
        {
            var fields = child.Artist != null || child.Title != null;
            var row = child.Role == Role.Row || fields || text.Length > 0 && (child.Plain || Separator.IsMatch(text));
            if (row)
            {
                ReadRow(child, text, fields);
                if (Samples.Count < 3) Samples.Add(child.Sample.ToString());
                if (parent != null) parent.NestedRows = true;
                return child.Tag;
            }
            _links |= child.Link;
        }
        if (parent != null)
        {
            parent.NestedRows |= child.NestedRows;
            if (!child.NestedRows)
            {
                if (child.Role == Role.Artist) parent.Artist = text;
                else if (child.Role == Role.Title) parent.Title = text;
                else if (child.Role == Role.Duration) parent.Time = text;
                else
                {
                    parent.Artist ??= child.Artist;
                    parent.Title ??= child.Title;
                    parent.Time ??= child.Time;
                    if (text.Length > 0)
                    {
                        if (parent.Text.Length > 0) parent.Text.Append(' ');
                        parent.Text.Append(text);
                    }
                }
                parent.Link |= child.Link;
                parent.Plain |= child.Plain && child.Tag != "a";
                if (Samples.Count < 3 && parent.Sample.Length < 512)
                    parent.Sample.Append(child.Sample);
            }
        }
        return child.Tag;
    }

    private void ReadRow(Element row, string text, bool fields)
    {
        var artist = row.Artist;
        var title = row.Title;
        long? duration = null;
        var time = Duration.Match(row.Time ?? text);
        if (time.Success)
        {
            var hours = time.Groups[1].Success ? int.Parse(time.Groups[1].Value) : 0;
            duration = (hours * 3600L + int.Parse(time.Groups[2].Value) * 60L + int.Parse(time.Groups[3].Value)) * 1000;
            if (row.Time == null && !fields)
                text = text[..time.Index].Trim();
        }
        if (!fields)
        {
            var separator = Separator.Match(text);
            if (!separator.Success)
            {
                Invalid++;
                return;
            }
            artist = text[..separator.Index].Trim();
            title = text[(separator.Index + separator.Length)..].Trim();
        }
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title))
            Missing++;
        else if (!Usable(artist) || !Usable(title))
            Invalid++;
        else
            Tracks.Add(new(artist, title, null, duration, null, null));
    }

    private static bool Usable(string text) => text.Length > 0 && !text.Contains("://") &&
        !text.Contains("vk.com/", StringComparison.OrdinalIgnoreCase);
}
