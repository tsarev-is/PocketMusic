namespace PocketMusic.Core.Platform;

/// <summary>
/// Tells what the app runs on, for a public report about a bug.
/// </summary>
public interface ISystemFacts
{
    /// <summary>
    /// Describes the system and the device.
    /// </summary>
    /// <returns>
    /// One fact a line; no names of people, accounts, computers or folders.
    /// </returns>
    string Describe();
}
