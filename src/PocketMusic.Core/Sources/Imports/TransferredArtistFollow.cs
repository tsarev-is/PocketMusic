using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Sources.Imports;

/// <summary>
/// Resolves a single explicit follow using the existing artist lookup and artist follow fields.
/// </summary>
public sealed class TransferredArtistFollow(MusicBrainzClient musicBrainz, LibraryDbWriter writer)
{
    internal const string ConsentKey = "account_transfer_follow_disclosure";

    public Task<bool> HasConsentAsync() => writer.Database.ReadAsync(c =>
        c.Scalar<long>("SELECT count(*) FROM app_setting WHERE key=@key", ("@key", ConsentKey)) != 0);

    public async Task<IReadOnlyList<MbArtist>> FindAsync(TransferredArtist artist, CancellationToken token = default)
    {
        if (artist.LocalId is long local && await writer.Database.ReadAsync(c => c.Scalar<string>(
            "SELECT mbid FROM artist WHERE id=@id", ("@id", local)), token).ConfigureAwait(false) is { } id)
            return [new(id, artist.Name, null, null, null, null, null, null, null)];
        var match = await musicBrainz.SearchArtistsAsync(artist.Name, OutboundIntent.ArtistDiscography, token).ConfigureAwait(false);
        var exact = match.Value.Where(candidate => IsExact(artist, candidate)).ToArray();
        return exact.Length > 0 ? exact : match.Value;
    }

    public static bool IsExact(TransferredArtist artist, MbArtist choice) =>
        AccountTransferPlan.NameKey(artist.Name) == AccountTransferPlan.NameKey(choice.Name);

    public Task FollowAsync(string source, TransferredArtist artist, MbArtist? selected) => writer.ExecuteAsync(c =>
    {
        var local = artist.LocalId;
        if (local is null && selected is not null)
            local = c.Scalar<long?>("SELECT id FROM artist WHERE mbid=@id ORDER BY followed DESC,id LIMIT 1", ("@id", selected.Id));
        if (local is null && source == "youtube_music" && artist.SourceId is { } channel)
            local = c.Scalar<long?>("SELECT artist_id FROM transfer_follow_channel WHERE channel_id=@id", ("@id", channel));
        if (local is null)
        {
            var name = selected?.Name ?? artist.Name;
            local = c.Insert("""
                INSERT INTO artist(name,name_norm,sort_name,mbid) VALUES(@name,@norm,@sort,@id)
                """, ("@name", name), ("@norm", NameNormalizer.Normalize(name)), ("@sort", SortName.Compute(name)), ("@id", selected?.Id));
        }
        c.Execute("""
            INSERT OR IGNORE INTO transfer_follow_channel(artist_id,channel_id)
            SELECT @id,@channel WHERE @channel IS NOT NULL AND EXISTS (SELECT 1 FROM artist WHERE id=@id AND followed=0);
            UPDATE artist SET followed=1,follow_auto_download=0,mbid=coalesce(@mbid,mbid),followed_at=@now,
                follow_since_date=NULL,follow_since_title=NULL,follow_last_check_at=NULL,follow_last_check_ok=NULL,follow_last_ok_at=NULL,
                follow_source=CASE WHEN @channel IS NULL THEN follow_source ELSE 'YouTubeMusic' END,
                follow_source_id=coalesce(@channel,follow_source_id)
            WHERE id=@id AND followed=0;
            UPDATE transfer_item SET related_artist_id=@id
            WHERE source=@source AND kind='artist' AND item_key=@key;
            INSERT OR IGNORE INTO app_setting(key,value,updated_at) VALUES(@setting,'true',@now);
            """, ("@id", local), ("@mbid", selected?.Id), ("@channel", source == "youtube_music" ? artist.SourceId : null),
            ("@source", source), ("@key", artist.Key), ("@setting", ConsentKey), ("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
    });
}
