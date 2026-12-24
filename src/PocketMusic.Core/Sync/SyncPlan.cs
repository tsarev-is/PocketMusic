using PocketMusic.Core.Text;

namespace PocketMusic.Core.Sync;

/// <summary>
/// A track of a playlist or of a change: its number here, or the number on the other device when it is still to be copied.
/// </summary>
internal readonly record struct SyncRef(long Here, long There);

internal enum SyncFlagKind
{
    Like,
    Never,
    Thumb,
}

/// <summary>
/// A track of the other device to be copied. The file goes into an own track when that one has lost its file, otherwise it is a track of its own,
/// and that of a purged one again when there was one.
/// </summary>
internal sealed record TrackCopy(SyncTrack Track, long Into, long At, long Former = 0);

/// <summary>
/// A track that goes to the trash, as long as its files are the ones that were compared.
/// </summary>
internal sealed record TrackRemoval(long Track, string[] Files, long At);

/// <summary>
/// A track that comes back from the trash, or only gets the time both sides agreed on. New is one that stays although the other side removed it: that
/// is a later word than the removal, for every device.
/// </summary>
internal sealed record TrackTime(long Track, long At, bool IsNew = false, bool IsGone = false);

internal sealed record FlagChange(SyncRef Track, SyncFlagKind Kind, int Value, long At);

internal sealed record TagChange(SyncRef Track, SyncTags Tags, long At);

/// <summary>
/// What a playlist becomes. The uid here is null for a new one. New is also one that stays although the other side deleted it.
/// </summary>
internal sealed record PlaylistChange(string? Here, string There, string Name, string? Description, IReadOnlyList<SyncRef> Tracks, long At, bool IsNew = false);

internal sealed record PlaylistRemoval(string Here, long At);

/// <summary>
/// Two tracks that are one. What is not known yet is the uid of the one that is still to be copied.
/// </summary>
internal sealed record TrackPair(SyncRef Track, string? Uid, string? There, string? File, bool Whole);

/// <summary>
/// What one device has to do to itself.
/// </summary>
internal sealed class SidePlan
{
    public List<TrackCopy> Copies { get; } = [];

    public List<TrackRemoval> Trash { get; } = [];

    public List<TrackTime> Restores { get; } = [];

    public List<TrackTime> Times { get; } = [];

    public List<FlagChange> Flags { get; } = [];

    public List<TagChange> Tags { get; } = [];

    /// <summary>
    /// The tags of the tracks whose files come in this sync.
    /// </summary>
    public List<TagChange> CopiedTags { get; } = [];

    public List<SyncMark> Marks { get; } = [];

    public List<PlaylistChange> Playlists { get; } = [];

    public List<PlaylistRemoval> Removals { get; } = [];

    /// <summary>
    /// The tracks both devices have after the sync.
    /// </summary>
    public List<TrackPair> Pairs { get; } = [];

    /// <summary>
    /// The playlists both devices had before it: the uid here and there.
    /// </summary>
    public List<(string Uid, string There)> PlaylistPairs { get; } = [];

    /// <summary>
    /// The tracks here that both devices have; what else stands in a playlist is not the business of the other device.
    /// </summary>
    public HashSet<long> Shared { get; } = [];

    /// <summary>
    /// Whether something would be removed here: nothing leaves a device unseen, so its owner is asked first.
    /// </summary>
    public bool Asks => Trash.Count + Removals.Count > 0;
}

/// <summary>
/// What the two devices agreed on before they compare.
/// </summary>
/// <param name="First">
/// Whether they have no finished sync in common: nothing is removed or taken back then, both sides only add.
/// </param>
/// <param name="Steady">
/// Whether the clocks still differ as they did at the last sync. Otherwise one of them was set anew, and its times say little: a change of one side
/// alone goes before then, and a track that is wanted is wanted now.
/// </param>
/// <param name="HostKeeps">
/// Whether the owner wants to keep what would be removed on the host.
/// </param>
/// <param name="GuestKeeps">
/// The same for the guest.
/// </param>
/// <param name="Now">
/// The time of the sync in the clock of the host.
/// </param>
internal readonly record struct SyncTerms(bool First, bool Steady = true, bool HostKeeps = false, bool GuestKeeps = false, long Now = 0);

/// <summary>
/// Compares the lists of two devices. Both compute the same plan from the same lists, so the order of the sides is fixed: the host first.
/// The rule for everything is one: the later decision of the owner stays, and both sides get it with its own time, so it is the same decision for
/// a third device too. What was not done is still different the next time and comes again by itself.
/// </summary>
internal sealed class SyncPlan
{
    /// <summary>
    /// Times that differ by less are the same: the difference of the clocks is known only so well.
    /// </summary>
    internal const long Tolerance = 1000;

