using PocketMusic.Core.Settings;

namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// What the player asks before it streams an episode of a channel of YouTube: whether the podcasts are allowed and YouTube is switched on.
/// </summary>
public sealed class VideoPodcastConsent : IStreamingConsent
{
    private readonly ExternalServices _services;

    /// <summary>
    /// Watches both permissions.
    /// </summary>
    /// <param name="services">
    /// The services.
    /// </param>
    public VideoPodcastConsent(ExternalServices services)
    {
        _services = services;
        services.Podcasts.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
        services.Toggled += (_, args) =>
        {
            if (args.Provider is OutboundProvider.YouTube or OutboundProvider.YouTubeMusic)
                Changed?.Invoke(this, EventArgs.Empty);
        };
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public bool Enabled => _services.AreVideosAllowed;

    /// <inheritdoc />
    public Task Ready => _services.Podcasts.Ready;
}
