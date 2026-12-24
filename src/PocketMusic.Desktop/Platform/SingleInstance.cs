namespace PocketMusic.Desktop.Platform;

/// <summary>
/// Lets one process at a time work with the data: two would write the same library.
/// </summary>
internal static class SingleInstance
{
    /// <summary>
    /// Takes the place of the running app.
    /// </summary>
    /// <param name="path">
    /// The file that marks it.
    /// </param>
    /// <returns>
    /// What holds the place until it is disposed, or <c>null</c> when another process has it.
    /// </returns>
    public static IDisposable? TryTake(string path)
    {
        try
        {
            // The system lets go of the lock also when the process is killed.
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }
}