    /// <summary>
    /// How much later a decision is made to be that has to follow another one.
    /// </summary>
    internal const long Step = 2000;

    // Two files of one name whose lengths differ by more are not taken for the same recording.
    private const long SameLength = 3000;

    private readonly SyncTerms _terms;
    private readonly List<SyncTrack> _hosts;
    private readonly List<SyncTrack> _guests;
    private readonly List<Song> _songs = [];
    private readonly Dictionary<long, Song> _hostSongs = [];
    private readonly Dictionary<long, Song> _guestSongs = [];

    private SyncPlan(SyncList host, SyncList guest, SyncTerms terms)
    {
        _terms = terms;
        (_hosts, _guests) = (Visible(host, guest), Visible(guest, host));
        Match();
        PlanTracks();
        foreach (var song in _songs)
        {
            PlanFlags(song);
            PlanTags(song);
        }

        PlanMarks(host.Marks, guest.Marks);
        PlanPlaylists(host.Playlists, guest.Playlists);
    }

    public SidePlan Host { get; } = new();

    public SidePlan Guest { get; } = new();

    /// <summary>
    /// Compares two lists.
    /// </summary>
    /// <param name="host">
    /// The list of the device that listens.
    /// </param>
    /// <param name="guest">
    /// The list of the device that connects, with its times in the clock of the host.
    /// </param>
    /// <param name="terms">
    /// What the two agreed on.
    /// </param>
    /// <returns>
    /// The plan of both sides.
    /// </returns>
    public static SyncPlan Make(SyncList host, SyncList guest, SyncTerms terms) => new(host, guest, terms);

    /// <summary>
    /// The tracks whose audio has to be hashed: neither the memory of the syncs before nor the hash of a file says which track of the other side
    /// they are, but the audio may.
    /// </summary>
    /// <param name="mine">
    /// The list of this device.
    /// </param>
    /// <param name="theirs">
    /// The list of the other one.
    /// </param>
    /// <returns>
    /// The numbers of the tracks, also of those in the trash.
    /// </returns>
    public static List<long> Unmatched(SyncList mine, SyncList theirs)
    {
        static List<SyncTrack> Open(SyncList list, SyncList other)
        {
            var there = other.Tracks.Where(t => t.Place == SyncPlace.Library).ToList();
            var files = there.SelectMany(t => t.Files).ToHashSet(StringComparer.Ordinal);
            var uids = there.Select(t => t.Uid).ToHashSet(StringComparer.Ordinal);
            var known = there.Select(t => t.There).OfType<string>().ToHashSet(StringComparer.Ordinal);
            return [.. list.Tracks.Where(t => !(t.Place == SyncPlace.Library && (uids.Contains(t.Uid) || known.Contains(t.Uid) || t.There is { } id && uids.Contains(id)))
                && !t.Files.Any(files.Contains))];
        }

        var (own, others) = (Open(mine, theirs), Open(theirs, mine));
        var (removedHere, removedThere) = (Uids(mine), Uids(theirs));
        // One the other side removed is known without its audio, unless that side has music that is new: after a restore it may be the same.
        var isNewThere = others.Exists(t => t.Place == SyncPlace.Library && !IsRemoved(t, removedHere));
        var isLeftThere = others.Exists(t => t.Place == SyncPlace.Library);
        return others.Exists(t => t.Place != SyncPlace.Gone || t.Sounds.Length > 0)
            ? [.. own.Where(t => t is { Available: true, Sounds.Length: 0 } && (t.Place == SyncPlace.Library ? isNewThere || !IsRemoved(t, removedThere) : isLeftThere)).Select(t => t.Id)]
            : [];

        static HashSet<string> Uids(SyncList list) => list.Tracks.Where(t => t.Place != SyncPlace.Library).Select(t => t.Uid).ToHashSet(StringComparer.Ordinal);
        static bool IsRemoved(SyncTrack track, HashSet<string> removed) => track.Same && track.There is { } there && removed.Contains(there);
    }

    // What the owner hid on one device is left alone on both.
    private static List<SyncTrack> Visible(SyncList list, SyncList other)
    {
        var uids = other.Hidden.Select(h => h.Uid).ToHashSet(StringComparer.Ordinal);
        var there = other.Hidden.Select(h => h.There).ToHashSet(StringComparer.Ordinal);
        return [.. list.Tracks.Where(t => !uids.Contains(t.Uid) && !there.Contains(t.Uid) && !(t.There is { } id && uids.Contains(id))).OrderBy(t => t.Id)];
    }

    private sealed class Song(SyncTrack? host, SyncTrack? guest)
    {
        public SyncTrack? Host { get; } = host;

        public SyncTrack? Guest { get; } = guest;

        // More tracks of a side that are the same recording: they stand for themselves only when the first one goes.
        public List<SyncTrack> HostMore { get; } = [];

