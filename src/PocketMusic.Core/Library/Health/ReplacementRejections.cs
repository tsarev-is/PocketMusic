using PocketMusic.Core.DataSafety.Publishing;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// Who refused a replacement candidate.
/// </summary>
public enum RejectionReason
{
    /// <summary>
    /// The owner pressed «Оставить как есть».
    /// </summary>
    Owner,

    /// <summary>
    /// The check on the phone said «другая запись».
    /// </summary>
    DifferentRecording,

    /// <summary>
    /// «Качество не подтвердилось» after the download.
    /// </summary>
    NotConfirmed,
}

/// <summary>
/// A replacement candidate as a source shows it before the download.
/// </summary>
/// <param name="Key">
/// What tells the candidate: <see cref="FromSource"/>, <see cref="FromPeer"/> or <see cref="FromFile"/>.
/// </param>
/// <param name="Size">
/// The size the source shows, in bytes, when it shows one.
/// </param>
/// <param name="Format">
/// The format the source shows («MP3 320»), when it shows one.
/// </param>
public sealed record CandidateRef(string Key, long? Size = null, string? Format = null)
{
    /// <summary>
    /// A candidate a source names by its ID (a YouTube video, a Bandcamp track).
    /// </summary>
    /// <param name="source">
    /// The source.
    /// </param>
    /// <param name="id">
    /// Its ID at the source.
    /// </param>
    /// <param name="size">
    /// The size.
    /// </param>
    /// <param name="format">
    /// The format.
    /// </param>
    /// <returns>
    /// The candidate.
    /// </returns>
    public static CandidateRef FromSource(string source, string id, long? size = null, string? format = null) => new(source + ":" + id, size, format);

    /// <summary>
    /// A file of a Soulseek peer, told by the peer and the path; the size is checked apart, so that another file at that path is new.
    /// </summary>
    /// <param name="peer">
    /// The peer.
    /// </param>
    /// <param name="path">
    /// The path at the peer.
    /// </param>
    /// <param name="size">
    /// The size.
    /// </param>
    /// <param name="format">
    /// The format.
    /// </param>
    /// <returns>
    /// The candidate.
    /// </returns>
    public static CandidateRef FromPeer(string peer, string path, long size, string? format = null) => new("soulseek:" + peer + ":" + path, size, format);

    /// <summary>
    /// A file the owner sent, told by its content.
    /// </summary>
    /// <param name="sha256">
    /// Its SHA-256.
    /// </param>
    /// <returns>
    /// The candidate.
    /// </returns>
    public static CandidateRef FromFile(string sha256) => new("sha256:" + sha256);
}

/// <summary>
/// «Отклонённые кандидаты замены»: a refusal is kept for the pair «candidate and version of the primary file of the
/// track». It is lifted only when the primary file of the track changed, when the source shows another size or format without a download,
/// or, for a refusal of the check, when the verifier is newer. Neither a new press of «Найти копию лучше» nor the passing time lifts it.
/// </summary>
public sealed class ReplacementRejections(LibraryDbWriter writer, TimeProvider time)
{
    /// <summary>
    /// Records a refusal for the version of the file the replacement was meant for (the expected version of its task), not for whatever is
    /// primary when the owner answers: after a parallel replacement the refusal belongs to the old version and does not hold for the new one.
    /// </summary>
    /// <param name="candidate">
    /// The candidate.
    /// </param>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="expected">
    /// The version of the primary file the candidate was checked against.
    /// </param>
    /// <param name="reason">
    /// Who refused it.
    /// </param>
    /// <param name="verifierVersion">
    /// The version of the check for <see cref="RejectionReason.DifferentRecording"/> and <see cref="RejectionReason.NotConfirmed"/>.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when that file is no longer known.
    /// </returns>
    public Task<bool> RecordAsync(CandidateRef candidate, long trackId, FileSwapVersion expected, RejectionReason reason, int? verifierVersion = null) =>
        writer.ExecuteAsync(c => Record(c, candidate, trackId, expected, reason, verifierVersion));

