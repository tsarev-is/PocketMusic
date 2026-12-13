using System.Globalization;

namespace PocketMusic.Core.Platform;

/// <summary>
/// The pictures the owner sends with the system share sheet: private files of the cache that live until the app is opened again. Every opening
/// has a folder of its own, so what an earlier one left is told by its place and not by a clock that may have been set back. Nothing is
/// written to the gallery or to the shared folders.
/// </summary>
/// <param name="directory">
/// The folder the file provider of the app may open.
/// </param>
/// <param name="clock">
/// The clock.
/// </param>
public sealed class SharedImageFiles(string directory, TimeProvider clock)
{
    private volatile string _launch = NewName();

    /// <summary>
    /// Begins a new opening of the app: pictures written from now on are not touched by <see cref="Clean"/>.
    /// </summary>
    public void StartLaunch() => _launch = NewName();

    /// <summary>
    /// Writes a picture.
    /// </summary>
    /// <param name="png">
    /// The picture.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the writing.
    /// </param>
    /// <returns>
    /// The path.
    /// </returns>
    public async Task<string> WriteAsync(byte[] png, CancellationToken cancellationToken = default)
    {
        var folder = Path.Combine(directory, _launch);
        Directory.CreateDirectory(folder);

        // The receiving app may show the name: it says nothing about the picture.
        var path = Path.Combine(folder, "pocket-music-" + clock.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) + ".png");
        await File.WriteAllBytesAsync(path, png, cancellationToken).ConfigureAwait(false);
        return path;
    }

    /// <summary>
    /// Deletes the pictures of every earlier opening of the app.
    /// </summary>
    /// <returns>
    /// How many folders could not be deleted; they are tried again at the next opening.
    /// </returns>
    public int Clean()
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        var left = 0;
        foreach (var folder in Directory.GetDirectories(directory).Where(folder => Path.GetFileName(folder) != _launch))
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                left++;
            }
        }

        return left;
    }

    private static string NewName() => Guid.NewGuid().ToString("N");
}