        public List<SyncTrack> GuestMore { get; } = [];

        // The pair is remembered, not met now.
        public bool IsKnown { get; init; }

        // The place of the track in the playlists is known to both sides.
        public bool IsWhole => Host is { Whole: true } && Guest is { Whole: true };

        // The side whose file goes to the other one in this sync, so its tags stay as they are until the next.
        public bool HostGives { get; set; }

        public bool GuestGives { get; set; }

        // Where the track is after the sync: its number there, or the one on the other side while it is still to be copied.
        public SyncRef? AtHost { get; set; }

        public SyncRef? AtGuest { get; set; }

        public bool IsShared => AtHost is not null && AtGuest is not null;
    }

    private static string Join(string a, string b) => a + "/" + b;

    private static string[] One(string? key) => key is null ? [] : [key];

    // The four ways the memory of the two sides says that tracks belong together, the surest first.
    private static readonly (Func<SyncTrack, string?> Host, Func<SyncTrack, string?> Guest)[] Memory =
    [
        (h => h.There is { } there ? Join(h.Uid, there) : null, g => g.There is { } there ? Join(there, g.Uid) : null),
        (h => h.There, g => g.Uid),
        (h => h.Uid, g => g.There),
        (h => h.Uid, g => g.Uid),
    ];

    private Song Add(SyncTrack? host, SyncTrack? guest, bool known)
    {
        var song = new Song(host, guest) { IsKnown = known };
        _songs.Add(song);
        if (host is not null)
            _hostSongs[host.Id] = song;
        if (guest is not null)
            _guestSongs[guest.Id] = song;
        return song;
    }

    private void Match()
    {
        var hosts = _hosts.Where(t => t.Place == SyncPlace.Library).ToList();
        var guests = _guests.Where(t => t.Place == SyncPlace.Library).ToList();
        foreach (var (host, guest) in Memory)
            Pair(t => One(host(t)), t => One(guest(t)), known: true);
        // Now only what is new to one side is left, and what the other side removed.
        Pair(t => t.Files, t => t.Files, known: false);
        Pair(t => t.Sounds, t => t.Sounds, known: false);

        // By the names only where they leave no doubt: one track on each side, and nothing that speaks against it. Otherwise both stay.
        var (goneHosts, goneGuests) = (new Removed(_hosts, atHost: true), new Removed(_guests, atHost: false));
        var hostKeys = hosts.Where(t => t.Key is not null).ToLookup(t => t.Key!, StringComparer.Ordinal);
        var guestKeys = guests.Where(t => t.Key is not null).ToLookup(t => t.Key!, StringComparer.Ordinal);
        foreach (var group in hostKeys)
        {
            if (group.Count() == 1 && guestKeys[group.Key].Take(2).ToList() is [var g] && group.First() is var h && !_hostSongs.ContainsKey(h.Id) && !_guestSongs.ContainsKey(g.Id)
                && SameId(h.Mbid, g.Mbid) && SameId(h.Artist, g.Artist) && (h.Length == 0 || g.Length == 0 || Math.Abs(h.Length - g.Length) <= SameLength)
                && goneGuests.Remembered(h) is null && goneHosts.Remembered(g) is null)
            {
                Add(h, g, known: false);
            }
        }

        void Pair(Func<SyncTrack, string[]> hostKeysOf, Func<SyncTrack, string[]> guestKeysOf, bool known)
        {
            var byKey = guests.SelectMany(g => guestKeysOf(g).Select(key => (key, g))).ToLookup(p => p.key, p => p.g, StringComparer.Ordinal);
            foreach (var h in hosts.Where(h => !_hostSongs.ContainsKey(h.Id)))
            {
                var found = hostKeysOf(h).SelectMany(key => byKey[key]).ToList();
                if (found.Count == 0)
                    continue;
                // One whose file is there goes before; the same recording twice on this side is not copied once more.
                if (found.Where(g => !_guestSongs.ContainsKey(g.Id)).OrderByDescending(g => g.Available).FirstOrDefault() is { } free)
                {
                    Add(h, free, known);
                }
                else
                {
                    var song = _hostSongs[h.Id] = _guestSongs[found[0].Id];
                    song.HostMore.Add(h);
                }
            }

            var hostsByKey = hosts.Where(h => _hostSongs.ContainsKey(h.Id)).SelectMany(h => hostKeysOf(h).Select(key => (key, h)))
                .ToLookup(p => p.key, p => p.h, StringComparer.Ordinal);
            foreach (var g in guests.Where(g => !_guestSongs.ContainsKey(g.Id)))
            {
                if (guestKeysOf(g).SelectMany(key => hostsByKey[key]).FirstOrDefault() is { } same)
                {
                    var song = _guestSongs[g.Id] = _hostSongs[same.Id];
                    song.GuestMore.Add(g);
                }
            }
        }
    }

