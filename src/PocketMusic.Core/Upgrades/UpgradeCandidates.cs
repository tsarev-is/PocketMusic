using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Upgrades;

/// <summary>
/// A candidate of a track of the pilot, and what a look at it found.
/// </summary>
/// <param name="VideoId">
/// The element of YouTube Music.
/// </param>
/// <param name="Found">
/// The row of the search, or <see langword="null"/> for the video the file came from.
/// </param>
/// <param name="Looked">
/// Whether a look at it ended with an answer.
/// </param>
/// <param name="Stream">
/// The stream of that look.
/// </param>
internal sealed record PilotCopy(string VideoId, RawResult? Found, bool Looked, ProbedStream? Stream);

/// <summary>
/// The checkpoint of the search for one track: the candidates of both routes and the looks made. It is kept in the database, so that a run
/// that broke off, a retry and the other route go on from it instead of asking again.
/// </summary>
internal static class UpgradeCandidates
{
    /// <summary>
    /// The candidates of one track on both routes.
    /// </summary>
    internal const int MaxCandidates = 3;

    /// <summary>
    /// The looks at the streams one track gets on both routes.
    /// </summary>
    internal const int MaxLooks = 2;

    internal static List<PilotCopy> Read(SqliteConnection c, UpgradeItemKey key) => c.Query(
        "SELECT video_id, facts_json, looked, stream_json FROM upgrade_pilot_candidate WHERE track_id = @t AND route = @r ORDER BY position",
        r => new PilotCopy(r.GetString(0),
            r.GetStringOrNull(1) is { } facts ? JsonSerializer.Deserialize(facts, UpgradeJson.Default.FoundRow)!.ToRaw(r.GetString(0)) : null,
            r.GetBoolean(2),
            r.GetStringOrNull(3) is { } stream ? JsonSerializer.Deserialize(stream, UpgradeJson.Default.StreamRow)!.ToStream() : null),
        ("@t", key.TrackId), ("@r", UpgradeRoutes.Name(key.Route)));

    internal static int Looks(SqliteConnection c, long track) =>
        c.Scalar<int>("SELECT count(*) FROM upgrade_pilot_candidate WHERE track_id = @t AND looked = 1", ("@t", track));

    internal static bool IsSearched(SqliteConnection c, UpgradeItemKey key) => c.Scalar<long>(
        "SELECT searched FROM upgrade_pilot_track WHERE track_id = @t AND route = @r", ("@t", key.TrackId), ("@r", UpgradeRoutes.Name(key.Route))) != 0;

    internal static void Save(SqliteConnection c, UpgradeItemKey key, IEnumerable<PilotCopy> copies)
    {
        var position = 0;
        foreach (var copy in copies)
            c.Execute(
                "INSERT OR IGNORE INTO upgrade_pilot_candidate (track_id, route, position, video_id, facts_json) VALUES (@t, @r, @p, @v, @f)",
                ("@t", key.TrackId), ("@r", UpgradeRoutes.Name(key.Route)), ("@p", position++), ("@v", copy.VideoId),
                ("@f", copy.Found is { } found ? JsonSerializer.Serialize(FoundRow.From(found), UpgradeJson.Default.FoundRow) : null));
        c.Execute("UPDATE upgrade_pilot_track SET searched = 1 WHERE track_id = @t AND route = @r",
            ("@t", key.TrackId), ("@r", UpgradeRoutes.Name(key.Route)));
    }

    internal static void SaveLook(SqliteConnection c, long track, string videoId, ProbedStream? stream) => c.Execute(
        "UPDATE upgrade_pilot_candidate SET looked = 1, stream_json = @s WHERE track_id = @t AND video_id = @v",
        ("@s", stream is null ? null : JsonSerializer.Serialize(StreamRow.From(stream), UpgradeJson.Default.StreamRow)), ("@t", track), ("@v", videoId));
}

/// <summary>
/// The facts of a search row a download request is made of.
/// </summary>
internal sealed record FoundRow(string Title, IReadOnlyList<string> Artists, string? Album, long? DurationMs, double Officiality, string? AlbumId,
    string? ArtistId, string? ThumbnailUrl)
{
    internal static FoundRow From(RawResult raw) =>
        new(raw.Title, raw.Artists, raw.Album, raw.DurationMs, raw.Officiality, raw.AlbumId, raw.ArtistId, raw.ThumbnailUrl);

    internal RawResult ToRaw(string id) => new(RawKind.Track, "YouTubeMusic", id, Title, Artists, Album, DurationMs, Officiality)
    {
        AlbumId = AlbumId, ArtistId = ArtistId, ThumbnailUrl = ThumbnailUrl,
    };
}

/// <summary>
/// The stream a look found.
/// </summary>
internal sealed record StreamRow(string FormatId, string Codec, double? Kbps, long? Size, long? DurationMs)
{
    internal static StreamRow From(ProbedStream stream) =>
        new(stream.FormatId, stream.Quality.Codec, stream.Quality.Kbps, stream.Size, stream.DurationMs);

    internal ProbedStream ToStream() => new(FormatId, new QualityFacts(Codec, Kbps) { Evidence = QualityEvidence.Declared }, Size, DurationMs);
}

[JsonSerializable(typeof(FoundRow))]
[JsonSerializable(typeof(StreamRow))]
internal sealed partial class UpgradeJson : JsonSerializerContext;
