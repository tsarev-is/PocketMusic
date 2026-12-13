using System.Globalization;
using System.Text;

namespace PocketMusic.Core.Library.Layout;

/// <summary>
/// What the layout needs to know about a track to place its file.
/// </summary>
/// <param name="Artist">
/// Track artist.
/// </param>
/// <param name="Title">
/// Track title.
/// </param>
/// <param name="Extension">
/// File extension with or without the dot (<c>mp3</c>, <c>.m4a</c>).
/// </param>
/// <param name="AlbumArtist">
/// Album artist; the track artist when absent.
/// </param>
/// <param name="Album">
/// Album title; a track without an album goes to <c>Singles</c>.
/// </param>
/// <param name="Year">
/// Release year.
/// </param>
/// <param name="TrackNo">
/// Track number.
/// </param>
/// <param name="DiscNo">
/// Disc number.
/// </param>
/// <param name="DiscCount">
/// Number of discs of the album; above 1 the file name starts with <c>&lt;D&gt;-&lt;NN&gt;</c>.
/// </param>
public sealed record LayoutRequest(
    string Artist,
    string Title,
    string Extension,
    string? AlbumArtist = null,
    string? Album = null,
    int? Year = null,
    int? TrackNo = null,
    int? DiscNo = null,
    int DiscCount = 1);

/// <summary>
/// Paths of files the app places into <c>Library/</c>:
/// <c>&lt;Album artist&gt;/&lt;Year&gt; - &lt;Album&gt;/&lt;NN&gt; - &lt;Title&gt;.&lt;ext&gt;</c>, without a year
/// <c>&lt;Album artist&gt;/&lt;Album&gt;/...</c>, without an album <c>&lt;Artist&gt;/Singles/&lt;Title&gt;.&lt;ext&gt;</c>.
/// </summary>
public static class LibraryLayout
{
    /// <summary>
    /// Longest name of one path component in UTF-8 bytes, extension included.
    /// </summary>
    public const int MaxComponentBytes = 120;

    /// <summary>
    /// Folder of tracks without an album.
    /// </summary>
    public const string SinglesFolder = "Singles";

    private static readonly char[] Forbidden = ['/', '\\', ':', '*', '?', '"', '<', '>', '|'];

    /// <summary>
    /// Path of the file relative to <c>Library/</c>.
    /// </summary>
    /// <param name="request">
    /// The track.
    /// </param>
    /// <returns>
    /// The relative path with <see cref="Path.DirectorySeparatorChar"/> separators.
    /// </returns>
    public static string GetRelativePath(LayoutRequest request)
    {
        var extension = NormalizeExtension(request.Extension);
        var title = string.IsNullOrWhiteSpace(request.Title) ? "_" : request.Title;
        if (string.IsNullOrWhiteSpace(request.Album))
        {
            return Path.Combine(SanitizeComponent(request.Artist), SinglesFolder, SanitizeComponent(title, extension));
        }

        var albumArtist = string.IsNullOrWhiteSpace(request.AlbumArtist) ? request.Artist : request.AlbumArtist;
        var album = request.Year is { } year
            ? year.ToString(CultureInfo.InvariantCulture) + " - " + request.Album
            : request.Album;

        var name = title;
        if (request.TrackNo is { } trackNo)
        {
            var number = trackNo.ToString("00", CultureInfo.InvariantCulture);
            name = request.DiscCount > 1
                ? $"{(request.DiscNo ?? 1).ToString(CultureInfo.InvariantCulture)}-{number} - {title}"
                : $"{number} - {title}";
        }

        return Path.Combine(SanitizeComponent(albumArtist), SanitizeComponent(album), SanitizeComponent(name, extension));
    }

    /// <summary>
    /// Absolute target path of the file.
    /// </summary>
    /// <param name="libraryRoot">
    /// Absolute path of <c>Library/</c>.
    /// </param>
    /// <param name="request">
    /// The track.
    /// </param>
    /// <returns>
    /// The absolute path; the file may already exist (see <see cref="NextFreePath"/>).
    /// </returns>
    public static string GetTargetPath(string libraryRoot, LayoutRequest request)
    {
        return Path.Combine(libraryRoot, GetRelativePath(request));
    }

    /// <summary>
    /// The first free variant of <paramref name="path"/>: the path itself, then <c>name (2).ext</c>, <c>name (3).ext</c>...
    /// The existing file is never overwritten.
    /// </summary>
    /// <param name="path">
    /// Wanted absolute path.
    /// </param>
    /// <param name="exists">
    /// Whether a path is taken (on disk or reserved).
    /// </param>
    /// <returns>
    /// A path for which <paramref name="exists"/> is <see langword="false"/>.
    /// </returns>
    public static string NextFreePath(string path, Func<string, bool> exists)
    {
        if (!exists(path))
        {
            return path;
        }

        var directory = Path.GetDirectoryName(path) ?? "";
        var extension = Path.GetExtension(path);
        var stem = Path.GetFileNameWithoutExtension(path);
        for (var n = 2; ; n++)
        {
            var suffix = $" ({n.ToString(CultureInfo.InvariantCulture)})";
            var budget = MaxComponentBytes - Encoding.UTF8.GetByteCount(suffix) - Encoding.UTF8.GetByteCount(extension);
            var candidate = Path.Combine(directory, TruncateUtf8(stem, budget).TrimEnd(' ', '.') + suffix + extension);
            if (!exists(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>
    /// Makes a safe name of one path component: forbidden and control characters and a leading dot become <c>_</c>, trailing
    /// dots and spaces are dropped, the name is cut to <see cref="MaxComponentBytes"/> UTF-8 bytes keeping the extension.
    /// </summary>
    /// <param name="name">
    /// Name without the extension.
    /// </param>
    /// <param name="extension">
    /// Extension with the dot, kept whole; <see langword="null"/> for folders.
    /// </param>
    /// <returns>
    /// The safe component.
    /// </returns>
    public static string SanitizeComponent(string name, string? extension = null)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var c in name.Trim())
        {
            builder.Append(char.IsControl(c) || Array.IndexOf(Forbidden, c) >= 0 ? '_' : c);
        }

        var cleaned = builder.ToString().TrimEnd(' ', '.');
        if (cleaned.Length == 0)
        {
            cleaned = "_";
        }
        else if (cleaned[0] == '.')
        {
            // The scanner skips names that start with a dot, so the file would never be indexed.
            cleaned = "_" + cleaned[1..];
        }

        extension ??= "";
        var budget = MaxComponentBytes - Encoding.UTF8.GetByteCount(extension);
        cleaned = TruncateUtf8(cleaned, budget).TrimEnd(' ', '.');
        return (cleaned.Length == 0 ? "_" : cleaned) + extension;
    }

    private static string NormalizeExtension(string extension)
    {
        var trimmed = extension.Trim().TrimStart('.').ToLowerInvariant();
        return trimmed.Length == 0 ? "" : "." + trimmed;
    }

    private static string TruncateUtf8(string value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
        {
            return value;
        }

        var bytes = 0;
        var end = 0;
        var enumerator = StringInfo.GetTextElementEnumerator(value);
        while (enumerator.MoveNext())
        {
            var element = enumerator.GetTextElement();
            var size = Encoding.UTF8.GetByteCount(element);
            if (bytes + size > maxBytes)
            {
                break;
            }

            bytes += size;
            end += element.Length;
        }

        return value[..end];
    }
}