    private static bool SameId(string? a, string? b) => a is null || b is null || a == b;

    // The tracks a side removed, by what a track of the other side may know them by.
    private sealed class Removed
    {
        private readonly bool _atHost;
        private readonly ILookup<string, SyncTrack>[] _memory;
        private readonly ILookup<string, SyncTrack> _exact;

        public Removed(IEnumerable<SyncTrack> tracks, bool atHost)
        {
            _atHost = atHost;
            var ordered = tracks.Where(t => t.Place != SyncPlace.Library).OrderBy(t => t.Place).ThenByDescending(t => t.At).ThenBy(t => t.Id).ToList();
            _memory = [.. Memory.Select(way => ordered.Select(t => (Key: atHost ? way.Host(t) : way.Guest(t), t)).Where(p => p.Key is not null)
                .ToLookup(p => p.Key!, p => p.t, StringComparer.Ordinal))];
            _exact = ordered.Where(t => t.Place == SyncPlace.Trash).SelectMany(t => t.Files.Concat(t.Sounds).Select(hash => (hash, t)))
                .ToLookup(p => p.hash, p => p.t, StringComparer.Ordinal);
        }

        public SyncTrack? Remembered(SyncTrack track)
        {
            for (var i = 0; i < Memory.Length; i++)
            {
                if ((_atHost ? Memory[i].Guest(track) : Memory[i].Host(track)) is { } key && _memory[i][key].FirstOrDefault() is { } found)
                    return found;
            }

            return null;
        }

        public IEnumerable<SyncTrack> InTrash(SyncTrack track) => track.Files.Concat(track.Sounds).SelectMany(hash => _exact[hash]);
    }

    private void PlanTracks()
    {
        foreach (var song in _songs)
        {
            var (h, g) = (song.Host!, song.Guest!);
            (song.AtHost, song.AtGuest) = (new(h.Id, g.Id), new(g.Id, h.Id));
            var at = Shared(TimeOf(h), h.Changed, TimeOf(g), g.Changed);
            // A file that was lost comes back from the other side, into the track that lost it.
            if (!h.Available && g.Available)
            {
                Host.Copies.Add(new(g, h.Id, Math.Max(at, h.At)));
                song.GuestGives = true;
            }
            else if (!g.Available && h.Available)
            {
                Guest.Copies.Add(new(h, g.Id, Math.Max(at, g.At)));
                song.HostGives = true;
            }

            Share(song, at, isNew: false);
        }

        PlanSingle(_hosts, _hostSongs, new Removed(_guests, atHost: false), Host, Guest, atHost: true, _terms.HostKeeps);
        PlanSingle(_guests, _guestSongs, new Removed(_hosts, atHost: true), Guest, Host, atHost: false, _terms.GuestKeeps);
        // Both removed it, maybe at different times. The later one holds, also against a device that still has the track.
        var gone = new Removed(_guests, atHost: false);
        foreach (var h in _hosts.Where(t => t.Place != SyncPlace.Library && !_hostSongs.ContainsKey(t.Id)))
        {
            if (gone.Remembered(h) is not { } g || _guestSongs.ContainsKey(g.Id))
                continue;
            var at = Shared(h.At, h.Changed, g.At, g.Changed);
            if (IsLater(at, h.At))
                Host.Times.Add(new(h.Id, at, IsGone: true));
            if (IsLater(at, g.At))
                Guest.Times.Add(new(g.Id, at, IsGone: true));
        }
    }

