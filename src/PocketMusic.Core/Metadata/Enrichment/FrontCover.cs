using ATL;
using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// The front cover a file had, kept so that it can be put back as it was.
/// </summary>
/// <param name="Path">
/// The copy of the picture.
/// </param>
/// <param name="Type">
/// Its place in the tags, as the tag library names it.
/// </param>
/// <param name="Description">
/// Its description. The format and the size are in the bytes of the picture itself.
/// </param>
public sealed record SavedCover(string Path, string Type, string? Description);

/// <summary>
/// The front cover among the pictures of a file. The booklet, the back cover and the other pictures belong to the owner: a new cover leaves them.
/// </summary>
internal static class FrontCover
{
    /// <summary>
    /// Finds the front cover.
    /// </summary>
    /// <param name="pictures">
    /// The pictures of the file.
    /// </param>
    /// <param name="container">
    /// Its container. MP4 does not say what a picture shows: the first one is the cover there.
    /// </param>
    /// <returns>
    /// Its index, or -1 when the file has none.
    /// </returns>
    public static int IndexIn(IList<PictureInfo> pictures, ContainerKind? container)
    {
        for (var i = 0; i < pictures.Count; i++)
        {
            if (pictures[i].PictureData is { Length: > 0 } && (container == ContainerKind.Mp4 || pictures[i].PicType == PictureInfo.PIC_TYPE.Front))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Keeps the front cover of a file.
    /// </summary>
    /// <param name="stream">
    /// The file.
    /// </param>
    /// <param name="sniff">
    /// Its container.
    /// </param>
    /// <param name="save">
    /// Stores the picture and returns the path of the copy.
    /// </param>
    /// <returns>
    /// The cover, or <see langword="null"/> when the file has none.
    /// </returns>
    public static SavedCover? Keep(Stream stream, SniffResult sniff, Func<byte[], PictureInfo.PIC_TYPE, string> save)
    {
        var pictures = new Track(stream, sniff.MimeType).EmbeddedPictures;
        return IndexIn(pictures, sniff.Container) is >= 0 and var at
            ? new SavedCover(save(pictures[at].PictureData, pictures[at].PicType), pictures[at].PicType.ToString(), pictures[at].Description)
            : null;
    }

    /// <summary>
    /// Puts a picture in the place of the front cover, or takes the front cover out. Every other picture stays.
    /// </summary>
    /// <param name="pictures">
    /// The pictures of the file.
    /// </param>
    /// <param name="container">
    /// Its container.
    /// </param>
    /// <param name="cover">
    /// The picture, or <see langword="null"/> for none.
    /// </param>
    public static void Put(IList<PictureInfo> pictures, ContainerKind? container, PictureInfo? cover)
    {
        var at = IndexIn(pictures, container);
        if (cover is null)
        {
            if (at >= 0)
            {
                pictures.RemoveAt(at);
            }
        }
        else if (at >= 0)
        {
            pictures[at] = cover;
        }
        else
        {
            pictures.Add(cover);
        }
    }

    /// <summary>
    /// Makes the picture of a kept cover.
    /// </summary>
    /// <param name="cover">
    /// The cover.
    /// </param>
    /// <param name="picture">
    /// Its bytes.
    /// </param>
    /// <returns>
    /// The picture as the file had it.
    /// </returns>
    public static PictureInfo Restore(SavedCover cover, byte[] picture)
    {
        var restored = PictureInfo.fromBinaryData(picture, Enum.TryParse<PictureInfo.PIC_TYPE>(cover.Type, out var type) ? type : PictureInfo.PIC_TYPE.Front);
        restored.Description = cover.Description ?? string.Empty;
        return restored;
    }
}
