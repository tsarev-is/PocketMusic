namespace PocketMusic.Core.Settings;

/// <summary>
/// The consents the player checks before it streams an episode or a station.
/// </summary>
/// <param name="Podcasts">
/// The consent «Подкасты»: episodes that are not downloaded stream only with it.
/// </param>
/// <param name="InternetRadio">
/// The consent «Интернет-радио»: stations play only with it.
/// </param>
/// <param name="VideoPodcasts">
/// The podcasts allowed and YouTube switched on: episodes of its channels that are not downloaded stream only with both.
/// </param>
public sealed record StreamingConsents(IStreamingConsent Podcasts, IStreamingConsent InternetRadio, IStreamingConsent VideoPodcasts);
