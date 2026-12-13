namespace PocketMusic.Shell;

/// <summary>
/// One layer of the back route.
/// </summary>
/// <param name="Name">
/// Name for logs and tests.
/// </param>
/// <param name="CanHandle">
/// Whether the layer has something to close now.
/// </param>
/// <param name="Handle">
/// Closes one thing of the layer.
/// </param>
public sealed record BackLayer(string Name, Func<bool> CanHandle, Action Handle);

/// <summary>
/// The route of «назад»: keyboard -> modal layer -> mode -> «Сейчас играет» -> tab stack -> root of a tab
/// other than «Главная» -> exit. Each event is handled by exactly one layer, the first that can.
/// </summary>
public sealed class BackRouter
{
    /// <summary>
    /// The layer names in route order.
    /// </summary>
    public const string Keyboard = "keyboard", Modal = "modal", Onboarding = "onboarding", Mode = "mode", NowPlaying = "now-playing",
        TabStack = "tab-stack", TabRoot = "tab-root", Exit = "exit";

    private readonly IReadOnlyList<BackLayer> _layers;

    /// <summary>
    /// Creates the router.
    /// </summary>
    /// <param name="layers">
    /// The layers in route order.
    /// </param>
    public BackRouter(IEnumerable<BackLayer> layers)
    {
        _layers = layers.ToList();
    }

    /// <summary>
    /// Gets the layers in route order.
    /// </summary>
    public IReadOnlyList<BackLayer> Layers => _layers;

    /// <summary>
    /// Handles one back event.
    /// </summary>
    /// <returns>
    /// The name of the layer that handled it, or <see langword="null"/> when nothing could (the event goes on to the system).
    /// </returns>
    public string? Handle()
    {
        foreach (var layer in _layers)
        {
            if (layer.CanHandle())
            {
                layer.Handle();
                return layer.Name;
            }
        }

        return null;
    }
}
