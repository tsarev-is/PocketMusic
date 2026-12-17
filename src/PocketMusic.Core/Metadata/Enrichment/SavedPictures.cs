using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// The pictures that a change of an album puts into the files, and those it takes out of them: they are kept until nothing can ask for them.
/// </summary>
/// <param name="folder">
/// The private folder of the pictures.
/// </param>
/// <param name="files">
/// File operations of the collection.
/// </param>
internal sealed class SavedPictures(string folder, IPublishFileSystem files)
{
    private static readonly TimeSpan Keep = TimeSpan.FromHours(1);

    /// <summary>
    /// Keeps a picture.
    /// </summary>
    /// <param name="picture">
    /// Its bytes.
    /// </param>
    /// <param name="type">
    /// Its place in the tags, as the tag library names it.
    /// </param>
    /// <returns>
    /// The path of the copy and the SHA-256 of the picture.
    /// </returns>
    public (string Path, string Sha256) Save(byte[] picture, ATL.PictureInfo.PIC_TYPE type = ATL.PictureInfo.PIC_TYPE.Front)
    {
        Directory.CreateDirectory(folder);
        var sha = Convert.ToHexStringLower(SHA256.HashData(picture));
        var path = Path.Combine(folder, $"{sha}.{type}.pic");
        if (!File.Exists(path) || new FileInfo(path).Length != picture.Length)
        {
            var part = path + ".tmp";
            File.WriteAllBytes(part, picture);
            File.Move(part, path, overwrite: true);
        }
        else
        {
            // A picture that is used again is not cleaned before the change that uses it is stored.
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }

        return (path, sha);
    }

    /// <summary>
    /// Keeps the front cover of a file.
    /// </summary>
    /// <param name="path">
    /// The audio file.
    /// </param>
    /// <param name="sniff">
    /// Its container.
    /// </param>
    /// <returns>
    /// The cover, or <see langword="null"/> when the file has none.
    /// </returns>
    public SavedCover? SaveCoverOf(string path, SniffResult sniff)
    {
        using var stream = files.OpenRead(path);
        return FrontCover.Keep(stream, sniff, (picture, type) => Save(picture, type).Path);
    }

    /// <summary>
    /// Deletes the pictures that no change names any more.
    /// </summary>
    /// <param name="c">
    /// A connection of the library.
    /// </param>
    public void Clean(SqliteConnection c)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        var limit = DateTime.UtcNow - Keep;
        foreach (var path in Directory.EnumerateFiles(folder))
        {
            if (File.GetLastWriteTimeUtc(path) < limit && c.Scalar<long>(
                    "SELECT EXISTS (SELECT 1 FROM album_change_member WHERE instr(edit, @n) > 0 OR instr(coalesce(undo, ''), @n) > 0)",
                    ("@n", Path.GetFileName(path))) == 0)
            {
                File.Delete(path);
            }
        }
    }
}
