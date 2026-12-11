using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Sources.Imports;

internal static class TransferContributions
{
    internal static void Record(SqliteConnection c, string source, string kind, string key, long? local, string title,
        string batch, string state, string? sourceId, long? wish = null, bool heart = false) => c.Execute("""
        INSERT INTO transfer_item(source,kind,item_key,local_ref,name,batch_key,state,source_id,wishlist_id,heart)
        VALUES(@source,@kind,@key,@local,@title,@batch,@state,@sourceId,@wish,@heart)
        ON CONFLICT(batch_key,kind,item_key) DO UPDATE SET
          state=excluded.state,local_ref=excluded.local_ref,wishlist_id=coalesce(excluded.wishlist_id,transfer_item.wishlist_id),
          heart=max(transfer_item.heart,excluded.heart)
        """, ("@source", source), ("@kind", kind), ("@key", key), ("@local", local), ("@title", title),
        ("@batch", batch), ("@state", state), ("@sourceId", sourceId), ("@wish", wish), ("@heart", heart ? 1 : 0));

    internal static bool AddHeart(SqliteConnection c, string source, string batch, string key, string title, string? sourceId,
        long recording, long track, long now, long? historyId = null)
    {
        if (c.Scalar<long>("""
            SELECT count(*) FROM transfer_item WHERE source=@source AND kind='saved_track' AND local_ref=@recording
                AND heart=1 AND state='removed_by_owner'
            """, ("@source", source), ("@recording", recording)) > 0)
            return false;
        var added = c.Execute("""
            INSERT INTO feedback(target_type,target_id,kind,created_at_utc,surface,context_track_id,history_import_id,import_batch)
            SELECT 'recording',@recording,'like',@now,'import',@track,@history,@batch
            WHERE NOT EXISTS (SELECT 1 FROM feedback WHERE target_type='recording' AND target_id=@recording AND kind='like')
            """, ("@recording", recording), ("@track", track), ("@now", now), ("@history", historyId), ("@batch", batch)) > 0;
        Record(c, source, "saved_track", key, recording, title, batch, added ? "applied" : "observed", sourceId, heart: true);
        return added;
    }

    internal static void Remove(SqliteConnection c, string batch)
    {
        var ownedHearts = c.Query("""
            SELECT id,target_id FROM feedback WHERE import_batch=@batch AND target_type='recording' AND kind='like'
            """, r => (Id: r.GetInt64(0), Target: r.GetInt64(1)), ("@batch", batch));
        c.Execute("""
            UPDATE transfer_item SET state='undone'
            WHERE batch_key=@batch AND state IN ('applied','observed')
            """, ("@batch", batch));
        foreach (var heart in ownedHearts)
        {
            var next = c.Scalar<string>("""
                SELECT batch_key FROM transfer_item
                WHERE kind='saved_track' AND local_ref=@target AND heart=1 AND state IN ('applied','observed')
                ORDER BY id LIMIT 1
                """, ("@target", heart.Target));
            if (next is null)
                c.Execute("DELETE FROM feedback WHERE id=@id", ("@id", heart.Id));
            else
                c.Execute("""
                    UPDATE feedback SET import_batch=@next,history_import_id=(SELECT id FROM history_import WHERE batch_key=@next)
                    WHERE id=@id
                    """, ("@next", next), ("@id", heart.Id));
        }
    }

    internal static void OwnerHeart(SqliteConnection c, long recording, bool removed)
    {
        if (removed)
            c.Execute("""
                UPDATE transfer_item SET state='removed_by_owner'
                WHERE kind='saved_track' AND local_ref=@recording AND heart=1 AND state IN ('applied','observed')
                """, ("@recording", recording));
        else
            c.Execute("""
                UPDATE feedback SET import_batch=NULL,history_import_id=NULL
                WHERE target_type='recording' AND kind='like' AND target_id=@recording
                """, ("@recording", recording));
    }
}
