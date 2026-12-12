namespace PocketMusic.Core.Playback.Car;

/// <summary>
/// The pictures Android Auto may read. After the end of the service nothing is granted any more, whatever was still being read for the car.
/// </summary>
/// <param name="grant">
/// Grants one address.
/// </param>
/// <param name="revoke">
/// Takes every address under this one back.
/// </param>
public sealed class CarGrants(Action<string> grant, Action<string> revoke)
{
    private readonly Lock _lock = new();
    private bool _closed;

    /// <summary>
    /// Lets Android Auto read a picture.
    /// </summary>
    /// <param name="artwork">
    /// The picture.
    /// </param>
    public void Grant(CarArtwork artwork)
    {
        lock (_lock)
        {
            if (!_closed)
            {
                grant(artwork.Address);
            }
        }
    }

    /// <summary>
    /// Takes all pictures back for good.
    /// </summary>
    public void Close()
    {
        lock (_lock)
        {
            if (!_closed)
            {
                _closed = true;
                revoke(CarArtwork.Root);
            }
        }
    }
}
