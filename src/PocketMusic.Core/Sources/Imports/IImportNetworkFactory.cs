namespace PocketMusic.Core.Sources.Imports;

/// <summary>
/// The network a caller could use. Import of an export never asks it for a client: matching and applying stay on the phone.
/// </summary>
public interface IImportNetworkFactory
{
    /// <summary>
    /// Gets how many clients have been asked for.
    /// </summary>
    int Creations { get; }

    /// <summary>
    /// Asks for a client. Import does not call this.
    /// </summary>
    /// <returns>
    /// A client the caller would use for a request.
    /// </returns>
    object CreateClient();
}

/// <summary>
/// A factory that counts calls and refuses them. The import service is given one and must not call it.
/// </summary>
public sealed class IdleImportNetworkFactory : IImportNetworkFactory
{
    /// <inheritdoc />
    public int Creations { get; private set; }

    /// <inheritdoc />
    public object CreateClient()
    {
        Creations++;
        throw new InvalidOperationException("Import does not open a network client.");
    }
}
