namespace PocketMusic.Library;

/// <summary>
/// Picks and stores a playlist cover in the application’s private files.
/// </summary>
public interface IImagePicker
{
    /// <summary>
    /// Returns the stored cover path, or null when the picker is cancelled.
    /// </summary>
    Task<string?> PickCoverAsync(long playlist);
}