    private void PlanSingle(List<SyncTrack> tracks, Dictionary<long, Song> songs, Removed removed, SidePlan own, SidePlan other, bool atHost, bool keep)
    {
        var left = tracks.Where(t => t.Place == SyncPlace.Library && !songs.ContainsKey(t.Id)).ToList();
        // One removed track there is at most one here. Where several match, nobody can say which one was meant, and none goes.
        var matches = left.SelectMany(t => removed.Remembered(t) is { } known ? [known.Id] : removed.InTrash(t).Select(gone => gone.Id).Distinct()).CountBy(id => id).ToDictionary();
        var used = new Dictionary<long, Song>();
        foreach (var track in left)
        {
            var gone = removed.Remembered(track);
            // After a clock was set anew only a removal that is the one thing that happened since the last sync is surely the later word.
            var isLater = gone is not null && (_terms.Steady ? gone.At > track.At + Tolerance : gone.Changed && !track.Changed);
            if (isLater && !_terms.First && !keep && matches[gone!.Id] == 1 && KnewAll(gone, track))
            {
                own.Trash.Add(new(track.Id, track.Files, gone.At));
                continue;
            }

            if (gone is not null && used.TryGetValue(gone.Id, out var same))
            {
                songs[track.Id] = same;
                (atHost ? same.HostMore : same.GuestMore).Add(track);
                if (TimeOf(TimeOf(track), gone.At) is var next && next - track.At > Tolerance)
                    own.Times.Add(new(track.Id, next, IsNew: true));
                if (gone.Place == SyncPlace.Trash)
                    own.Pairs.Add(new(new(track.Id, 0), track.Uid, gone.Uid, Seen(track, gone), track.Whole));
                continue;
            }

            var known = gone is not null;
            gone ??= removed.InTrash(track).FirstOrDefault(t => !used.ContainsKey(t.Id));
            var at = TimeOf(TimeOf(track), gone?.At ?? 0);
            Song song;
            if (gone is { Place: SyncPlace.Trash, Available: true })
            {
                song = atHost ? Add(track, gone, known) : Add(gone, track, known);
                other.Restores.Add(new(gone.Id, at));
                var (here, there) = (new SyncRef(track.Id, gone.Id), new SyncRef(gone.Id, track.Id));
                (song.AtHost, song.AtGuest) = atHost ? (here, there) : (there, here);
            }
            else if (gone is { Place: SyncPlace.Trash } && track.Available)
            {
                // The one in the trash has lost its file: this one takes its place, and the track comes back with it.
                song = atHost ? Add(track, gone, known) : Add(gone, track, known);
                (song.HostGives, song.GuestGives) = (atHost, !atHost);
                other.Copies.Add(new(track, gone.Id, at));
                var (here, there) = (new SyncRef(track.Id, gone.Id), new SyncRef(gone.Id, track.Id));
                (song.AtHost, song.AtGuest) = atHost ? (here, there) : (there, here);
            }
            else if (track.Available)
            {
                song = atHost ? Add(track, null, known) : Add(null, track, known);
                other.Copies.Add(new(track, 0, at, gone?.Id ?? 0));
                var (here, there) = (new SyncRef(track.Id, 0), new SyncRef(0, track.Id));
                (song.AtHost, song.AtGuest) = atHost ? (here, there) : (there, here);
            }
            else
            {
                continue;
            }

            if (gone is not null)
                used[gone.Id] = song;
            Share(song, at, isNew: true);
        }
    }

    // A removal is about the files both sides knew. A track that has another one here stays with all of them, and then it was not removed.
    private static bool KnewAll(SyncTrack gone, SyncTrack track)
    {
        var known = gone.Files.ToHashSet(StringComparer.Ordinal);
        if (track.Same && track.There == gone.Uid)
            known.Add(track.Files[0]);
        // With one file its audio says as much, whatever tags it got since.
        return track.Files.Length > 0 && track.Files.All(known.Contains) || track.Files.Length == 1 && track.Sounds.Intersect(gone.Sounds).Any();
    }

    // The own file when the other side has it too, maybe with other tags. Two tracks of one name may be two recordings, and the file of a track may
    // have become another one since: the other side does not know that one.
    private static string? Seen(SyncTrack own, SyncTrack other) => own.Files.FirstOrDefault() is { } main
        && (own.Same && own.There == other.Uid || other.Files.Contains(main) || own.Files.Length == 1 && own.Sounds.Intersect(other.Sounds).Any()) ? main : null;

    private void Share(Song song, long at, bool isNew)
    {
        void Side(SidePlan side, SyncTrack? own, SyncTrack? other, List<SyncTrack> more, SyncRef track, bool gives)
        {
            if (own is not null)
            {
                side.Shared.Add(own.Id);
                if (own.Place == SyncPlace.Library && at - own.At > Tolerance)
                    side.Times.Add(new(own.Id, at, isNew));
            }

            side.Pairs.Add(new(track, own?.Uid, other?.Uid, own is null ? null : gives || other is null ? own.Files.FirstOrDefault() : Seen(own, other), song.IsWhole));
            foreach (var copy in more.Where(_ => other is not null))
                side.Pairs.Add(new(new(copy.Id, 0), copy.Uid, other!.Uid, Seen(copy, other), copy.Whole));
        }

        Side(Host, song.Host, song.Guest, song.HostMore, song.AtHost!.Value, song.HostGives);
        Side(Guest, song.Guest, song.Host, song.GuestMore, song.AtGuest!.Value, song.GuestGives);
    }

    // Which of two decisions stays, and its time. The one that stays is never the earlier one for a third device.
    private (bool Host, long At) Decide(long hostAt, bool hostChanged, long guestAt, bool guestChanged, bool tie)
    {
        var host = !_terms.Steady && hostChanged != guestChanged ? hostChanged : Math.Abs(hostAt - guestAt) <= Tolerance ? tie : hostAt > guestAt;
        return (host, TimeOf(host ? hostAt : guestAt, host ? guestAt : hostAt));
    }

