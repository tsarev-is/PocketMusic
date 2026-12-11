using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Library;

/// <summary>
/// A primary published file eligible for the sharing catalogue.
/// </summary>
public sealed record ShareableFile(long Id, string Path, long Size);

/// <summary>
/// Reads the current sharing catalogue from committed primary library files.
/// </summary>
public sealed class SharingIndex(LibraryDatabase database)
{
    /// <summary>
    /// Lists shareable files for the Soulseek index.
    /// </summary>
    public Task<IReadOnlyList<ShareableFile>> ReadAsync(CancellationToken token = default) =>
        database.ReadAsync<IReadOnlyList<ShareableFile>>(c => c.Query("SELECT id,path,size FROM v_shareable_file ORDER BY path",
            r => new ShareableFile(r.GetInt64(0), r.GetString(1), r.GetInt64(2))), token);
}
