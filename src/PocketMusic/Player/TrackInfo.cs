using System.Globalization;
using PocketMusic.Core.Library;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Text;
using PocketMusic.Texts;

namespace PocketMusic.Player;

/// <summary>
/// One line of the sheet «О треке».
/// </summary>
/// <param name="Label">
/// What the line is about.
/// </param>
/// <param name="Value">
/// The value.
/// </param>
public sealed record TrackInfoLine(string Label, string Value);

/// <summary>
/// The MusicBrainz row of the sheet: the state read when the sheet opened and what the owner can do with it.
/// </summary>
/// <param name="TrackId">
/// The track.
/// </param>
/// <param name="Status">
/// The state.
/// </param>
/// <param name="Actions">
/// What the buttons of the row do.
/// </param>
public sealed record MusicBrainzRowModel(long TrackId, EnrichmentStatus Status, ITrackEnrichment Actions);

/// <summary>
/// The sheet «О треке»: sections «Файл», «Формат», «Громкость».
/// </summary>
/// <param name="File">
/// Name and folder, size, date added, provenance.
/// </param>
/// <param name="Format">
/// Container, codec, bitrate, sample rate, bit depth, channels.
/// </param>
/// <param name="Loudness">
/// ReplayGain of the track and the album, the applied gain, the mode.
/// </param>
public sealed record TrackInfo(IReadOnlyList<TrackInfoLine> File, IReadOnlyList<TrackInfoLine> Format, IReadOnlyList<TrackInfoLine> Loudness)
{
    /// <summary>
    /// The source summary shown on the track card.
    /// </summary>
    public string Origin { get; init; } = DownloadTexts.ImportedFile;
    /// <summary>
    /// The verified HTTP or HTTPS address for the source action.
    /// </summary>
    public Uri? SourceUri { get; init; }

    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    /// <summary>
    /// Gets the MusicBrainz row; <see langword="null"/> for a track the enrichment does not concern.
    /// </summary>
    public MusicBrainzRowModel? MusicBrainz { get; init; }

    /// <summary>
    /// Builds the sections.
    /// </summary>
    /// <param name="details">
    /// The file, or <see langword="null"/> when it is unknown.
    /// </param>
    /// <param name="loudness">
    /// What the player applies to this track, when it is the current one.
    /// </param>
    /// <param name="mode">
    /// The loudness mode.
    /// </param>
    /// <returns>
    /// The sheet's sections.
    /// </returns>
    public static TrackInfo Build(TrackFileDetails? details, LoudnessInfo? loudness, LoudnessMode mode)
    {
        var file = new List<TrackInfoLine>();
        var format = new List<TrackInfoLine>();
        var volume = new List<TrackInfoLine>();
        if (details is not null)
        {
            var name = System.IO.Path.GetFileName(details.Path);
            var folder = System.IO.Path.GetDirectoryName(details.Path) ?? string.Empty;
            file.Add(new("Имя", name));
            file.Add(new("Папка", OwnerFolder(folder).Replace("Music/PocketMusic", "Music/\u2060PocketMusic", StringComparison.Ordinal)));
            file.Add(new("Размер", Size(details.Size)));
            file.Add(new("Добавлен", DateTimeOffset.FromUnixTimeMilliseconds(details.AddedAt).ToLocalTime().ToString("d MMMM yyyy", Russian)));
            file.Add(new("Происхождение", ShellTexts.Provenance(details.Provenance)));

            format.Add(new("Контейнер", details.Container.ToUpperInvariant()));
            format.Add(new("Кодек", details.Codec));
            if (details.BitrateKbps is { } bitrate)
            {
                format.Add(new("Битрейт", bitrate.ToString(Russian) + " кбит/с"));
            }

            if (details.SampleRate is { } rate)
            {
                format.Add(new("Частота", (rate / 1000.0).ToString("0.#", Russian) + " кГц"));
            }

            if (details.BitDepth is { } depth)
            {
                format.Add(new("Разрядность", depth.ToString(Russian) + " бит"));
            }

            if (details.Channels is { } channels)
            {
                format.Add(new("Каналы", ShellTexts.Channels(channels)));
            }

            volume.Add(new("Трек", details.TrackGainDb is { } track ? ShellTexts.Decibels(track) : "нет данных"));
            volume.Add(new("Альбом", details.AlbumGainDb is { } album ? ShellTexts.Decibels(album) : "нет данных"));
        }

        // The applied gain is the player's, so only the current track has it; another track shows only its stored tags, and
        // without any tags the sheet says there is no data and no gain.
        if (loudness is { } applied)
        {
            volume.Add(new(ShellTexts.LoudnessSection, ShellTexts.Loudness(applied)));
        }
        else if (details is not { TrackGainDb: not null } and not { AlbumGainDb: not null })
        {
            volume.Add(new(ShellTexts.LoudnessSection, ShellTexts.Loudness(new LoudnessInfo(LoudnessBasis.NoData))));
        }

        volume.Add(new("Режим", mode == LoudnessMode.Off ? "Выключено" : "Авто"));
        var info = new TrackInfo(file, format, volume);
        if (details?.Provenance != "download") return info;
        var source = details.OriginId?.Split(':')[0];
        var official = details.Officiality switch
        {
            "topic" or "official_channel" or "music_track" => DownloadTexts.Official,
            "video" => DownloadTexts.VideoUpload,
            _ => null,
        };
        return info with
        {
            Origin = string.Join(" · ", new[] { DownloadTexts.SourceLabel(source),
                DateTimeOffset.FromUnixTimeMilliseconds(details.FetchedAt ?? details.AddedAt).ToLocalTime().ToString("d MMMM", Russian),
                details.Quality, official }.OfType<string>()),
            SourceUri = Uri.TryCreate(details.OriginUrl, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" ? url : null,
        };
    }

    /// <summary>
    /// Gets every line, for tests and TalkBack.
    /// </summary>
    public IEnumerable<TrackInfoLine> All => File.Concat(Format).Concat(Loudness);

    /// <summary>
    /// The folder as the owner knows it, from the root of the phone's storage: «Music/PocketMusic/Library/…».
    /// </summary>
    /// <param name="folder">
    /// The absolute folder.
    /// </param>
    /// <returns>
    /// The folder without the storage root.
    /// </returns>
    public static string OwnerFolder(string folder) =>
        System.Text.RegularExpressions.Regex.Replace(folder, "^/(?:storage/emulated/\\d+|sdcard|storage/self/primary)(?:/|$)", string.Empty);

    private static string Size(long bytes) => bytes >= 1024 * 1024
        ? (bytes / 1024.0 / 1024.0).ToString("0.0", Russian) + " МБ"
        : Math.Max(1, bytes / 1024).ToString(Russian) + " КБ";
}
