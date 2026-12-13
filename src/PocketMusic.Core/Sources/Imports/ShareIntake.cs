namespace PocketMusic.Core.Sources.Imports;

/// <summary>
/// Decides whether a share or a view is a link, before any file address is collected.
/// </summary>
public static class ShareIntake
{
    /// <summary>
    /// <c>ACTION_VIEW</c>.
    /// </summary>
    public const string View = "android.intent.action.VIEW";

    /// <summary>
    /// <c>ACTION_SEND</c>.
    /// </summary>
    public const string Send = "android.intent.action.SEND";

    /// <summary>
    /// An http or https view is a link. Its data address is not a file.
    /// </summary>
    /// <param name="action">
    /// The intent action.
    /// </param>
    /// <param name="scheme">
    /// The data scheme.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the link handler should run and file collection should not.
    /// </returns>
    public static bool IsHttpView(string? action, string? scheme)
    {
        return action == View && scheme is "http" or "https";
    }

    /// <summary>
    /// A view of a link of the app's own scheme.
    /// </summary>
    /// <param name="action">
    /// The intent action.
    /// </param>
    /// <param name="scheme">
    /// The data scheme.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the search should show the link and no file should be collected.
    /// </returns>
    public static bool IsAppLinkView(string? action, string? scheme)
    {
        return action == View && string.Equals(scheme, Soulseek.SoulseekLink.Scheme, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The part of a shared text that names links. A message keeps its own words when the app knows an address in it: the words describe the
    /// link, and only the addresses the app recognizes count. The broader search of the system is for a bare name of a site; in a message
    /// with names it takes «will.i.am» for a site too.
    /// </summary>
    /// <param name="text">
    /// The shared text.
    /// </param>
    /// <param name="webAddresses">
    /// Finds the addresses the system sees in the text.
    /// </param>
    /// <returns>
    /// The text to read links from.
    /// </returns>
    public static string LinkText(string text, Func<string, IEnumerable<string>> webAddresses)
    {
        return Acquisition.DownloadLinks.Extract(text).Count > 0 ? text : string.Join(' ', webAddresses(text));
    }

    /// <summary>
    /// A text/plain share with no stream is a pasted link. A text file share carries a stream.
    /// </summary>
    /// <param name="action">
    /// The intent action.
    /// </param>
    /// <param name="mime">
    /// The intent type.
    /// </param>
    /// <param name="hasStream">
    /// Whether the intent has a file address.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the text should be scanned for a link.
    /// </returns>
    public static bool IsPlainTextLink(string? action, string? mime, bool hasStream)
    {
        return action == Send && mime == "text/plain" && !hasStream;
    }

    /// <summary>
    /// Whether the first bytes or the display name are an export rather than an audio file.
    /// A ZIP still has to be opened to tell an export from an audio archive.
    /// </summary>
    /// <param name="prefix">
    /// The first bytes.
    /// </param>
    /// <param name="displayName">
    /// The name the provider gave the file.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the file might be an export.
    /// </returns>
    public static bool LooksLikeExport(ReadOnlySpan<byte> prefix, string? displayName)
    {
        var extension = Path.GetExtension(displayName ?? "");
        if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".csv", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".m3u", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (prefix.Length >= 2 && prefix[0] == (byte)'P' && prefix[1] == (byte)'K')
        {
            return true;
        }

        var start = 0;
        if (prefix.Length >= 3 && prefix[0] == 0xEF && prefix[1] == 0xBB && prefix[2] == 0xBF)
        {
            start = 3;
        }

        while (start < prefix.Length && prefix[start] is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t')
        {
            start++;
        }

        return start < prefix.Length && prefix[start] is (byte)'{' or (byte)'[' or (byte)'#';
    }
}
