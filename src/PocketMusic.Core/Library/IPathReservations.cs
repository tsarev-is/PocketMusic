namespace PocketMusic.Core.Library;

/// <summary>
/// Target paths reserved by publications that have not finished yet; the scanner leaves them alone.
/// </summary>
public interface IPathReservations
{
    /// <summary>
    /// Whether <paramref name="path"/> is reserved by an unfinished publication.
    /// </summary>
    /// <param name="path">
    /// Absolute path of a file in <c>Library/</c>.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the scanner must skip the file.
    /// </returns>
    bool IsReserved(string path);
}

/// <summary>
/// Default until data safety provides the publication journal: nothing is reserved.
/// </summary>
public sealed class NoPathReservations : IPathReservations
{
    /// <inheritdoc />
    public bool IsReserved(string path)
    {
        return false;
    }
}