    private static long TimeOf(long stays, long goes) => stays + Tolerance >= goes ? Math.Max(stays, goes) : goes + Step;

    // When a track that is here was wanted. With a clock that was set anew the note does not say how long after the last sync that was.
    private long TimeOf(SyncTrack track) => !_terms.Steady && track.Changed ? Math.Max(track.At, _terms.Now) : track.At;

    // The time of a decision both sides made alike, 0 when there is nothing to tell. After a clock was set anew what was the same at the last sync seems
    // to have two times; neither is news.
    private long Shared(long hostAt, bool hostChanged, long guestAt, bool guestChanged) =>
        _terms.Steady || hostChanged && guestChanged ? Math.Max(hostAt, guestAt) : hostChanged ? TimeOf(hostAt, guestAt) : guestChanged ? TimeOf(guestAt, hostAt) : 0;

    // Whether a side that has the same already takes over a later time.
    private static bool IsLater(long at, long own) => at - own > Tolerance;

    private void PlanFlags(Song song)
    {
        void Flag(SyncFlagKind kind, Func<SyncTrack, SyncFlag?> read)
        {
            var h = song.Host is null ? SyncFlag.None : read(song.Host) ?? SyncFlag.None;
            var g = song.Guest is null ? SyncFlag.None : read(song.Guest) ?? SyncFlag.None;
            var (host, at) = h.Value == g.Value ? (true, Shared(h.At, h.Changed, g.At, g.Changed))
                // Two libraries that meet for the first time, also after a restore, add up.
                : (_terms.First || !song.IsKnown) && h.Value * g.Value == 0 ? (h.Value != 0, h.Value != 0 ? TimeOf(h.At, g.At) : TimeOf(g.At, h.At))
                : Decide(h.At, h.Changed, g.At, g.Changed, tie: h.Value != 0);
            var value = (host ? h : g).Value;
            if (h.Value != value || IsLater(at, h.At))
                Host.Flags.Add(new(song.AtHost!.Value, kind, value, at));
            if (g.Value != value || IsLater(at, g.At))
                Guest.Flags.Add(new(song.AtGuest!.Value, kind, value, at));
        }

        Flag(SyncFlagKind.Like, t => t.Like);
        Flag(SyncFlagKind.Never, t => t.Never);
        Flag(SyncFlagKind.Thumb, t => t.Thumb);
    }

    private void PlanTags(Song song)
    {
        // The file of a copy brings its tags, but not when they were corrected, nor what stands in the library alone.
        if (song.Host is not { } h || song.Guest is not { } g)
        {
            var only = song.Host ?? song.Guest!;
            if (only.EditedAt > 0)
                (song.Host is null ? Host : Guest).CopiedTags.Add(new((song.Host is null ? song.AtHost : song.AtGuest)!.Value, only.Tags, only.EditedAt));
            return;
        }

        var (host, guest) = Corrected(h, g);
        void Side(SidePlan side, SyncTrack own, SyncRef track, (SyncTags Tags, long At) next, bool gives, bool takes)
        {
            // The file that comes has the words of the other side.
            if (takes && next.At > 0)
                side.CopiedTags.Add(new(track, next.Tags, next.At));
            else if (!takes && !gives && (next.Tags != own.Tags || IsLater(next.At, own.EditedAt)))
                side.Tags.Add(new(track, next.Tags, next.At));
        }

        Side(Host, h, song.AtHost!.Value, host, song.HostGives, song.GuestGives);
        Side(Guest, g, song.AtGuest!.Value, guest, song.GuestGives, song.HostGives);
    }

    private ((SyncTags Tags, long At) Host, (SyncTags Tags, long At) Guest) Corrected(SyncTrack h, SyncTrack g)
    {
        var (hostAt, guestAt) = (h.EditedAt, g.EditedAt);
        if (h.Tags == g.Tags)
        {
            var both = Shared(hostAt, h.EditChanged, guestAt, g.EditChanged);
            return ((h.Tags, both), (g.Tags, both));
        }

        // Different tags nobody touched are how the two files are. A correction whose time nobody knows neither replaces another one nor is
        // replaced: both sides keep theirs until the owner corrects anew, after a sync that knew it. And one correction whose words the two libraries
        // keep differently is no decision either.
        if (hostAt == guestAt || hostAt == 1 && guestAt != 0 && !IsNews(g, h) || guestAt == 1 && hostAt != 0 && !IsNews(h, g)
            || hostAt != 0 && guestAt != 0 && (_terms.Steady || h.EditChanged == g.EditChanged) && Math.Abs(hostAt - guestAt) <= Tolerance)
        {
            return ((h.Tags, hostAt), (g.Tags, guestAt));
        }

        bool IsNews(SyncTrack one, SyncTrack other) => !_terms.First && one.EditChanged && !other.EditChanged;

        var (host, at) = hostAt == 0 || guestAt == 0 ? (hostAt != 0, Math.Max(hostAt, guestAt)) : Decide(hostAt, h.EditChanged, guestAt, g.EditChanged, tie: true);
        var tags = (host ? h : g).Tags;
        return ((tags, at), (tags, at));
    }

