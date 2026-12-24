namespace PocketMusic.Core.Sync;

/// <summary>
/// Puts a list into bounds. Both sides do it to both lists, so that they compare the same; what comes from outside is never taken as it is.
/// </summary>
internal static class SyncGuard
{
    internal const int MaxTracks = 150_000;
    private const int MaxMarks = 50_000;
    private const int MaxPlaylists = 5_000;
    internal const int MaxEntries = 500_000;
    private const int MaxHashes = 32;
    private const int MaxName = 1000;
    private const int MaxText = 10_000;
    private const long MaxFile = 8L * 1024 * 1024 * 1024;

    // All the parts of a list together, in bytes: a phone has to hold it.
    internal const long MaxList = 96L * 1024 * 1024;

    // The year 3000, in milliseconds.
    private const long MaxTime = 32_503_680_000_000;

    /// <summary>
    /// Collects the parts of a list of the other device and stops at the first one that is too much, before the next is read.
    /// </summary>
    internal sealed class Intake
    {
        private long _bytes;
        private long _entries;

        public SyncList List { get; } = new();

        public void Add(SyncList part, int bytes)
        {
            _bytes += bytes;
            _entries += part.Playlists.Sum(p => (long)(p.Tracks?.Length ?? 0));
            if (_bytes > MaxList || _entries > MaxEntries)
                throw new SyncException(SyncFailure.Unexpected);
            List.Tracks.AddRange(part.Tracks);
            List.Hidden.AddRange(part.Hidden);
            List.Marks.AddRange(part.Marks);
            foreach (var playlist in part.Playlists)
            {
                if (playlist.More && List.Playlists.LastOrDefault() is { } first && first.Uid == playlist.Uid)
                    List.Playlists[^1] = first with { Tracks = [.. first.Tracks ?? [], .. playlist.Tracks ?? []] };
                else
                    List.Playlists.Add(playlist);
            }

            Check(List);
        }
    }

    private static void Check(SyncList list)
    {
        if (list.Tracks.Count > MaxTracks || list.Hidden.Count > MaxTracks || list.Marks.Count > MaxMarks || list.Playlists.Count > MaxPlaylists)
            throw new SyncException(SyncFailure.Unexpected);
    }

    /// <summary>
    /// Checks a list and cuts what is too long.
    /// </summary>
    /// <param name="list">
    /// The list.
    /// </param>
    /// <returns>
    /// The list within the bounds.
    /// </returns>
    public static SyncList Clean(SyncList list)
    {
        Check(list);
        if (list.Playlists.Sum(p => (long)(p.Tracks?.Length ?? 0)) > MaxEntries)
            throw new SyncException(SyncFailure.Unexpected);
        var ids = new HashSet<long>();
        var uids = new HashSet<string>(StringComparer.Ordinal);
        var playlists = new HashSet<string>(StringComparer.Ordinal);
        return new()
        {
            Tracks = [.. list.Tracks.Where(t => t is { Id: > 0, Size: >= 0 and <= MaxFile } && IsUid(t.Uid) && Enum.IsDefined(t.Place) && ids.Add(t.Id) && uids.Add(t.Uid)).Select(t =>
            {
                var files = Hashes(t.Files);
                return t with
                {
                    Files = files, Sounds = Hashes(t.Sounds), There = Uid(t.There), Key = Text(t.Key, 100), Mbid = Text(t.Mbid, 100), Artist = Text(t.Artist, 100),
                    At = Time(t.At), EditedAt = Time(t.EditedAt), Length = Math.Max(0, t.Length), Available = t.Available && files.Length > 0,
                    Tags = new(Text(t.Tags?.Title), Text(t.Tags?.Artist), Text(t.Tags?.Album), Text(t.Tags?.AlbumArtist)),
                    Like = Flag(t.Like, 0), Never = Flag(t.Never, 0), Thumb = Flag(t.Thumb, -1),
                };
            })],
            Hidden = [.. list.Hidden.Where(h => IsUid(h.Uid) && IsUid(h.There))],
            Marks = [.. list.Marks.Where(m => m is { Type: "artist" or "release_group" or "style", Kind: "like" or "never" }).Select(m => m with
            {
                Name = Text(m.Name) ?? "", Artist = Text(m.Artist), Mbid = Text(m.Mbid, 100), At = Time(m.At),
            }).Where(m => m.Name.Length > 0)],
            Playlists = [.. list.Playlists.Where(p => IsUid(p.Uid) && playlists.Add(p.Uid)).Select(p => p with
            {
                Name = Text(p.Name) ?? "", Description = Text(p.Description, MaxText, lines: true), Tracks = p.Tracks ?? [], At = Time(p.At), There = Uid(p.There),
            }).Where(p => p.Gone || p.Name.Length > 0)],
        };
    }

