using PocketMusic.Core.Acquisition;

namespace PocketMusic.Core.Sharing;

/// <summary>
/// The message about one track: its names, the address the app of the other person reads, and how to use an address no messenger opens.
/// </summary>
public static class SharedTrackText
{
    /// <summary>
    /// Writes the message.
    /// </summary>
    /// <param name="share">
    /// The track, with its page or its file.
    /// </param>
    /// <param name="fileHint">
    /// The line that tells what to do with the link to a file.
    /// </param>
    /// <returns>
    /// The text, or <see langword="null"/> when there is nothing to share.
    /// </returns>
    public static string? Build(TrackShare share, string fileHint)
    {
        var names = Names(share.Artist, share.Title);
        return string.Join('\n', share switch
        {
            { Page: { } page } => [names, page],
            { File: { } file } => [names, fileHint, file.Address],
            _ => Array.Empty<string>(),
        }) is { Length: > 0 } text ? text : null;
    }

    /// <summary>
    /// The artist and the title in one line.
    /// </summary>
    /// <param name="artist">
    /// The artist, when it is known.
    /// </param>
    /// <param name="title">
    /// The title.
    /// </param>
    /// <returns>
    /// The line, without addresses the names may hold.
    /// </returns>
    public static string Names(string? artist, string? title) =>
        string.Join(" - ", new[] { Line(artist), Line(title) }.Where(name => name.Length > 0));

    // Upload names often hold addresses of sites. The receiving app would take one for a second thing to download.
    internal static string Line(string? name) =>
        string.Join(' ', DownloadLinks.WithoutAddresses(name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