    /// <summary>
    /// Records a refusal inside the caller's transaction, so that it commits with the outcome it comes from (<see cref="RecordAsync"/>).
    /// </summary>
    /// <param name="c">
    /// The open transaction of the writer.
    /// </param>
    /// <param name="candidate">
    /// The candidate.
    /// </param>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="expected">
    /// The version of the primary file the candidate was checked against.
    /// </param>
    /// <param name="reason">
    /// Who refused it.
    /// </param>
    /// <param name="verifierVersion">
    /// The version of the check.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when that file is no longer known.
    /// </returns>
    internal bool Record(SqliteConnection c, CandidateRef candidate, long trackId, FileSwapVersion expected, RejectionReason reason,
        int? verifierVersion = null)
    {
        if (c.Scalar<long>("SELECT count(*) FROM file WHERE id = @f", ("@f", expected.FileId)) == 0)
        {
            return false;
        }

        c.Execute(
            """
            INSERT INTO replacement_rejection (candidate_key, track_id, expected_file_id, reason, verifier_version, source_size, source_format, created_at)
            VALUES (@key, @track, @file, @reason, @version, @size, @format, @now)
            ON CONFLICT (candidate_key, track_id) DO UPDATE SET expected_file_id = excluded.expected_file_id, reason = excluded.reason,
                verifier_version = excluded.verifier_version, source_size = excluded.source_size, source_format = excluded.source_format,
                created_at = excluded.created_at
            """,
            ("@key", candidate.Key), ("@track", trackId), ("@file", expected.FileId), ("@reason", Name(reason)), ("@version", verifierVersion),
            ("@size", candidate.Size), ("@format", candidate.Format), ("@now", time.GetUtcNow().ToUnixTimeMilliseconds()));
        return true;
    }

    /// <summary>
    /// Tells which candidates of a track stay refused; a refusal whose condition is gone is forgotten.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="candidates">
    /// The candidates the sources show now.
    /// </param>
    /// <param name="verifierVersion">
    /// The version of the check on this phone.
    /// </param>
    /// <returns>
    /// The keys of the candidates that are shown folded under «Отклонённые (N)».
    /// </returns>
    public async Task<IReadOnlySet<string>> RejectedAsync(long trackId, IReadOnlyList<CandidateRef> candidates, int verifierVersion) =>
        (await ReasonsAsync(trackId, candidates, verifierVersion).ConfigureAwait(false)).Keys.ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The same as <see cref="RejectedAsync"/>, with who refused each candidate.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="candidates">
    /// The candidates the sources show now.
    /// </param>
    /// <param name="verifierVersion">
    /// The version of the check on this phone.
    /// </param>
    /// <returns>
    /// The refused candidates by their keys.
    /// </returns>
    public Task<IReadOnlyDictionary<string, RejectionReason>> ReasonsAsync(long trackId, IReadOnlyList<CandidateRef> candidates, int verifierVersion) =>
        writer.ExecuteAsync<IReadOnlyDictionary<string, RejectionReason>>(c =>
        {
            var primary = Primary(c, trackId);
            var rows = c.Query(
                "SELECT candidate_key, expected_file_id, reason, verifier_version, source_size, source_format FROM replacement_rejection WHERE track_id = @t",
                r => (Key: r.GetString(0), File: r.GetInt64(1), Reason: r.GetString(2), Version: r.GetInt32OrNull(3), Size: r.GetInt64OrNull(4),
                    Format: r.GetStringOrNull(5)),
                ("@t", trackId)).ToDictionary(row => row.Key, StringComparer.Ordinal);
            var rejected = new Dictionary<string, RejectionReason>(StringComparer.Ordinal);
            foreach (var candidate in candidates)
            {
                if (!rows.TryGetValue(candidate.Key, out var row))
                {
                    continue;
                }

                var lifted = row.File != primary
                    || (candidate.Size is { } size && row.Size is { } before && size != before)
                    || (candidate.Format is { } format && row.Format is { } formatBefore && !string.Equals(format, formatBefore, StringComparison.OrdinalIgnoreCase))
                    || (row.Reason != "owner" && (row.Version ?? 0) < verifierVersion);
                if (lifted)
                {
                    c.Execute("DELETE FROM replacement_rejection WHERE candidate_key = @k AND track_id = @t", ("@k", candidate.Key), ("@t", trackId));
                }
                else
                {
                    rejected[candidate.Key] = Enum.GetValues<RejectionReason>().First(reason => Name(reason) == row.Reason);
                }
            }

            return rejected;
        });

    private static long? Primary(SqliteConnection c, long trackId) =>
        c.Scalar<long?>("SELECT file_id FROM track_file WHERE track_id = @t AND is_primary = 1", ("@t", trackId));

    private static string Name(RejectionReason reason) => reason switch
    {
        RejectionReason.Owner => "owner",
        RejectionReason.DifferentRecording => "different_recording",
        _ => "not_confirmed",
    };
}
