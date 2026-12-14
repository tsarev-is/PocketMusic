using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Library.Ui;

/// <summary>
/// Identifies a release, artist, playlist or the favorites collection.
/// </summary>
public sealed record PinTarget(string Type, long Id);
/// <summary>
/// Stores the target and the action performed when its tile is tapped.
/// </summary>
public sealed record Pin(PinTarget Target, string Action = "open");
/// <summary>
/// Keeps the original position and tap action for undo.
/// </summary>
public sealed record RemovedPin(int Position, Pin Pin);
/// <summary>
/// Describes the outcome of an attempt to pin an object.
/// </summary>
public enum PinResult { Added, AlreadyPinned, PinLimitReached, Unavailable }

/// <summary>
/// Persists the ordered row of up to nine library pins.
/// </summary>
public sealed class PinService(LibraryDbWriter writer)
{
    internal static List<Pin> Read(SqliteConnection c) => c.Query(
        "SELECT target_type,target_id,tap_action FROM pin ORDER BY position",
        r => new Pin(new(r.GetString(0), r.GetInt64(1)), r.GetString(2)));

    /// <summary>
    /// Returns available pins in display order.
    /// </summary>
    public Task<List<Pin>> ReadAsync() => writer.Database.ReadAsync(c =>
        Read(c).Where(pin => Available(c, pin.Target)).ToList());
    /// <summary>
    /// Adds an available target at the end of the row and reports duplicates or the limit.
    /// </summary>
    public Task<PinResult> PinAsync(PinTarget target) => writer.ExecuteAsync(c =>
    {
        RemoveUnavailable(c);
        var pins = Read(c);
        if (pins.Any(p => p.Target == target)) return PinResult.AlreadyPinned;
        if (pins.Count >= 9) return PinResult.PinLimitReached;
        if (!Available(c, target)) return PinResult.Unavailable;
        pins.Add(new(target));
        Write(c, pins);
        return PinResult.Added;
    });

    /// <summary>
    /// Removes the target and returns its previous position and action.
    /// </summary>
    public Task<RemovedPin?> UnpinAsync(PinTarget target) => writer.ExecuteAsync(c => Remove(c, target));
    /// <summary>
    /// Reinserts a removed pin at its saved position when space permits.
    /// </summary>
    public Task RestoreAsync(RemovedPin removed) => writer.ExecuteAsync(c => Restore(c, removed));

    internal static RemovedPin? Remove(SqliteConnection c, PinTarget target)
    {
        var pins = Read(c);
        var index = pins.FindIndex(p => p.Target == target);
        if (index < 0) return null;
        var removed = new RemovedPin(index, pins[index]);
        pins.RemoveAt(index);
        Write(c, pins);
        return removed;
    }

    internal static void Restore(SqliteConnection c, RemovedPin removed)
    {
        var pins = Read(c);
        if (pins.Count >= 9 || pins.Any(p => p.Target == removed.Pin.Target)) return;
        pins.Insert(Math.Min(removed.Position, pins.Count), removed.Pin);
        Write(c, pins);
    }

    internal static List<RemovedPin> RemoveUnavailable(SqliteConnection c)
    {
        var pins = Read(c);
        var removed = new List<RemovedPin>();
        for (var i = 0; i < pins.Count; i++)
        {
            if (!Available(c, pins[i].Target)) removed.Add(new(i, pins[i]));
        }
        if (removed.Count > 0) Write(c, pins.Except(removed.Select(r => r.Pin)));
        return removed;
    }

    private static bool Available(SqliteConnection c, PinTarget target)
    {
        if (target.Type == "favorites") return true;
        var query = target.Type switch
        {
            "release" => "SELECT EXISTS(SELECT 1 FROM v_track_visible WHERE release_id=@id)",
            "artist" => "SELECT EXISTS(SELECT 1 FROM v_track_visible t JOIN recording_artist ra ON ra.recording_id=t.recording_id WHERE ra.artist_id=@id OR ra.credit_id=@id)",
            "playlist" => "SELECT EXISTS(SELECT 1 FROM playlist WHERE id=@id AND kind IN ('manual','imported','smart'))",
            _ => throw new ArgumentOutOfRangeException(nameof(target)),
        };
        return c.Scalar<int>(query, ("@id", target.Id)) != 0;
    }

    /// <summary>
    /// Updates the action performed when the tile is tapped.
    /// </summary>
    public Task SetActionAsync(PinTarget target, string action) => writer.ExecuteAsync(c => c.Execute(
        "UPDATE pin SET tap_action=@action WHERE target_type=@type AND target_id=@id",
        ("@action", action), ("@type", target.Type), ("@id", target.Id)));

    /// <summary>
    /// Moves the target to a zero-based position in the row.
    /// </summary>
    public Task MoveAsync(PinTarget target, int position) => writer.ExecuteAsync(c =>
    {
        var pins = Read(c);
        var item = pins.FirstOrDefault(p => p.Target == target);
        if (item == null) return;
        pins.Remove(item);
        pins.Insert(Math.Clamp(position, 0, pins.Count), item);
        Write(c, pins);
    });

    private static void Write(SqliteConnection c, IEnumerable<Pin> pins)
    {
        c.Execute("DELETE FROM pin");
        var i = 0;
        foreach (var p in pins) c.Execute("INSERT INTO pin VALUES (@pos,@type,@id,@action)",
            ("@pos", i++), ("@type", p.Target.Type), ("@id", p.Target.Id), ("@action", p.Action));
    }
}
