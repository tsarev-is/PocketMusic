using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PocketMusic.Core.Sources.Telegram;

/// <summary>
/// The kind of a Telegram chat a message comes from.
/// </summary>
public enum TelegramPeerKind
{
    /// <summary>
    /// A channel or a supergroup.
    /// </summary>
    Channel,

    /// <summary>
    /// A basic group.
    /// </summary>
    Chat,

    /// <summary>
    /// A private chat.
    /// </summary>
    User,
}

/// <summary>
/// A chat as the account addresses it.
/// </summary>
/// <param name="Kind">
/// The kind of the chat.
/// </param>
/// <param name="Id">
/// The ID of the chat.
/// </param>
/// <param name="AccessHash">
/// The access hash the account received for the chat; 0 for a basic group.
/// </param>
public sealed record TelegramPeer(TelegramPeerKind Kind, long Id, long AccessHash)
{
    /// <summary>
    /// The short key of the chat in references: <c>c123</c>, <c>g123</c> or <c>u123</c>.
    /// </summary>
    [JsonIgnore]
    public string Key => Prefix(Kind) + Id.ToString(CultureInfo.InvariantCulture);

    internal static string Prefix(TelegramPeerKind kind) => kind switch
    {
        TelegramPeerKind.Channel => "c",
        TelegramPeerKind.Chat => "g",
        _ => "u",
    };

    internal static TelegramPeerKind? KindOf(char prefix) => prefix switch
    {
        'c' => TelegramPeerKind.Channel,
        'g' => TelegramPeerKind.Chat,
        'u' => TelegramPeerKind.User,
        _ => null,
    };
}

/// <summary>
/// A channel the account is subscribed to.
/// </summary>
/// <param name="Id">
/// The ID of the channel.
/// </param>
/// <param name="AccessHash">
/// The access hash of the channel for the account.
/// </param>
/// <param name="Title">
/// The title of the channel.
/// </param>
/// <param name="Username">
/// The public name of the channel, or <see langword="null"/> for a private channel.
/// </param>
public sealed record TelegramChannel(long Id, long AccessHash, string Title, string? Username = null)
{
    /// <summary>
    /// The chat of the channel.
    /// </summary>
    [JsonIgnore]
    public TelegramPeer Peer => new(TelegramPeerKind.Channel, Id, AccessHash);

    /// <summary>
    /// Whether forwarding and saving are restricted in the channel (protected content).
    /// </summary>
    public bool Protected { get; init; }

