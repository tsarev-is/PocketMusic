using System.Text;

namespace PocketMusic.Core.Platform;

/// <summary>
/// Names of temporary documents in the collection. Each is used once, so what stands under it was put there by the operation that recorded it.
/// </summary>
internal static class HiddenName
{
    /// <summary>
    /// A hidden name beside a document. It carries the name of the document, so that storage that cannot keep that name says so before anything is touched.
    /// </summary>
    /// <param name="path">
    /// The document.
    /// </param>
    /// <param name="suffix">
    /// What the name ends with.
    /// </param>
    /// <returns>
    /// A path in the same folder nobody has used.
    /// </returns>
    public static string Beside(string path, string suffix)
    {
        var name = Path.GetFileName(path);
        var own = "." + Guid.NewGuid().ToString("N");
        return Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, (Encoding.UTF8.GetByteCount(name) <= 180 ? own + "." + name : own) + suffix);
    }
}