    /// <summary>
    /// Makes a text of the other side fit to be shown and stored.
    /// </summary>
    /// <param name="text">
    /// The text.
    /// </param>
    /// <param name="longest">
    /// How many characters stay.
    /// </param>
    /// <param name="lines">
    /// Whether line breaks may stay.
    /// </param>
    /// <returns>
    /// The text without control characters, or <c>null</c> when nothing is left.
    /// </returns>
    public static string? Text(string? text, int longest = MaxName, bool lines = false)
    {
        if (text is null)
            return null;
        if (text.Any(c => char.IsControl(c) && !(lines && c is '\n' or '\r')))
            text = string.Concat(text.Where(c => !char.IsControl(c) || lines && c is '\n' or '\r'));
        text = text.Trim(' ');
        if (text.Length > longest)
            text = text[..(char.IsHighSurrogate(text[longest - 1]) ? longest - 1 : longest)];
        return text.Length == 0 ? null : text;
    }

    public static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigitLower);

    public static bool IsUid(string? uid) => uid is { Length: 32 } && uid.All(char.IsAsciiHexDigitLower);

    private static string? Uid(string? uid) => IsUid(uid) ? uid : null;

    private static string[] Hashes(string[]? hashes) => [.. (hashes ?? []).Where(IsHash).Take(MaxHashes)];

    private static SyncFlag? Flag(SyncFlag? flag, int least) => flag is null ? null : flag with { Value = Math.Clamp(flag.Value, least, 1), At = Time(flag.At) };

    private static long Time(long at) => Math.Clamp(at, 0, MaxTime);

    /// <summary>
    /// Moves the times of a list into another clock. The times 0 and 1 stand for «never» and «nobody knows» and stay.
    /// </summary>
    /// <param name="list">
    /// The list.
    /// </param>
    /// <param name="offset">
    /// What to add, in milliseconds.
    /// </param>
    /// <returns>
    /// The list in the other clock.
    /// </returns>
    public static SyncList Shift(SyncList list, long offset)
    {
        long At(long at) => Move(at, offset);
        SyncFlag? Flag(SyncFlag? flag) => flag is null ? null : flag with { At = At(flag.At) };
        return new()
        {
            Tracks = list.Tracks.ConvertAll(t => t with { At = At(t.At), EditedAt = At(t.EditedAt), Like = Flag(t.Like), Never = Flag(t.Never), Thumb = Flag(t.Thumb) }),
            Hidden = list.Hidden,
            Marks = list.Marks.ConvertAll(m => m with { At = At(m.At) }),
            Playlists = list.Playlists.ConvertAll(p => p with { At = At(p.At) }),
        };
    }

    /// <summary>
    /// Moves one time into another clock.
    /// </summary>
    /// <param name="at">
    /// The time.
    /// </param>
    /// <param name="offset">
    /// What to add, in milliseconds.
    /// </param>
    /// <returns>
    /// The time in the other clock.
    /// </returns>
    public static long Move(long at, long offset) => at <= 1 ? at : Math.Max(2, at + offset);
}
