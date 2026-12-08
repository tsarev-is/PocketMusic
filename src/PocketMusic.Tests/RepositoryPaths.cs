using System.Runtime.CompilerServices;

namespace PocketMusic.Tests;

/// <summary>
/// Locates files of the repository from the test sources.
/// </summary>
internal static class RepositoryPaths
{
    /// <summary>
    /// Absolute path of the repository root.
    /// </summary>
    /// <param name="testFile">
    /// Path of the calling source file, filled in by the compiler.
    /// </param>
    /// <returns>
    /// The repository root.
    /// </returns>
    public static string Root([CallerFilePath] string testFile = "")
    {
        return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(testFile)!, "..", ".."));
    }

    /// <summary>
    /// Absolute path of a file inside the repository.
    /// </summary>
    /// <param name="relativePath">
    /// Path segments relative to the repository root.
    /// </param>
    /// <returns>
    /// The absolute path.
    /// </returns>
    public static string File(params string[] relativePath)
    {
        return Path.Combine([Root(), .. relativePath]);
    }
}
