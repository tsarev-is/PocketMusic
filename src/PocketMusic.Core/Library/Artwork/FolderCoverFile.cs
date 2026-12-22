namespace PocketMusic.Core.Library.Artwork;

/// <summary>
/// The file names of a folder that count as its cover, the same for the scan, the import and the thumbnails.
/// </summary>
internal static class FolderCoverFile
{
    private static readonly string[] Names = ["cover", "folder", "front"];
    private static readonly string[] Extensions = [".jpg", ".jpeg", ".png", ".webp"];

    /// <summary>
    /// Whether the file is the cover of its folder by its name and extension.
    /// </summary>
    internal static bool IsCover(string path) => Rank(path) >= 0 && IsImage(path);

    /// <summary>
    /// Whether the extension is one of a cover image.
    /// </summary>
    internal static bool IsImage(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The place of the name among the cover names, the preferred one first; -1 for any other name.
    /// </summary>
    internal static int Rank(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return Array.FindIndex(Names, cover => cover.Equals(name, StringComparison.OrdinalIgnoreCase));
    }
}
