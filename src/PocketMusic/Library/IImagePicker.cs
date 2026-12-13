namespace PocketMusic.Library;

/// <summary>
/// Picks and stores a playlist cover in the application's private files.
/// </summary>
public interface IImagePicker
{
    /// <summary>
    /// Returns the stored cover path, or null when the picker is cancelled.
    /// </summary>
    Task<string?> PickCoverAsync(long playlist);

    /// <summary>
    /// Returns the bytes of the picture file the owner chose, as the file has them (no conversion), or null when the picker is cancelled or
    /// the file is larger than <paramref name="maxBytes"/>.
    /// </summary>
    /// <param name="maxBytes">
    /// The largest file taken.
    /// </param>
    /// <returns>
    /// The bytes.
    /// </returns>
    Task<byte[]?> PickImageBytesAsync(int maxBytes) => Task.FromResult<byte[]?>(null);
}
