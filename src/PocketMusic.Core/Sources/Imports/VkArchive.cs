using System.Text;
using System.Text.RegularExpressions;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Resources;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Sources.Imports;

public sealed record VkSkip(string Page, string Reason, int Rows);

public sealed record VkArchiveReport(int Pages, int Rows, IReadOnlyList<VkSkip> Details, string Structure);

/// <summary>
/// The ZIP directory is the only source of information about non-music sections.
/// Raw page names belong to the local detail list only, never to the clipboard report.
/// </summary>
internal static class VkArchive
{
    internal const int DirectoryLimit = 200_000;
    private static readonly string[] Music = ["audio", "audios", "music", "аудиозаписи", "музыка", "audio_playlists"];
    private static readonly string[] Sections = [.. Music, "messages", "photos", "wall", "friends", "profile",
        "videos", "video", "documents", "docs", "payments", "groups"];

    private static string Root(string name)
    {
        var index = name.IndexOfAny(['/', '\\']);
        return index < 0 ? "" : name[..index].ToLowerInvariant();
    }

    internal static bool IsSection(string name) => Sections.Contains(Root(name));

    internal static bool IsPage(string name) => Music.Contains(Root(name)) &&
        (name.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".htm", StringComparison.OrdinalIgnoreCase));

    internal static bool UnsafePath(string name)
    {
        if (!ZipExtractor.IsUnsafePath(name))
            return false;
        var path = name.Replace('\\', '/');
        return Music.Contains(Root(name)) || path.Split('/').Any(part => Music.Contains(part, StringComparer.OrdinalIgnoreCase))
            || !IsSection(name);
    }

    internal static async Task<LibraryExport> ReadAsync<T>(IEnumerable<T> entries, Func<T, string> nameOf, Func<T, Stream> open,
        IProgress<ParseProgress>? progress, CancellationToken token)
    {
        const ExportArchiveKind kind = ExportArchiveKind.VkArchive;
        // The owner reads the reasons in the report.
        var unknown = CoreStrings.Imports_VkUnknownPage;
        var missing = CoreStrings.Imports_VkNoName;
        var invalid = CoreStrings.Imports_VkBadRow;
        var empty = new LibraryExport(kind, ExportProblem.None, "", false, [], [], [], []);
        var roots = new Dictionary<string, int>();
        var pages = new List<T>();
        var jsonPages = 0;
        var count = 0;
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            var name = nameOf(entry);
            if (++count > DirectoryLimit || UnsafePath(name))
                return empty with { Problem = ExportProblem.Unsafe };
            var root = SafeRoot(name);
            roots[root] = roots.GetValueOrDefault(root) + 1;
            if (!IsPage(name))
            {
                if (Music.Contains(root) && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    jsonPages++;
                continue;
            }
            if (pages.Count == ZipLimits.Default.MaxEntries)
                return empty with { Problem = ExportProblem.Unsafe };
            pages.Add(entry);
        }
        if (!roots.Keys.Any(Music.Contains))
            return empty with { Problem = ExportProblem.VkNoMusic };

        var report = new StringBuilder();
        foreach (var (root, total) in roots)
            report.AppendLine(CoreText.Format(CoreStrings.Imports_VkEntries, root, total));

        if (jsonPages > 0)
            report.AppendLine(CoreText.Format(CoreStrings.Imports_VkJson, jsonPages));
        var saved = new List<ExportTrack>();
        var playlists = new List<ExportPlaylist>();
        var lists = new Dictionary<string, List<ExportTrack>>();
        var skipped = new List<VkSkip>();
        var types = new Dictionary<string, (int Pages, int Rows)>();
        var done = 0;
        var recognized = false;
        foreach (var entry in pages.OrderBy(nameOf, NaturalComparer.Instance))
        {
            token.ThrowIfCancellationRequested();
            var name = nameOf(entry);
            await using var stream = open(entry);
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory, token).ConfigureAwait(false);
            if (stream is LimitedEntryStream limited)
            {
                if (limited.BrokeLimit)
                    return empty with { Problem = ExportProblem.Unsafe };
                if (!limited.Complete(memory.GetBuffer().AsSpan(0, (int)memory.Length)))
                    return empty with { Problem = ExportProblem.Corrupt };
            }
            var (text, encoding) = ExportEncoding.DecodePage(memory.GetBuffer().AsSpan(0, (int)memory.Length));
            var path = name.Replace('\\', '/').ToLowerInvariant();
            var file = Path.GetFileNameWithoutExtension(path);
            var playlist = path.Contains("playlist", StringComparison.Ordinal) || path.Contains("плейлист", StringComparison.Ordinal);
            var page = VkMarkup.Parse(text, playlist, token);
            var listPage = Regex.IsMatch(file, @"^(?:audios?|music|аудиозаписи|музыка|tracks)(?:[_-]?\d+)?$");
            string type;
            if (page.LinksOnly || file == "index" && !page.HasRows)
                type = CoreStrings.Imports_VkContents;
            else if (page.Title is { } title)
            {
                type = CoreStrings.Imports_VkPlaylist;
                // Without a stable ID, join only explicitly paginated siblings.
                var key = page.Id ?? Regex.Replace(path[..path.LastIndexOf('.')], @"(?:[_-]page[_-]?\d+|/page\d+)$", "") + "\n" + title;
                if (!lists.TryGetValue(key, out var tracks))
                {
                    lists[key] = tracks = [];
                    playlists.Add(new(title, tracks) { SourceId = page.Id });
                }
                tracks.AddRange(page.Tracks);
            }
            else if (!playlist && (page.Tracks.Count > 0 || listPage || page.Missing > 0))
            {
                type = CoreStrings.Imports_VkTracks;
                saved.AddRange(page.Tracks);
            }
            else
                type = unknown;

            var relative = name.Replace('\\', '/').Split('/', 2)[1];
            if (type == unknown)
                skipped.Add(new(relative, unknown, page.RowCount));
            else
            {
                recognized = true;
                if (page.Missing > 0)
                    skipped.Add(new(relative, missing, page.Missing));
                if (page.Invalid > 0)
                    skipped.Add(new(relative, invalid, page.Invalid));
            }

            var counts = types.GetValueOrDefault(type);
            types[type] = (counts.Pages + 1, counts.Rows + page.RowCount);
            report.AppendLine(CoreText.Format(CoreStrings.Imports_VkPage, Template(path), encoding, type, page.RowCount));
            foreach (var sample in page.Samples)
                report.AppendLine(sample);
            progress?.Report(new(++done, pages.Count));
        }

        foreach (var (type, counts) in types)
            report.AppendLine(CoreText.Format(CoreStrings.Imports_VkTotal, type, counts.Pages, counts.Rows));
        foreach (var group in skipped.GroupBy(skip => skip.Reason))
            report.AppendLine(CoreText.Format(CoreStrings.Imports_VkTotal, group.Key, group.Count(), group.Sum(skip => skip.Rows)));
        var details = new VkArchiveReport(skipped.Count(skip => skip.Reason == unknown),
            skipped.Where(skip => skip.Reason != unknown).Sum(skip => skip.Rows), skipped, report.ToString());
        var failed = saved.Count == 0 && playlists.All(list => list.Tracks.Count == 0) && (!recognized || skipped.Count > 0);
        return new(kind, failed ? ExportProblem.VkUnknownFormat : ExportProblem.None, "", false, playlists, saved, [], [])
            { Skipped = details };
    }

    private static string SafeRoot(string name) => Root(name) switch
    {
        "" => "/",
        var root when Sections.Contains(root) => root,
        _ => CoreStrings.Imports_VkName,
    };

    private static string Template(string path)
    {
        var parts = path.Split('/');
        for (var i = 1; i < parts.Length; i++)
        {
            var extension = i == parts.Length - 1 ? Path.GetExtension(parts[i]) : "";
            var stem = Regex.Replace(parts[i][..^extension.Length], @"\d+", "N");
            var known = Regex.IsMatch(stem, @"^(?:audio_playlists?|audios?|music|аудиозаписи|музыка|playlists?|плейлисты?|index|tracks|page|N)(?:[_-]?(?:page|N))*$");
            parts[i] = (known ? stem : CoreStrings.Imports_VkName) + extension;
        }
        return string.Join('/', parts);
    }
}