    private void PlanMarks(List<SyncMark> hosts, List<SyncMark> guests)
    {
        static string Name(SyncMark mark) => $"{mark.Type}\n{mark.Kind}\n{NameNormalizer.Normalize(mark.Name)}\n{NameNormalizer.Normalize(mark.Artist)}";
        static string? Id(SyncMark mark) => mark.Mbid is null ? null : $"{mark.Type}\n{mark.Kind}\n{mark.Mbid}";
        // A mark that stands goes before a removed one of the same name.
        static IEnumerable<SyncMark> Order(List<SyncMark> marks) =>
            marks.OrderByDescending(m => m.On).ThenByDescending(m => m.At).ThenBy(m => m.Name, StringComparer.Ordinal).ThenBy(m => m.Mbid, StringComparer.Ordinal);
        var left = Order(guests).ToList();
        var byName = left.ToLookup(Name, StringComparer.Ordinal);
        var byId = left.Where(m => m.Mbid is not null).ToLookup(m => Id(m)!, StringComparer.Ordinal);
        var taken = new HashSet<SyncMark>(ReferenceEqualityComparer.Instance);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in Order(hosts).Where(h => seen.Add(Name(h))))
        {
            var same = (h.Mbid is null ? [] : byId[Id(h)!]).Concat(byName[Name(h)].Where(g => SameId(h.Mbid, g.Mbid))).ToList();
            taken.UnionWith(same);
            Mark(h, same.FirstOrDefault());
        }

        foreach (var g in left.Where(g => !taken.Contains(g) && seen.Add(Name(g))))
            Mark(null, g);

