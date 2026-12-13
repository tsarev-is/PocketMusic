using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Analysis;

/// <summary>
/// Refreshes dirty album measurements in the writer transaction. Failed derived updates stay dirty for the next write.
/// </summary>
internal sealed class AlbumAnalysisRefresh(ILogger<AlbumAnalysisRefresh> logger)
{
    private SqliteConnection? _readyConnection;

    internal void Flush(SqliteConnection connection)
    {
        if (_readyConnection != connection)
        {
            if (connection.Scalar<int>("SELECT count(*) FROM sqlite_master WHERE name='file_analysis'") == 0) return;
            _readyConnection = connection;
        }

        foreach (var release in connection.Query("SELECT id FROM release WHERE analysis_dirty=1", r => r.GetInt64(0)))
        {
            connection.Execute("SAVEPOINT album_measurements");
            try
            {
                RefreshRelease(connection, release);
            }
            catch (Exception ex) when (ex is SqliteException or InvalidCastException or OverflowException)
            {
                connection.Execute("ROLLBACK TO album_measurements");
                logger.LogWarning(ex, "Postponed album loudness calculation for release {ReleaseId}.", release);
            }
            connection.Execute("RELEASE album_measurements");
        }
    }

    private static void RefreshRelease(SqliteConnection c, long release)
    {
        var tracks = c.Query("""
            SELECT a.r128_hist,a.true_peak,a.file_id FROM track t
            LEFT JOIN v_track_playable_file pf ON pf.track_id=t.id
            LEFT JOIN file_analysis a ON a.file_id=pf.file_id AND a.state='done'
            WHERE t.release_id=@release AND t.state='active'
            """, r => (Histogram: r.IsDBNull(0) ? null : (byte[])r[0], Peak: r.GetDoubleOrNull(1), File: r.GetInt64OrNull(2)), ("@release", release));
        bool complete = tracks.Count > 0 && tracks.All(t => t.Histogram != null);
        var bins = new long[AnalysisTuning.HistogramBins];
        if (complete)
        {
            foreach (var track in tracks)
            {
                try
                {
                    var counts = AlbumHistogram.Unpack(track.Histogram!);
                    for (int i = 0; i < bins.Length; i++) bins[i] += counts[i];
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
                {
                    complete = false;
                    c.Execute("""
                        UPDATE file_analysis SET state='pending',generation=generation+1,r128_hist=NULL,
                            decode_after=0,decode_attempts=0 WHERE file_id=@id
                        """, ("@id", track.File));
                }
            }
        }
        c.Execute("UPDATE release SET rg_album_gain_calc=@gain,rg_album_peak_calc=@peak,analysis_dirty=0 WHERE id=@release",
            ("@gain", complete ? AlbumHistogram.Gain(bins) : null),
            ("@peak", complete ? tracks.Max(t => t.Peak) : null), ("@release", release));
    }
}
