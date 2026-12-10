using System.Globalization;

namespace PocketMusic.Core.Sources.SoundCloud;

/// <summary>
/// What SoundCloud allows for a track without an account (<c>policy</c> of api-v2).
/// </summary>
public enum SoundCloudPolicy
{
    /// <summary>
    /// The value is missing or new.
    /// </summary>
    Unknown,

    /// <summary>
    /// Free to stream.
    /// </summary>
    Allow,

    /// <summary>
    /// Free to stream, with advertising.
    /// </summary>
    Monetize,

    /// <summary>
    /// Only a 30-second snippet without a Go+ subscription.
    /// </summary>
    Snip,

    /// <summary>
    /// Not available in the region of the request.
    /// </summary>
    Block,
}

/// <summary>
/// An account of SoundCloud.
/// </summary>
/// <param name="Id">
/// The numeric ID.
/// </param>
/// <param name="Username">
/// The display name of the account.
/// </param>
/// <param name="FullName">
/// The full name the account gives, or <see langword="null"/>.
/// </param>
/// <param name="Verified">
/// Whether SoundCloud marks the account as verified.
/// </param>
/// <param name="PermalinkUrl">
/// The page of the account.
/// </param>
/// <param name="AvatarUrl">
/// The picture of the account.
/// </param>
/// <param name="TrackCount">
/// How many tracks the account has, when told.
/// </param>
/// <param name="PlaylistCount">
/// How many playlists and albums the account has, when told.
/// </param>
public sealed record SoundCloudUser(long Id, string Username, string? FullName, bool Verified, string? PermalinkUrl, string? AvatarUrl,
    int? TrackCount = null, int? PlaylistCount = null)
{
    /// <summary>
    /// The names of the account that may match an artist: the display name and the full name.
    /// </summary>
    public IEnumerable<string> Names => new[] { Username, FullName }.OfType<string>().Where(n => n.Trim().Length > 0);
}