    /// <summary>
    /// The public page of the channel, or the private link of a channel without a public name.
    /// </summary>
    [JsonIgnore]
    public string Page => Username is { Length: > 0 } name ? "https://t.me/" + name
        : "https://t.me/c/" + Id.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// The file of a message.
/// </summary>
/// <param name="DocumentId">
/// The ID of the document.
/// </param>
/// <param name="AccessHash">
/// The access hash of the document.
/// </param>
/// <param name="FileReference">
/// The file reference; it expires and is renewed from the message.
/// </param>
/// <param name="DcId">
/// The data center that stores the file.
/// </param>
/// <param name="Size">
/// The size of the file in bytes.
/// </param>
/// <param name="MimeType">
/// The MIME type the sender's client reported.
/// </param>
/// <param name="FileName">
/// The file name, when the message has one.
/// </param>
public sealed record TelegramFile(long DocumentId, long AccessHash, byte[] FileReference, int DcId, long Size, string? MimeType, string? FileName);

/// <summary>
/// A message with a file that may be music: an audio message or a document.
/// </summary>
/// <param name="Peer">
/// The chat of the message.
/// </param>
/// <param name="ChatTitle">
/// The title of the chat.
/// </param>
/// <param name="Username">
/// The public name of the chat.
/// </param>
/// <param name="MessageId">
/// The ID of the message in the chat.
/// </param>
/// <param name="Date">
/// When the message was sent.
/// </param>
/// <param name="File">
/// The file.
/// </param>
/// <param name="Performer">
/// The performer of the audio attribute.
/// </param>
/// <param name="Title">
/// The title of the audio attribute.
/// </param>
/// <param name="DurationSeconds">
/// The duration of the audio attribute.
/// </param>
public sealed record TelegramAudio(TelegramPeer Peer, string ChatTitle, string? Username, int MessageId, DateTimeOffset Date, TelegramFile File,
    string? Performer, string? Title, int? DurationSeconds)
{
    /// <summary>
    /// Whether the file has an audio attribute (an audio message, not a plain document).
    /// </summary>
    public bool HasAudioAttribute { get; init; }

    /// <summary>
    /// Whether the message is a voice message; voice messages are not music.
    /// </summary>
    public bool Voice { get; init; }

    /// <summary>
    /// Whether the chat restricts saving its content.
    /// </summary>
    public bool Protected { get; init; }

    /// <summary>
    /// The ID in references: <c>c123/45</c>.
    /// </summary>
    [JsonIgnore]
    public string ReferenceId => TelegramReference.Id(Peer, MessageId);

    /// <summary>
    /// The link to the message: the public post, or the private link of the channel post.
    /// </summary>
    [JsonIgnore]
    public string? Link => Peer.Kind != TelegramPeerKind.Channel ? null : Username is { Length: > 0 } name
        ? $"https://t.me/{name}/{MessageId.ToString(CultureInfo.InvariantCulture)}"
        : $"https://t.me/c/{Peer.Id.ToString(CultureInfo.InvariantCulture)}/{MessageId.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>
/// What a file of a channel is for the feed.
/// </summary>
public enum TelegramItemKind
{
    /// <summary>
    /// Audio in a format the library takes: MP3, M4A/AAC, FLAC, Ogg/Opus, WebM.
    /// </summary>
    Audio,

    /// <summary>
    /// A ZIP archive: imported as an album through the safe ZIP unpacking.
    /// </summary>
    Archive,

    /// <summary>
    /// Audio of another format, or a RAR or 7z archive: «Формат не поддерживается».
    /// </summary>
    Unsupported,
}

/// <summary>
/// An audio message as the feed and the results show it.
/// </summary>
/// <param name="Kind">
/// Audio, an archive or an unsupported file.
/// </param>
/// <param name="Title">
/// The title: from the audio attribute, else from the file name.
/// </param>
/// <param name="Artist">
/// The artist: from the audio attribute, else from the file name «Artist - Title.mp3».
/// </param>
/// <param name="DurationMs">
/// The duration from the audio attribute.
/// </param>
/// <param name="Extension">
/// The lowercase extension of the file without the dot.
/// </param>
/// <param name="BitrateKbps">
/// The bitrate estimated from the size and the duration («≈»).
/// </param>
/// <param name="TagsRecognized">
/// Whether the artist and the title came from the audio attribute; otherwise «теги не распознаны».
/// </param>
public sealed record TelegramTrack(TelegramItemKind Kind, string Title, string? Artist, long? DurationMs, string Extension, int? BitrateKbps,
    bool TagsRecognized)
{
    /// <summary>
    /// The format label: «MP3 ≈320», «FLAC», «ZIP».
    /// </summary>
    public string Quality => Extension.ToUpperInvariant() + (BitrateKbps is { } rate ? " ≈" + rate.ToString(CultureInfo.InvariantCulture) : "");

    /// <summary>
    /// The codec name used by the quality profile.
    /// </summary>
    public string Codec => Extension switch
    {
        "m4a" or "aac" => "aac",
        "ogg" or "oga" => "vorbis",
        "opus" => "opus",
        "webm" => "opus",
        _ => Extension,
    };
}

/// <summary>
/// Reads what a message of a channel is: the feed shows audio and documents with an audio type or extension.
/// </summary>
public static partial class TelegramFormats
{
    /// <summary>
    /// The largest file a free account may download (2 GB); an account with Telegram Premium may download 4 GB.
    /// </summary>
    public const long FreeLimit = 2L * 1024 * 1024 * 1024;

    /// <summary>
    /// The largest file of a Premium account.
    /// </summary>
    public const long PremiumLimit = 4L * 1024 * 1024 * 1024;

    private static readonly HashSet<string> Supported = new(StringComparer.Ordinal) { "mp3", "m4a", "aac", "flac", "ogg", "oga", "opus", "webm" };
    private static readonly HashSet<string> OtherAudio = new(StringComparer.Ordinal)
        { "wav", "wma", "ape", "aiff", "aif", "alac", "mka", "amr", "dsf", "dff", "wv", "mpc", "ac3", "dts", "mid", "midi", "tta" };
    private static readonly HashSet<string> OtherArchives = new(StringComparer.Ordinal) { "rar", "7z" };

    /// <summary>
    /// Classifies a file of a message.
    /// </summary>
    /// <param name="audio">
    /// The message.
    /// </param>
    /// <returns>
    /// The kind and the extension; <see langword="null"/> when the file is not music (a picture, a video, a voice message, a PDF).
    /// </returns>
    public static (TelegramItemKind Kind, string Extension)? Classify(TelegramAudio audio)
    {
        if (audio.Voice)
            return null;
        var extension = ExtensionOf(audio.File.FileName) ?? ExtensionOfMime(audio.File.MimeType);
        var mime = audio.File.MimeType?.ToLowerInvariant() ?? "";
        if (extension is not null && Supported.Contains(extension))
            return (TelegramItemKind.Audio, extension);
        if (extension == "zip" || mime is "application/zip" or "application/x-zip-compressed")
            return (TelegramItemKind.Archive, "zip");
        if (extension is not null && OtherArchives.Contains(extension))
            return (TelegramItemKind.Unsupported, extension);
        if (extension is not null && OtherAudio.Contains(extension) || mime.StartsWith("audio/", StringComparison.Ordinal) || audio.HasAudioAttribute)
            return (TelegramItemKind.Unsupported, extension ?? "audio");
        return null;
    }

    private static string? ExtensionOf(string? name)
    {
        var extension = Path.GetExtension(name ?? "").TrimStart('.').ToLowerInvariant();
        return extension.Length is > 0 and <= 5 ? extension : null;
    }

    private static string? ExtensionOfMime(string? mime) => mime?.ToLowerInvariant() switch
    {
        "audio/mpeg" or "audio/mp3" or "audio/mpeg3" => "mp3",
        "audio/mp4" or "audio/x-m4a" or "audio/m4a" => "m4a",
        "audio/aac" or "audio/x-aac" => "aac",
        "audio/flac" or "audio/x-flac" => "flac",
        "audio/ogg" or "audio/vorbis" => "ogg",
        "audio/opus" => "opus",
        "audio/webm" => "webm",
        "audio/wav" or "audio/x-wav" or "audio/vnd.wave" => "wav",
        "audio/x-ms-wma" => "wma",
        "audio/x-ape" or "audio/ape" => "ape",
        "application/zip" or "application/x-zip-compressed" => "zip",
        "application/vnd.rar" or "application/x-rar-compressed" or "application/x-rar" => "rar",
        "application/x-7z-compressed" => "7z",
        _ => null,
    };

    /// <summary>
    /// Reads the artist, the title, the duration and the estimated bitrate of a message.
    /// </summary>
    /// <param name="audio">
    /// The message.
    /// </param>
    /// <returns>
    /// The track; <see langword="null"/> when the file is not music.
    /// </returns>
    public static TelegramTrack? Parse(TelegramAudio audio)
    {
        if (Classify(audio) is not var (kind, extension))
            return null;
        var stem = Path.GetFileNameWithoutExtension(audio.File.FileName ?? "").Trim();
        var parts = stem.Length > 0 ? ArtistSeparator().Split(stem, 2) : [];
        var recognized = !string.IsNullOrWhiteSpace(audio.Performer) && !string.IsNullOrWhiteSpace(audio.Title);
        string title;
        string? artist;
        if (recognized)
        {
            title = audio.Title!.Trim();
            artist = audio.Performer!.Trim();
        }
        else
        {
            title = !string.IsNullOrWhiteSpace(audio.Title) ? audio.Title.Trim() : parts.Length > 0 ? parts[^1].Trim() : "";
            artist = !string.IsNullOrWhiteSpace(audio.Performer) ? audio.Performer.Trim() : parts.Length == 2 ? parts[0].Trim() : null;
            if (title.Length == 0)
                title = stem.Length > 0 ? stem : audio.File.FileName ?? "Без названия";
        }

        var duration = audio.DurationSeconds is > 0 and var seconds ? seconds * 1000L : (long?)null;
        int? bitrate = kind == TelegramItemKind.Audio && duration is { } ms && audio.File.Size > 0
            ? (int)Math.Clamp(Math.Round(audio.File.Size * 8d / ms), 1, int.MaxValue)
            : null;
        return new(kind, title, string.IsNullOrWhiteSpace(artist) ? null : artist, duration, extension, bitrate, recognized);
    }

    [GeneratedRegex(@"\s+[-–—]\s+")]
    private static partial Regex ArtistSeparator();
}

/// <summary>
/// The references of messages in downloads and results.
/// </summary>
public static class TelegramReference
{
    /// <summary>
    /// The scheme of a download address.
    /// </summary>
    public const string Scheme = "telegram:";

    /// <summary>
    /// The ID of a message in references: <c>c123/45</c>.
    /// </summary>
    /// <param name="peer">
    /// The chat.
    /// </param>
    /// <param name="messageId">
    /// The message.
    /// </param>
    /// <returns>
    /// The ID.
    /// </returns>
    public static string Id(TelegramPeer peer, int messageId) => peer.Key + "/" + messageId.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The address a download keeps: the chat, its access hash and the message, so the file can be found again by its message.
    /// </summary>
    /// <param name="peer">
    /// The chat.
    /// </param>
    /// <param name="messageId">
    /// The message.
    /// </param>
    /// <returns>
    /// The address <c>telegram:c123:987/45</c>.
    /// </returns>
    public static string Address(TelegramPeer peer, int messageId) =>
        Scheme + peer.Key + ":" + peer.AccessHash.ToString(CultureInfo.InvariantCulture) + "/" + messageId.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads an address.
    /// </summary>
    /// <param name="address">
    /// The address.
    /// </param>
    /// <returns>
    /// The chat and the message; <see langword="null"/> when the address is not a Telegram message.
    /// </returns>
    public static (TelegramPeer Peer, int MessageId)? Read(string? address)
    {
        if (address is null || !address.StartsWith(Scheme, StringComparison.Ordinal))
            return null;
        var body = address[Scheme.Length..];
        var slash = body.LastIndexOf('/');
        var colon = body.IndexOf(':');
        if (slash < 0 || colon < 2 || colon > slash || TelegramPeer.KindOf(body[0]) is not { } kind ||
            !long.TryParse(body[1..colon], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id) ||
            !long.TryParse(body[(colon + 1)..slash], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var hash) ||
            !int.TryParse(body[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var message) || message <= 0)
            return null;
        return (new TelegramPeer(kind, id, hash), message);
    }
}

/// <summary>
/// What the owner chose for Telegram (<c>source_account.settings_json</c>, part of the open backup): the selected channels and the
/// switches. The session, the phone number and the data of the app are never here.
/// </summary>
public sealed record TelegramPreferences
{
    /// <summary>
    /// The channels whose feed and search the app uses.
    /// </summary>
    public IReadOnlyList<TelegramChannel> Channels { get; init; } = [];

    /// <summary>
    /// «Глобальный поиск Telegram»: off by default.
    /// </summary>
    public bool GlobalSearch { get; init; }

    /// <summary>
    /// «Обновлять ленту каналов в фоне»: on by default.
    /// </summary>
    public bool BackgroundRefresh { get; init; } = true;

    /// <summary>
    /// The name of the account shown after «Вход выполнен».
    /// </summary>
    public string? AccountName { get; init; }

    /// <summary>
    /// Whether the account has Telegram Premium (a larger file limit).
    /// </summary>
    public bool Premium { get; init; }

    /// <summary>
    /// When the background refresh last ran, in Unix milliseconds.
    /// </summary>
    public long? LastBackgroundRefresh { get; init; }

    /// <summary>
    /// Whether two preferences are the same.
    /// </summary>
    /// <param name="other">
    /// The other preferences.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when they are the same.
    /// </returns>
    public bool Equals(TelegramPreferences? other) => other is not null && Channels.SequenceEqual(other.Channels) &&
        GlobalSearch == other.GlobalSearch && BackgroundRefresh == other.BackgroundRefresh && AccountName == other.AccountName &&
        Premium == other.Premium && LastBackgroundRefresh == other.LastBackgroundRefresh;

    /// <summary>
    /// Gets the hash code.
    /// </summary>
    /// <returns>
    /// The hash code.
    /// </returns>
    public override int GetHashCode() => HashCode.Combine(Channels.Count, GlobalSearch, BackgroundRefresh, AccountName, LastBackgroundRefresh);
}

/// <summary>
/// The data of the app the owner registered at my.telegram.org, with the session after a sign-in; kept only in the secret store.
/// </summary>
internal sealed record TelegramSecret(int ApiId, string ApiHash, string? Session = null);

[JsonSerializable(typeof(TelegramPreferences))]
[JsonSerializable(typeof(TelegramSecret))]
[JsonSerializable(typeof(TelegramAudio))]
internal partial class TelegramJson : JsonSerializerContext;

internal static class TelegramJsonText
{
    internal static string Write(TelegramAudio audio) => JsonSerializer.Serialize(audio, TelegramJson.Default.TelegramAudio);

    internal static TelegramAudio? ReadAudio(string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, TelegramJson.Default.TelegramAudio);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