        void Mark(SyncMark? h, SyncMark? g)
        {
            var (hostOn, guestOn, hostAt, guestAt) = (h?.On ?? false, g?.On ?? false, h?.At ?? 0, g?.At ?? 0);
            // A removed mark the other side never had is nothing to it.
            if (!hostOn && !guestOn && (h is null || g is null))
                return;
            var (host, at) = hostOn == guestOn ? (true, Shared(hostAt, h?.Changed ?? false, guestAt, g?.Changed ?? false))
                : _terms.First ? (hostOn, hostOn ? TimeOf(hostAt, guestAt) : TimeOf(guestAt, hostAt))
                : Decide(hostAt, h?.Changed ?? false, guestAt, g?.Changed ?? false, tie: hostOn);
            var on = host ? hostOn : guestOn;
            if (hostOn != on || IsLater(at, hostAt))
                Host.Marks.Add((h ?? g!) with { On = on, At = at });
            if (guestOn != on || IsLater(at, guestAt))
                Guest.Marks.Add((g ?? h!) with { On = on, At = at });
        }
    }

    private void PlanPlaylists(List<SyncPlaylist> hosts, List<SyncPlaylist> guests)
    {
        var pairs = new Dictionary<SyncPlaylist, SyncPlaylist>(ReferenceEqualityComparer.Instance);
        // A playlist that is there goes before a removed one.
        var (hostLeft, guestLeft) = (hosts.OrderBy(p => p.Gone).ToList(), guests.OrderBy(p => p.Gone).ToList());
        void Pair(Func<SyncPlaylist, string?> host, Func<SyncPlaylist, string?> guest)
        {
            var byKey = guestLeft.Where(g => guest(g) is not null && !pairs.ContainsKey(g)).ToLookup(g => guest(g)!, StringComparer.Ordinal);
            foreach (var h in hostLeft.Where(h => host(h) is not null && !pairs.ContainsKey(h)))
            {
                if (byKey[host(h)!].FirstOrDefault(g => !pairs.ContainsKey(g)) is { } same)
                    (pairs[h], pairs[same]) = (same, h);
            }
        }

        Pair(h => h.There is { } there ? Join(h.Uid, there) : null, g => g.There is { } there ? Join(there, g.Uid) : null);
        Pair(h => h.There, g => g.Uid);
        Pair(h => h.Uid, g => g.There);
        Pair(h => h.Uid, g => g.Uid);
        foreach (var h in hostLeft)
        {
            if (!pairs.TryGetValue(h, out var g))
            {
                // Two playlists of one name that never met are one playlist that was made on both devices.
                var name = NameNormalizer.Normalize(h.Name);
                if (h.Gone)
                    continue;
                if (guestLeft.Find(p => !p.Gone && !pairs.ContainsKey(p) && NameNormalizer.Normalize(p.Name) == name) is { } twin)
                {
                    (pairs[h], pairs[twin]) = (twin, h);
                    Merge(h, twin, union: true);
                }
                else
                {
                    Alone(h, null, atHost: true);
                }
            }
            else if (!h.Gone && !g.Gone)
            {
                Merge(h, g, union: _terms.First);
            }
            else if (!h.Gone)
            {
                Alone(h, g, atHost: true);
            }
            else if (!g.Gone)
            {
                Alone(g, h, atHost: false);
            }
        }

        foreach (var g in guestLeft.Where(g => !g.Gone && !pairs.ContainsKey(g)))
            Alone(g, null, atHost: false);
    }

    private void Alone(SyncPlaylist playlist, SyncPlaylist? gone, bool atHost)
    {
        var (own, other, songs, keep) = atHost ? (Host, Guest, _hostSongs, _terms.HostKeeps) : (Guest, Host, _guestSongs, _terms.GuestKeeps);
        var isLater = gone is not null && (_terms.Steady ? gone.At > playlist.At + Tolerance : gone.Changed && !playlist.Changed);
        if (isLater && !_terms.First && !keep)
        {
            own.Removals.Add(new(playlist.Uid, gone!.At));
            return;
        }

        var at = TimeOf(playlist.At, gone?.At ?? 0);
        var tracks = Songs(playlist, songs, atHost);
        other.Playlists.Add(new(null, playlist.Uid, playlist.Name, playlist.Description, [.. tracks.Select(song => (atHost ? song.AtGuest : song.AtHost)!.Value)], at));
        if (at - playlist.At > Tolerance)
            own.Playlists.Add(new(playlist.Uid, gone!.Uid, playlist.Name, playlist.Description, [.. tracks.Select(song => (atHost ? song.AtHost : song.AtGuest)!.Value)], at, IsNew: true));
    }

    private static List<Song> Songs(SyncPlaylist playlist, Dictionary<long, Song> songs, bool atHost) =>
        [.. playlist.Tracks.Select(id => songs.GetValueOrDefault(id) is { IsShared: true } song && (atHost ? song.Host : song.Guest)?.Id == id ? song : null).OfType<Song>()];

    private void Merge(SyncPlaylist h, SyncPlaylist g, bool union)
    {
        Host.PlaylistPairs.Add((h.Uid, g.Uid));
        Guest.PlaylistPairs.Add((g.Uid, h.Uid));
        var (hostSongs, guestSongs) = (Songs(h, _hostSongs, atHost: true), Songs(g, _guestSongs, atHost: false));
        var (host, at) = Decide(h.At, h.Changed, g.At, g.Changed, tie: true);
        // Two different lists of one time: no later word of the owner says which, so nothing is lost of either.
        union |= Math.Abs(h.At - g.At) <= Tolerance && (_terms.Steady || h.Changed == g.Changed);
        var (best, rest) = host ? (hostSongs, guestSongs) : (guestSongs, hostSongs);
        var songs = With(best, rest, union);
        var (name, description) = host ? (h.Name, h.Description) : (g.Name, g.Description);
        if (union)
            description ??= h.Description ?? g.Description;
        bool Same(SyncPlaylist p, List<Song> has) => p.Name == name && p.Description == description && has.SequenceEqual(songs);
        // A list that is neither of the two is later than both.
        if (!Same(h, hostSongs) && !Same(g, guestSongs))
            at = Math.Max(h.At, g.At) + Step;
        else if (Same(h, hostSongs) && Same(g, guestSongs))
            at = Shared(h.At, h.Changed, g.At, g.Changed);
        if (!Same(h, hostSongs) || IsLater(at, h.At))
            Host.Playlists.Add(new(h.Uid, g.Uid, name, description, [.. songs.Select(song => song.AtHost!.Value)], at));
        if (!Same(g, guestSongs) || IsLater(at, g.At))
            Guest.Playlists.Add(new(g.Uid, h.Uid, name, description, [.. songs.Select(song => song.AtGuest!.Value)], at));
    }

    // The list that stays, and what it could not know of the other one: tracks that reach its device only now. They stand after what they followed.
    private static List<Song> With(List<Song> best, List<Song> rest, bool union)
    {
        var (has, added) = (best.ToHashSet(), new HashSet<Song>());
        List<Song> head = [];
        var after = new Dictionary<Song, List<Song>>();
        var place = head;
        foreach (var song in rest)
        {
            if (has.Contains(song))
                place = after.TryGetValue(song, out var list) ? list : after[song] = [];
            else if ((union || !song.IsWhole) && added.Add(song))
                place.Add(song);
        }

        var songs = head;
        foreach (var song in best)
        {
            songs.Add(song);
            if (after.Remove(song, out var list))
                songs.AddRange(list);
        }

        return songs;
    }
}