/// <summary>
/// One stream of a track (<c>media.transcodings[]</c>).
/// </summary>
/// <param name="Url">
/// The api-v2 address that gives the address of the stream.
/// </param>
/// <param name="Preset">
/// The preset: <c>aac_160k</c>, <c>aac_96k</c>, <c>mp3_1_0</c>, <c>abr_sq</c>, <c>opus_0_0</c>.
/// </param>
/// <param name="Protocol">
/// <c>hls</c> or <c>progressive</c>.
/// </param>
/// <param name="MimeType">
/// The MIME type of the stream.
/// </param>
/// <param name="Snipped">
/// Whether the stream is the 30-second snippet.
/// </param>
public sealed record SoundCloudTranscoding(string Url, string Preset, string Protocol, string? MimeType, bool Snipped)
{
    /// <summary>
    /// Whether the stream switches its bitrate itself (<c>abr_*</c>): its quality is not one number, so it is never chosen.
    /// </summary>
    public bool IsAdaptive => Preset.StartsWith("abr", StringComparison.Ordinal) || MimeType?.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Whether the stream is HLS.
    /// </summary>
    public bool IsHls => Protocol.StartsWith("hls", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the stream is encrypted (Go+ streams): the app never plays or downloads it.
    /// </summary>
    public bool IsEncrypted => Protocol.Contains("encrypted", StringComparison.OrdinalIgnoreCase) || Protocol.Contains("aes", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The codec: <c>aac</c>, <c>mp3</c>, <c>opus</c>, or the name in the MIME type.
    /// </summary>
    public string Codec => MimeType switch
    {
        { } m when m.Contains("mp4a", StringComparison.OrdinalIgnoreCase) || m.Contains("aac", StringComparison.OrdinalIgnoreCase) => "aac",
        { } m when m.Contains("mpeg", StringComparison.OrdinalIgnoreCase) && !m.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) => "mp3",
        { } m when m.Contains("opus", StringComparison.OrdinalIgnoreCase) => "opus",
        _ => Preset.Split('_')[0],
    };

    /// <summary>
    /// The bitrate in kbit/s: from the preset (<c>aac_160k</c>), 128 for the MP3 presets, 64 for Opus.
    /// </summary>
    public int? BitrateKbps
    {
        get
        {
            if (IsAdaptive)
                return null;
            var parts = Preset.Split('_');
            if (parts.Length > 1 && parts[1].EndsWith('k') && int.TryParse(parts[1][..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kbps))
                return kbps;
            return Codec switch
            {
                "mp3" => 128,
                "opus" => 64,
                _ => null,
            };
        }
    }

    /// <summary>
    /// The format in the terms of the quality profile.
    /// </summary>
    public AudioFormat Format => new(Codec, BitrateKbps);
}

/// <summary>
/// A track of SoundCloud.
/// </summary>
/// <param name="Id">
/// The numeric ID.
/// </param>
/// <param name="Title">
/// The title as the uploader wrote it.
/// </param>
/// <param name="User">
/// The account that uploaded it.
/// </param>
/// <param name="DurationMs">
/// The full duration (<c>full_duration</c>, else <c>duration</c>).
/// </param>
/// <param name="PermalinkUrl">
/// The page of the track.
/// </param>
/// <param name="ArtworkUrl">
/// The cover.
/// </param>
/// <param name="Policy">
/// What SoundCloud allows without an account.
/// </param>
/// <param name="Downloadable">
/// Whether the uploader allowed the download of the original file.
/// </param>
/// <param name="HasDownloadsLeft">
/// Whether the download of the original is not exhausted.
/// </param>
/// <param name="Transcodings">
/// The streams.
/// </param>
public sealed record SoundCloudTrack(long Id, string Title, SoundCloudUser? User, long? DurationMs, string? PermalinkUrl, string? ArtworkUrl,
    SoundCloudPolicy Policy, bool Downloadable, bool HasDownloadsLeft, IReadOnlyList<SoundCloudTranscoding> Transcodings)
{
    /// <summary>
    /// The artist the label told SoundCloud (<c>publisher_metadata.artist</c>).
    /// </summary>
    public string? PublisherArtist { get; init; }

    /// <summary>
    /// The album the label told SoundCloud.
    /// </summary>
    public string? PublisherAlbum { get; init; }

    /// <summary>
    /// Plays.
    /// </summary>
    public long? Plays { get; init; }

    /// <summary>
    /// The authorization of the stream requests of this answer.
    /// </summary>
    public string? TrackAuthorization { get; init; }

    /// <summary>
    /// The year of the release or of the upload.
    /// </summary>
    public int? Year { get; init; }

    /// <summary>
    /// Whether the answer has only the ID (the tail of a long playlist).
    /// </summary>
    public bool IsStub { get; init; }

    /// <summary>
    /// Why the track cannot be downloaded without an account, or <see cref="SourceRestriction.None"/>.
    /// </summary>
    public SourceRestriction Restriction => Policy switch
    {
        SoundCloudPolicy.Snip => SourceRestriction.SubscriptionOnly,
        SoundCloudPolicy.Block => SourceRestriction.Region,
        _ when Transcodings.Count > 0 && Transcodings.All(t => t.Snipped || t.IsEncrypted) => SourceRestriction.SubscriptionOnly,
        _ => SourceRestriction.None,
    };

    /// <summary>
    /// Whether the uploader allowed the download of the original: only on the site, for a signed-in user.
    /// </summary>
    public bool OriginalOnSite => Downloadable && HasDownloadsLeft;

    /// <summary>
    /// The streams that SoundCloud gives without an account: whole, not encrypted, of one bitrate.
    /// </summary>
    public IEnumerable<SoundCloudTranscoding> FreeStreams => Transcodings.Where(t => !t.Snipped && !t.IsEncrypted && !t.IsAdaptive);

    /// <summary>
    /// The best free stream by the quality profile (AAC 160, then AAC 96, then MP3 128), or <see langword="null"/>.
    /// </summary>
    public SoundCloudTranscoding? BestStream => SoundCloudFormats.Best(FreeStreams);
}

/// <summary>
/// A playlist or an album of SoundCloud.
/// </summary>
/// <param name="Id">
/// The numeric ID.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="User">
/// The account.
/// </param>
/// <param name="IsAlbum">
/// Whether the uploader marked it as a release.
/// </param>
/// <param name="SetType">
/// <c>album</c>, <c>ep</c>, <c>single</c>, <c>compilation</c> or empty for a playlist.
/// </param>
/// <param name="TrackCount">
/// The number of tracks.
/// </param>
/// <param name="DurationMs">
/// The total duration.
/// </param>
/// <param name="PermalinkUrl">
/// The page.
/// </param>
/// <param name="ArtworkUrl">
/// The cover.
/// </param>
/// <param name="Year">
/// The year of the release or of the upload.
/// </param>
/// <param name="Tracks">
/// The tracks the answer has; the tail of a long list has only IDs.
/// </param>
public sealed record SoundCloudPlaylist(long Id, string Title, SoundCloudUser? User, bool IsAlbum, string? SetType, int TrackCount, long? DurationMs,
    string? PermalinkUrl, string? ArtworkUrl, int? Year, IReadOnlyList<SoundCloudTrack> Tracks);

/// <summary>
/// One page of a list of api-v2.
/// </summary>
/// <typeparam name="T">
/// The item.
/// </typeparam>
/// <param name="Items">
/// The items of the page.
/// </param>
/// <param name="NextHref">
/// The address of the next page, or <see langword="null"/> after the last one.
/// </param>
/// <param name="Total">
/// The total the search tells, when it does.
/// </param>
public sealed record SoundCloudPage<T>(IReadOnlyList<T> Items, string? NextHref, int? Total = null)
{
    /// <summary>
    /// Whether another page may follow: a next address and items on this one.
    /// </summary>
    public bool HasMore => NextHref is not null && Items.Count > 0;
}
