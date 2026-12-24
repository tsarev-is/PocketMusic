namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// The owner's other device, which shows the same generated lists: whoever is first makes them, the other one takes them over.
/// </summary>
public interface IEditionPartner
{
    /// <summary>
    /// Asks the other device before lists are made here. What it has is in the library when this ends; when it is making them now, it is waited for.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops it.
    /// </param>
    /// <returns>
    /// A task that ends soon when the other device is not there, and never with an error because of it.
    /// </returns>
    Task AskAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Lists are being made here, and the other device is told to wait for them.
    /// </summary>
    /// <returns>
    /// Disposed of when they are made.
    /// </returns>
    IDisposable Making();

    /// <summary>
    /// Gives the new lists to the other device, if it can be reached now.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops it.
    /// </param>
    /// <returns>
    /// A task that ends when they are there or cannot go there.
    /// </returns>
    Task TellAsync(CancellationToken cancellationToken);
}
