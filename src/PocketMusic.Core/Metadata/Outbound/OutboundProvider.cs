namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// Service identifiers that may be persisted in the outbound journal.
/// </summary>
public enum OutboundProvider
{
    /// <summary>
    /// YouTube Music.
    /// </summary>
    YouTubeMusic = 1,

    /// <summary>
    /// YouTube.
    /// </summary>
    YouTube,

    /// <summary>
    /// SoundCloud.
    /// </summary>
    SoundCloud,

    /// <summary>
    /// Another site supported by the extractor.
    /// </summary>
    ExtractorSite,

    /// <summary>
    /// MusicBrainz metadata.
    /// </summary>
    MusicBrainz,

    /// <summary>
    /// Cover Art Archive artwork.
    /// </summary>
    CoverArtArchive,

    /// <summary>
    /// GitHub release metadata and assets.
    /// </summary>
    GitHub,

    /// <summary>
    /// LRCLIB lyrics.
    /// </summary>
    Lrclib,

    /// <summary>
    /// Bandcamp search, catalogs and selected audio.
    /// </summary>
    Bandcamp,

    /// <summary>
    /// AcoustID recording verification.
    /// </summary>
    AcoustID,
    /// <summary>
    /// The Soulseek server and its peers.
    /// </summary>
    Soulseek,

    /// <summary>
    /// Spotify oEmbed and public music pages.
    /// </summary>
    Spotify,

    /// <summary>
    /// Apple Music metadata from iTunes lookup.
    /// </summary>
    AppleMusic,

    /// <summary>
    /// Deezer link redirects and public catalog metadata.
    /// </summary>
    Deezer,

    /// <summary>
    /// Public Yandex Music pages.
    /// </summary>
    YandexMusic,

    /// <summary>
    /// Public Shazam music pages.
    /// </summary>
    Shazam,

    /// <summary>
    /// ListenBrainz: artists that the same people listen to.
    /// </summary>
    ListenBrainz,

    /// <summary>
    /// The server of the Essentia models (Universitat Pompeu Fabra).
    /// </summary>
    Essentia,

    /// <summary>
    /// Hugging Face, for the tempo model.
    /// </summary>
    HuggingFace,

    /// <summary>
    /// Radio Browser, the public catalog of radio stations, and the logos of its stations.
    /// </summary>
    RadioBrowser,

    /// <summary>
    /// The server of a radio station that streams it.
    /// </summary>
    RadioStation,
    PodcastHost,
    ITunes,
}
