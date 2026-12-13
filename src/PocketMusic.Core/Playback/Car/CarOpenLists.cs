namespace PocketMusic.Core.Playback.Car;

/// <summary>
/// The lists a browser asked for lately, with their parts: after a change of the library they are announced as changed, and whoever still has
/// one open reads it again.
/// </summary>
public sealed class CarOpenLists
{
    /// <summary>
    /// How many lists are remembered.
    /// </summary>
    public const int Limit = 200;

    private readonly Lock _lock = new();
    private readonly LinkedList<string> _ids = new();

    /// <summary>
    /// Remembers a list.
    /// </summary>
    /// <param name="id">
    /// Its media ID.
    /// </param>
    public void Add(string id)
    {
        lock (_lock)
        {
            _ids.Remove(id);
            _ids.AddFirst(id);
            if (_ids.Count > Limit)
            {
                _ids.RemoveLast();
            }
        }
    }

    /// <summary>
    /// The remembered lists, the latest first.
    /// </summary>
    /// <returns>
    /// Their media IDs.
    /// </returns>
    public IReadOnlyList<string> Ids()
    {
        lock (_lock)
        {
            return [.. _ids];
        }
    }
}
