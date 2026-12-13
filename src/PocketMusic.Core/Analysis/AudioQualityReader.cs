using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Analysis;

/// <summary>
/// Supplies packet-measured quality to callers evaluating a file against a target.
/// </summary>
public sealed class AudioQualityReader(LibraryDbWriter writer, IAudioAnalyzer analyzer, IPublishFileSystem files)
{
    /// <summary>
    /// Reads the measured profile, decoding the file on demand when its packet count is missing.
    /// </summary>
    public async Task<AudioFileProfile?> ReadAsync(long fileId, bool sourceNamesV0 = false, CancellationToken token = default)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        var file = await writer.Database.ReadAsync(c => c.Query("""
            SELECT f.path,f.size,f.mtime,a.generation,a.effective_bitrate_kbps,a.nominal_codec,
                a.nominal_bitrate_kbps,a.bitrate_mode,f.bitrate
            FROM file f JOIN file_analysis a ON a.file_id=f.id WHERE f.id=@id AND f.publish_state='published'
            """, r => new
            {
                Path = r.GetString(0), Stamp = new FileStamp(r.GetInt64(1), r.GetInt64(2)), Generation = r.GetInt64(3),
                Effective = r.GetInt32OrNull(4), Codec = r.GetStringOrNull(5), Nominal = r.GetInt32OrNull(6),
                Mode = r.GetStringOrNull(7), TagBitrate = r.GetInt32OrNull(8),
            }, ("@id", fileId)).SingleOrDefault(), token).ConfigureAwait(false);
        if (file is null || files.GetStamp(file.Path) != file.Stamp) return null;
        if (file.Effective is > 0 && file.Codec is { } codec)
        {
            Enum.TryParse<AudioBitrateMode>(file.Mode, out var mode);
            var nominal = new NominalAudioProfile(codec, file.Nominal ?? file.TagBitrate, mode);
            if (nominal.WithSourceV0(sourceNamesV0) == nominal) return new(file.Effective, nominal);

            return await SaveAsync(new(file.Effective, nominal.WithSourceV0(sourceNamesV0))).ConfigureAwait(false);
        }

        // A declared bitrate alone is insufficient, including when tags and source estimates disagree.
        var measured = await Task.Run(() => analyzer.Analyze(file.Path, token), token).ConfigureAwait(false);
        if (measured.Profile is not { EffectiveBitrateKbps: > 0 } profile) return null;
        profile = profile with { Nominal = profile.Nominal with { BitrateKbps = profile.Nominal.BitrateKbps ?? file.TagBitrate } };
        return await SaveAsync(profile with { Nominal = profile.Nominal.WithSourceV0(sourceNamesV0) }).ConfigureAwait(false);

        Task<AudioFileProfile?> SaveAsync(AudioFileProfile profileToSave) => writer.ExecuteAsync<AudioFileProfile?>(c =>
        {
            if (files.GetStamp(file.Path) != file.Stamp || c.Scalar<long>("""
                SELECT count(*) FROM file f JOIN file_analysis a ON a.file_id=f.id
                WHERE f.id=@id AND f.path=@path AND f.size=@size AND f.mtime=@mtime AND a.generation=@generation
                  AND f.publish_state='published'
                """, ("@id", fileId), ("@path", file.Path), ("@size", file.Stamp.Size),
                ("@mtime", file.Stamp.MtimeMs), ("@generation", file.Generation)) != 1) return null;
            AnalysisStore.SaveProfile(c, fileId, profileToSave);
            return profileToSave;
        }, token);
    }
}
