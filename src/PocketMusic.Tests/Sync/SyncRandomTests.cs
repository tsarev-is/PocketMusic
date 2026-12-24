using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Sync;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Sync;

/// <summary>
/// Three devices whose owner does whatever comes to mind, syncs them in any order, tears the connection and restores old backups. A model of what
/// the owner decided last says what has to be where after each sync.
/// </summary>
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class SyncRandomTests
{
    private const long Minute = 60_000;

    // A decision with the time it was made at; after a torn sync only bounds of that time are known.
    private sealed record Word(object? Value, long From, long To)
    {
        // The device it was said on, when its owner said it there.
        public Device? By { get; init; }

        public static Word At(object? value, long at) => new(value, at, at);

        public static Word Unsure(object? value) => new(value, 0, long.MaxValue);
    }

    // What a device has of a song.
    private sealed class State
    {
        public required Word Here { get; set; }

        public required Word Title { get; set; }

        public Word Like { get; set; } = Word.At(false, 0);

        public Word Thumb { get; set; } = Word.At(0, 0);

        public bool IsHidden { get; set; }

        public State Copy() => (State)MemberwiseClone();
    }

    private sealed record Songs(string Name, string Order)
    {
        public int[] List => [.. Order.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse)];

        public static Songs Of(string name, IEnumerable<int> songs) => new(name, string.Join(' ', songs));
    }

    private sealed record Seen(long Track, string State, string Title, bool Like, int Thumb, bool IsHidden, string Path);

    private sealed class Device(SyncSide side, long skew)
    {
        public SyncSide Side => side;

        public long Skew { get; set; } = skew;

        public int Syncs { get; set; }

        public Dictionary<int, State> Songs { get; set; } = [];

        // By the uid; a deleted one has no value.
        public Dictionary<string, Word> Lists { get; set; } = [];

        // Which song a track is, also after its file was lost.
        public Dictionary<string, int> Known { get; } = [];

        public (Dictionary<int, State> Songs, Dictionary<string, Word> Lists)? Backup { get; set; }

        // Every recording of a song this device ever had a file of.
        public HashSet<int> Held { get; } = [];
    }

    private Random _random = null!;
    private Device[] _devices = [];
    private long _now;
    private Device? _acting;
    private int _songs;
    private int _lists;
    private int _versions;
    private bool _jumps;

    // With another recording in the place of a file, or beside it, a restored library has two songs, and that is right: a story has one or the other.
    private bool _restores;

    private readonly Dictionary<int, string> _albums = [];

    // Two tracks with one audio on a device. The other one may take them for one, so only what must never happen is watched.
    private readonly HashSet<int> _doubles = [];
    private readonly List<string> _story = [];

    // The titles whose corrections nobody can put into an order: each device keeps its own.
    private readonly HashSet<int> _unsure = [];

    // What two devices had in common after their last whole sync.
    private readonly Dictionary<(Device, Device, object), (Word Word, int Host, int Guest)> _common = [];

    // Songs whose file was replaced: a removal by a device that never saw the new file may be refused.
    private readonly HashSet<int> _replaced = [];

    // Songs whose file has other tags than at first.
    private readonly HashSet<int> _retitled = [];

    // Songs a sync brought to a device on which the app died: the library has them, but does not know yet from whom and how old they are.
    private readonly HashSet<int> _found = [];

    [TearDown]
    public async Task TearDown()
    {
        if (TestContext.CurrentContext.Result.Outcome.Status == NUnit.Framework.Interfaces.TestStatus.Failed)
            TestContext.Out.WriteLine("The story:\n" + string.Join('\n', _story));
        foreach (var device in _devices)
            await device.Side.DisposeAsync();
    }

    [Test]
    public async Task WhateverTheOwnerDoes_NothingIsLost_AndTheLastWordStays([Values(4, 27, 44, 86, 105)] int seed, [Values] bool jumps)
    {
        _random = new(seed * 2 + (jumps ? 1 : 0));
        _jumps = jumps;
        _restores = _random.Next(2) == 0;
        _devices = [.. await Task.WhenAll(new[] { "Computer", "Phone", "Laptop" }.Select(SyncSide.CreateAsync)).ContinueWith(made =>
            made.Result.Select(side => new Device(side, _random.Next(-90, 90) * Minute)), TaskScheduler.Default)];
        foreach (var device in _devices)
        {
            for (var i = 0; i < 4; i++)
                await AddAsync(device);
        }

        var watch = Stopwatch.StartNew();
        for (var step = 0; step < 45; step++)
        {
            if (_random.Next(4) == 0)
                await SyncAsync(torn: _random.Next(4) == 0);
            else
                await ActAsync(_devices[_random.Next(3)]);
        }

        // Rounds until everybody has heard of everything; then nothing moves any more.
        for (var round = 0; round < 3; round++)
        {
            foreach (var (host, guest) in new[] { (0, 1), (0, 2), (1, 2) })
                await SyncAsync(_devices[host], _devices[guest], torn: false);
        }

        foreach (var (host, guest) in new[] { (0, 1), (0, 2), (1, 2), (0, 1) })
        {
            var (here, there) = await SyncAsync(_devices[host], _devices[guest], torn: false);
            Assert.That((here!.Added, here.Changed, here.Trashed, there!.Added, there.Changed, there.Trashed), Is.EqualTo((0, 0, 0, 0, 0, 0)), Story("a sync too many changed something"));
        }

        TestContext.Out.WriteLine($"{watch.Elapsed.TotalSeconds:0.0} s, {_songs} songs");
    }

    private string Story(string what) => what + "\n" + string.Join('\n', _story.TakeLast(12));

    private T Any<T>(IReadOnlyList<T> from) => from[_random.Next(from.Count)];

    // The owner does something on a device. The notes of the library are moved into the time of the model and the clock of the device.
    private Word Say(object? value) => Word.At(value, _now) with { By = _acting };

    private async Task DoAsync(Device device, string what, Func<Task> act, bool isRestore = false)
    {
        _now += _random.Next(1, 10) * Minute;
        _acting = device;
        SetTime(device);
        _story.Add($"{_now / Minute,4} {device.Side.Name}: {what}");
        static Dictionary<(string, string), long> Times(SqliteConnection c) =>
            c.Query("SELECT kind, key, at FROM sync_change", r => (Key: (r.GetString(0), r.GetString(1)), At: r.GetInt64(2))).ToDictionary(row => row.Key, row => row.At);
        var before = device.Side.Library.Read(Times);
        var top = device.Side.Library.Count("SELECT coalesce(max(seq), 0) FROM sync_change");
        await act();
        if (isRestore)
            return;
        await device.Side.Library.Writer.ExecuteAsync(c =>
        {
            foreach (var key in c.Query("SELECT kind, key FROM sync_change WHERE seq > @top AND origin IS NULL", r => (r.GetString(0), r.GetString(1)), ("@top", top)))
            {
                var at = Start + _now + device.Skew;
                if (before.TryGetValue(key, out var former))
                    at = Math.Max(at, former + 2000);
                c.Execute("UPDATE sync_change SET at = @at WHERE kind = @k AND key = @key", ("@at", at), ("@k", key.Item1), ("@key", key.Item2));
            }
        });
        _now += 1;
    }

    private static readonly long Start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private void SetTime(Device device) =>
        device.Side.Time.Shift = TimeSpan.FromMilliseconds(Start + _now + device.Skew - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private void Put(Device device, int song, string title, int version, string? folder = null)
    {
        Assert.That(song, Is.LessThan(256));
        device.Side.Put(title, song | version << 8, album: _albums[song], folder: folder ?? $"folder {song}", seconds: 1 + song * 4);
    }

    private Task AddDoubleAsync(Device device)
    {
        var song = ++_songs;
        _doubles.Add(song);
        return DoAsync(device, $"add {song} twice", async () =>
        {
            foreach (var album in new[] { "first", "second" })
                device.Side.Put($"Double {song} {album}", song, album: album, folder: $"folder {song} {album}", seconds: 1 + song * 4);
            await device.Side.Library.ScanAsync();
        });
    }

    private Task AddAsync(Device device)
    {
        var song = ++_songs;
        // Now and then another song of the same name, which only its length tells apart.
        var twin = _random.Next(5) == 0 ? _devices.SelectMany(d => d.Songs).Where(s => s.Value.Here.Value is true).Select(s => (string)s.Value.Title.Value!).ToList() : [];
        var title = twin.Count > 0 ? Any(twin) : $"Song {song}";
// Beside one of the same album on this very device the app would take it for another copy of that one, and so would the scan after a restore.
        _albums[song] = twin.Count > 0 && !_restores && !device.Songs.Values.Any(s => Equals(s.Title.Value, title))
            ? _albums[_devices.SelectMany(d => d.Songs).First(s => Equals(s.Value.Title.Value, title)).Key] : $"Album {song}";
        return DoAsync(device, $"add {song} «{title}»", async () =>
        {
            Put(device, song, title, 0);
            await device.Side.Library.ScanAsync();
            device.Songs[song] = new() { Here = Say(true), Title = Word.At(title, 0) };
        });
    }

    private async Task ActAsync(Device device)
    {
        var side = device.Side;
        var seen = Look(device);
        var here = seen.Where(s => s.Value.State == "active" && !s.Value.IsHidden).Select(s => s.Key).Order().ToList();
        var trash = seen.Where(s => s.Value.State == "trashed").Select(s => s.Key).Order().ToList();
        var lists = device.Lists.Where(l => l.Value.Value is not null).Select(l => l.Key).Order().ToList();
        long Id(string uid) => side.Library.Count($"SELECT id FROM playlist WHERE uid = '{uid}'");
        if (here.Count < 3)
        {
            await AddAsync(device);
            return;
        }

        var song = Any(here);
        var state = device.Songs[song];
        var track = seen[song].Track;
        var act = _random.Next(_jumps ? 28 : 27);
        switch (_jumps ? act : act < 21 ? act : act + 1)
        {
            case 0 or 1:
                await AddAsync(device);
                break;
            case 2 or 3 or 4 when File.Exists(seen[song].Path):
                var title = $"Song {song} at {_now / Minute}";
                await DoAsync(device, $"retitle {song} to «{title}»", async () =>
                {
                    var form = (await side.Tags.ReadAsync(track))!;
                    var result = await side.Tags.SaveTrackAsync(track, form.Tags with { Title = title }, form.Tags);
                    Assert.That((result.Changed, result.Failed), Is.EqualTo((1, 0)));
                    state.Title = Say(title);
                    _retitled.Add(song);
                });
                break;
            case 5 or 6 or 7:
                await DoAsync(device, $"trash {song}", async () =>
                {
                    await side.Library.Commands.TrashTracksAsync([track]);
                    state.Here = Say(false);
                });
                break;
            case 8 when trash.Count > 0:
                song = Any(trash);
                await DoAsync(device, $"restore {song}", async () =>
                {
                    await side.Library.Commands.RestoreTracksAsync([seen[song].Track]);
                    device.Songs[song].Here = Say(true);
                });
                break;
            case 9 when trash.Count > 0:
                await DoAsync(device, "empty the trash: " + string.Join(' ', trash), async () =>
                {
                    await side.Library.Commands.EmptyTrashAsync();
                    foreach (var gone in trash)
                        device.Songs[gone] = Of(device.Songs[gone].Here);
                    // The entries of the lists go with the tracks.
                    foreach (var (uid, word) in device.Lists.ToList())
                    {
                        if (word.Value is Songs all && all.List.Intersect(trash).Any())
                            device.Lists[uid] = word with { Value = Songs.Of(all.Name, all.List.Except(trash)), To = Math.Max(word.To, _now) };
                    }
                });
                break;
            case 10 or 11:
                var like = state.Like.Value is not true;
                await DoAsync(device, (like ? "like " : "unlike ") + song, async () =>
                {
                    await (like ? side.Favorites.AddAsync(track, "test") : side.Favorites.RemoveAsync(track));
                    state.Like = Say(like);
                });
                break;
            case 12:
                await DoAsync(device, $"less like {song}", async () =>
                {
                    await side.Reactions.ToggleAsync(track, TasteReaction.LessLike, "test");
                    state.Thumb = Say(Look(device)[song].Thumb);
                });
                break;
            case 13 or 14:
                var name = $"List {++_lists}";
                var songs = here.OrderBy(_ => _random.Next()).Take(4).ToList();
                await DoAsync(device, $"playlist {name}: {string.Join(' ', songs)}", async () =>
                {
                    var id = await side.Playlists.CreateAsync(name, [.. songs.Select(s => seen[s].Track)]);
                    device.Lists[side.Lines($"SELECT uid FROM playlist WHERE id = {id}")[0]] = Say(Songs.Of(name, songs));
                });
                break;
            case 15 when lists.Count > 0:
                var list = Any(lists);
                await DoAsync(device, $"edit {device.Lists[list].Value}: add {song}, move it first", async () =>
                {
                    var before = ListsOf(device).GetValueOrDefault(list);
                    await side.Playlists.AddAsync(Id(list), [track]);
                    await side.Playlists.MoveAsync(Id(list), track, 0);
                    // Nothing was done when it stood there already.
                    if (ListsOf(device)[list] is var now && now != before)
                        device.Lists[list] = Say(now);
                });
                break;
            case 16 when lists.Count > 0:
                list = Any(lists);
                await DoAsync(device, $"delete {device.Lists[list].Value}", async () =>
                {
                    await side.Playlists.DeleteAsync(Id(list), side.Library.Root);
                    device.Lists[list] = Say(null);
                });
                break;
            case 17 when File.Exists(seen[song].Path) && here.Count > 4:
                var isLost = _restores || _random.Next(2) == 0;
                await DoAsync(device, (isLost ? "lose the file of " : "replace the file of ") + song, async () =>
                {
                    if (isLost)
                    {
                        File.Delete(seen[song].Path);
                    }
                    else
                    {
                        Put(device, song, seen[song].Title, ++_versions, "replaced");
                        File.Move(side.Library.Lib("replaced", seen[song].Title + ".mp3"), seen[song].Path, overwrite: true);
                        _replaced.Add(song);
                    }

                    await side.Library.ScanAsync();
                });
                break;
            case 18 when _restores:
                if (device.Backup is null || _random.Next(3) == 0)
                {
                    await DoAsync(device, "back up", async () =>
                    {
                        await side.Backup.Service.RunNowAsync();
                        side.Library.Time.Advance(TimeSpan.FromMinutes(1));
                        device.Backup = (device.Songs.ToDictionary(s => s.Key, s => s.Value.Copy()), new(device.Lists));
                    });
                }
                else
                {
                    await RestoreAsync(device);
                }

                break;
            case 19:
                await DoAsync(device, $"hide {song}", async () =>
                {
                    await side.Library.Commands.HideTracksAsync([track]);
                    state.IsHidden = true;
                });
                break;
            case 20 when device.Songs.Any(s => s.Value.IsHidden):
                song = Any(device.Songs.Where(s => s.Value.IsHidden).Select(s => s.Key).Order().ToList());
                await DoAsync(device, $"show {song}", async () =>
                {
                    await side.Library.Commands.UnhideTracksAsync([seen[song].Track]);
                    (device.Songs[song].IsHidden, device.Songs[song].Here) = (false, Say(true));
                });
                break;
            case 21:
                await DoAsync(device, "set the clock anew", () =>
                {
                    device.Skew += _random.Next(-300, 300) * Minute;
                    return Task.CompletedTask;
                });
                break;
            case 22 when File.Exists(seen[song].Path):
                await DoAsync(device, $"another cover for the album of {song}", async () =>
                {
                    var form = (await side.Tags.ReadAsync(track))!.Tags;
                    var cover = OwnerTagEditor.PrepareCover(File.ReadAllBytes(AudioFiles.Fixture("cover-blue.png")))!;
                    Assert.That((await side.Tags.SaveAlbumAsync(side.Library.Count($"SELECT release_id FROM track WHERE id = {track}"), form, form, cover)).Changed, Is.Positive);
                    _retitled.UnionWith(_albums.Where(a => a.Value == _albums[song]).Select(a => a.Key));
                });
                break;
            case 23 when lists.Count > 0:
                list = Any(lists);
                await DoAsync(device, $"another cover for {device.Lists[list].Value}", () =>
                    side.Playlists.EditAsync(Id(list), ((Songs)device.Lists[list].Value!).Name, null, Path.Combine(side.Library.Root, $"cover {_now}.jpg")));
                break;
            case 24 when !_restores && File.Exists(seen[song].Path):
                await DoAsync(device, $"a better copy of {song}", async () =>
                {
                    Put(device, song, seen[song].Title, ++_versions, "better");
                    var better = Path.Combine(side.Safety.Directories.StagingDirectory, $"better {_versions}.mp3");
                    Directory.CreateDirectory(Path.GetDirectoryName(better)!);
                    File.Move(side.Library.Lib("better", seen[song].Title + ".mp3"), better);
                    var swaps = side.Safety.Swaps();
                    Assert.That((await swaps.ReplaceAsync(new(FileSwapKind.Manual, [new(track, (await swaps.GetVersionAsync(track))!, better)]))).Switched, Is.True);
                    await swaps.ReconcileAsync();
                    _replaced.Add(song);
                });
                break;
            // Beside another song of the same names nobody could say whose copy it is.
            case 25 when !_restores && File.Exists(seen[song].Path) && !device.Songs.Any(s => s.Key != song && _albums[s.Key] == _albums[song]):
                await DoAsync(device, $"a second copy of {song}", async () =>
                {
                    Put(device, song, seen[song].Title, ++_versions, $"copy {_versions}");
                    await side.Library.ScanAsync();
                    _replaced.Add(song);
                });
                break;
            case 26 or 27:
                var doubles = side.Library.Read(c => c.Query("SELECT id FROM track WHERE state = 'active' AND title_norm LIKE 'double%' ORDER BY id", r => r.GetInt64(0)));
                if (doubles.Count == 0)
                {
                    await AddDoubleAsync(device);
                }
                else
                {
                    var one = Any(doubles);
                    await DoAsync(device, $"trash the double {one}", () => side.Library.Commands.TrashTracksAsync([one]));
                }

                break;
        }
    }

    private async Task RestoreAsync(Device device)
    {
        var side = device.Side;
        await DoAsync(device, "restore the backup", async () =>
        {
            await side.RestoreAsync();
            await side.Safety.Reconciler.ReconcileAsync(CancellationToken.None);
            await side.Library.ScanAsync();
            // A file whose tags were changed after the backup is a new track beside the old one, which has no file: the owner removes that one.
            var known = side.Library.Read(c => c.Query(Rows, r => (Id: r.GetInt64(0), Uid: r.GetString(1), Path: r.GetStringOrNull(7) ?? ""))).Select(row =>
                (row.Id, IsThere: File.Exists(row.Path), Song: File.Exists(row.Path) ? SongOf(row.Path) : device.Known[row.Uid])).ToLookup(row => row.Song);
            foreach (var row in known.Where(rows => rows.Count() > 1).SelectMany(rows => rows).Where(row => !row.IsThere))
            {
                await side.Library.Commands.RemoveMissingAsync(row.Id);
                await side.Library.Commands.PurgeNowAsync([row.Id]);
            }
        }, isRestore: true);
        foreach (var key in _common.Keys.Where(key => key.Item1 == device || key.Item2 == device).ToList())
            _common.Remove(key);
        var (songs, lists) = device.Backup!.Value;
        device.Songs = songs.ToDictionary(s => s.Key, s => s.Value.Copy());
        device.Lists = new(lists.Where(l => l.Value.Value is not null));
        // The entries of the removed tracks are gone too.
        foreach (var (uid, list) in ListsOf(device))
        {
            if (device.Lists.TryGetValue(uid, out var word) && !Equals(word.Value, list))
                device.Lists[uid] = word with { Value = list, To = Math.Max(word.To, _now) };
        }

        foreach (var (song, seen) in Look(device))
        {
            // What the files on the disk know better than the backup has no time.
            if (!device.Songs.TryGetValue(song, out var state))
            {
                device.Songs[song] = state = new() { Here = Word.Unsure(true), Title = Word.Unsure(seen.Title), Like = Word.Unsure(false), Thumb = Word.Unsure(0) };
                _unsure.Add(song);
            }

            if (!Equals(state.Here.Value, seen.State == "active"))
                state.Here = Word.Unsure(seen.State == "active");
            state.IsHidden = seen.IsHidden;
            // A plain backup does not hold the thumbs.
            if (!Equals(state.Thumb.Value, seen.Thumb))
                state.Thumb = Word.Unsure(seen.Thumb);
            if (!Equals(state.Title.Value, seen.Title))
            {
                state.Title = Word.Unsure(seen.Title);
                _unsure.Add(song);
            }
        }

        foreach (var gone in device.Songs.Keys.Except(Look(device).Keys).ToList())
            device.Songs.Remove(gone);
    }

    private Task<(SyncResult? Host, SyncResult? Guest)> SyncAsync(bool torn)
    {
        var (host, guest) = Any([(0, 1), (0, 2), (1, 2)]);
        return SyncAsync(_devices[host], _devices[guest], torn);
    }

    private async Task<(SyncResult? Host, SyncResult? Guest)> SyncAsync(Device host, Device guest, bool torn)
    {
        _now += Minute;
        SetTime(host);
        SetTime(guest);
        var isFirst = !Finished(host, guest).Intersect(Finished(guest, host)).Any();
        var pair = SyncPair.Of(host.Side, guest.Side);
        var isKept = _random.Next(8) == 0;
        host.Side.Decision = guest.Side.Decision = isKept ? SyncDecision.Keep : SyncDecision.Remove;
        var dying = torn && _random.Next(2) == 0 ? Any([host, guest]) : null;
        torn &= dying is null;
        if (dying is not null)
            dying.Side.Dies = true;
        var (hostFiles, guestFiles) = (FilesOf(host), FilesOf(guest));
        host.Side.Wrap = guest.Side.Wrap = null;
        var lost = new[] { host, guest }.SelectMany(device => Look(device).Where(s => !File.Exists(s.Value.Path)).Select(s => s.Key)).ToHashSet();
        var bytes = _random.Next(3_000, 200_000);
        if (torn)
            Any([host, guest]).Side.Wrap = stream => new TornStream(stream, bytes);
        var (here, there) = await pair.SyncAsync();
        // The code on the screen was too old after the jump of the clock; there is a new one now.
        if (there.Failure == SyncFailure.CodeRefused)
            (here, there) = await pair.SyncAsync();
        var isWhole = here.Phase == SyncPhase.Done && there.Phase == SyncPhase.Done;
        // Nothing leaves a device unasked.
        Assert.That((Asked(host) || here.Result is not { Trashed: > 0 }, Asked(guest) || there.Result is not { Trashed: > 0 }), Is.EqualTo((true, true)), Story("a removal nobody was asked about"));
        _story.Add($"{_now / Minute,4} sync {host.Side.Name} {guest.Side.Name}{(isFirst ? ", first" : "")}{(torn ? $", torn after {bytes}" : "")}: "
            + $"{here.Phase} {here.Failure}, {there.Phase} {there.Failure} (+{here.Result?.Added} ~{here.Result?.Changed} -{here.Result?.Trashed}, "
            + $"+{there.Result?.Added} ~{there.Result?.Changed} -{there.Result?.Trashed})");
        if (dying is not null)
        {
            dying.Side.Dies = false;
            if (!isWhole)
            {
                var known = dying.Songs.Keys.ToHashSet();
                await DoAsync(dying, "start anew", () => dying.Side.Safety.Reconciler.ReconcileAsync(CancellationToken.None));
                _found.UnionWith(Look(dying).Keys.Where(song => !known.Contains(song)));
            }
        }
        else if (!torn)
        {
            Assert.That(isWhole, Story("the sync failed") + "\n" + string.Join('\n', host.Side.Library.Log.Entries.TakeLast(5).Concat(guest.Side.Library.Log.Entries.TakeLast(5))));
            Assert.That((here.Result!.Failed, there.Result!.Failed), Is.EqualTo((0, 0)), Story("something did not go over"));
        }

        CheckFiles(host, hostFiles, guest);
        CheckFiles(guest, guestFiles, host);
        Check(host, guest, isFirst, isFirst || isKept, isWhole, lost);
        host.Syncs++;
        guest.Syncs++;
        return (here.Result, there.Result);
    }

    private static bool Asked(Device device)
    {
        lock (device.Side.Seen)
            return device.Side.Seen.Exists(s => s.Phase == SyncPhase.Question);
    }

    private sealed record Copies(bool IsActive, HashSet<int> Versions);

    // The files of every track and which recordings they are.
    private static Dictionary<string, Copies> FilesOf(Device device)
    {
        var files = device.Side.Library.Read(c => c.Query(
            "SELECT t.uid, t.state, f.path FROM track t LEFT JOIN track_file tf ON tf.track_id = t.id LEFT JOIN file f ON f.id = tf.file_id",
            r => (Uid: r.GetString(0), State: r.GetString(1), Path: r.GetStringOrNull(2)))).GroupBy(row => row.Uid)
            .ToDictionary(rows => rows.Key, rows => new Copies(rows.First().State == "active", [.. rows.Where(row => File.Exists(row.Path)).Select(row => VersionOf(row.Path!))]));
        foreach (var (uid, copies) in files)
        {
            device.Held.UnionWith(copies.Versions);
            if (copies.Versions.Count > 0)
                device.Known[uid] = copies.Versions.First() & 255;
        }

        return files;
    }

    // What a sync moved to the trash was known, with every file of it, to the device that had removed it, and one removal there is one here.
    private void CheckFiles(Device device, Dictionary<string, Copies> before, Device other)
    {
        var after = FilesOf(device);
        var gone = before.Where(row => row.Value.IsActive && after.GetValueOrDefault(row.Key) is { IsActive: false }).ToList();
        foreach (var (uid, copies) in gone)
            Assert.That(copies.Versions.Except(other.Held), Is.Empty, Story($"a file of song {device.Known[uid]} at {device.Side.Name} went that {other.Side.Name} never had"));
        var there = FilesOf(other);
        foreach (var song in gone.Select(row => device.Known[row.Key]).Where(_doubles.Contains).Distinct())
        {
            Assert.That(gone.Count(row => device.Known[row.Key] == song), Is.LessThanOrEqualTo(there.Count(row => !row.Value.IsActive && other.Known.GetValueOrDefault(row.Key) == song)),
                Story($"more tracks of the double {song} went at {device.Side.Name} than were removed at {other.Side.Name}"));
        }
    }

    private static string[] Finished(Device device, Device other) => device.Side.Lines(
        $"SELECT last_id FROM sync_peer WHERE id = '{IdOf(other)}' AND last_id IS NOT NULL UNION ALL SELECT before_id FROM sync_peer WHERE id = '{IdOf(other)}' AND before_id IS NOT NULL");

    private static string IdOf(Device device) => device.Side.Device.Id;

    // Compares both devices with what the last words of the owner make of them, and takes over what a torn sync did of it.
    private void Check(Device host, Device guest, bool isFirst, bool isKept, bool isWhole, HashSet<int> lost)
    {
        var (atHost, atGuest) = (Look(host), Look(guest));
        foreach (var song in host.Songs.Keys.Union(guest.Songs.Keys).Order().ToList())
        {
            var (h, g) = (host.Songs.GetValueOrDefault(song), guest.Songs.GetValueOrDefault(song));
            var (hs, gs) = (atHost.GetValueOrDefault(song), atGuest.GetValueOrDefault(song));
            if (h is { IsHidden: true } || g is { IsHidden: true })
            {
                Assert.That((hs?.State == "active", gs?.State == "active"), Is.EqualTo((h?.Here.Value is true, g?.Here.Value is true)), Story($"hidden song {song} was touched"));
                continue;
            }

            if (h?.Here.Value is not true && g?.Here.Value is not true)
            {
                Assert.That((hs?.State == "active", gs?.State == "active"), Is.EqualTo((false, false)), Story($"song {song} came from nowhere"));
                // Of two removals the later one holds on both.
                if (isWhole && h is not null && g is not null)
                    h.Here = g.Here = new(false, Math.Max(h.Here.From, g.Here.From), Math.Max(h.Here.To, g.Here.To));
                continue;
            }

            // Whether it stays: one that never was on a device is no removal there, and a first sync removes nothing.
            var (stays, isSure) = h is null ? (g!.Here, true) : g is null ? (h.Here, true)
                : Later(host, guest, h.Here, g.Here, isKept ? true : null, _common.GetValueOrDefault((host, guest, song)));
            // A removal of a file that is another one by now, on a device that never had the track in common with this one, may be refused.
            if (stays.Value is false && (_replaced.Contains(song) || (_retitled.Contains(song) || _found.Contains(song)) && !_common.ContainsKey((host, guest, song))))
                isSure = false;
            // Without its file it cannot go over.
            var isStuck = lost.Contains(song) && (h?.Here.Value is not true || g?.Here.Value is not true);
            isSure &= !isStuck;
            Take(host, h?.Here, hs?.State == "active");
            Take(guest, g?.Here, gs?.State == "active");
            if (isWhole && !isStuck && h is not null && g is not null)
                _common[(host, guest, song)] = (Of(host, song).Here, host.Syncs + 1, guest.Syncs + 1);
            if (isWhole && !isSure && !isStuck)
                Assert.That(hs?.State == "active", Is.EqualTo(gs?.State == "active"), Story($"song {song} is on one side only"));
            if (hs?.State != "active" || gs?.State != "active" || h is null && g is null)
                continue;

            (h, g) = (Of(host, song), Of(guest, song));
            // The side that gives a file away gets a correction of it only by the next sync.
            Merge(h.Title, g.Title, hs.Title, gs.Title, v => h.Title = v, v => g.Title = v, "title", canDiffer: _unsure.Contains(song) || lost.Contains(song));
            Merge(h.Like, g.Like, hs.Like, gs.Like, v => h.Like = v, v => g.Like = v, "like");
            Merge(h.Thumb, g.Thumb, hs.Thumb, gs.Thumb, v => h.Thumb = v, v => g.Thumb = v, "thumb");

            void Take(Device device, Word? own, bool actual)
            {
                void set(Word word) => Of(device, song).Here = word;
                var wanted = stays.Value is true;
                if (isWhole && isSure)
                    Assert.That(actual, Is.EqualTo(wanted), Story($"song {song} at {device.Side.Name}: {h?.Here} / {g?.Here}"));
                var former = own?.Value is true;
                if (actual != former || isWhole && own is not null)
                    set(isSure && (isWhole || !_found.Contains(song)) ? stays with { Value = actual } : new(actual, 0, _now));
                else if (own is not null && !isWhole)
                    set(own with { From = Math.Min(own.From, stays.From), To = Math.Max(own.To, stays.To) });
            }

            void Merge(Word a, Word b, object? hostNow, object? guestNow, Action<Word> setHost, Action<Word> setGuest, string what, bool canDiffer = false)
            {
                // A device that never had the song takes what comes.
                if (isWhole)
                    (a, b) = (a.Value is null ? b : a, b.Value is null ? a : b);
                else
                    (a, b) = (a.Value is null ? Word.At(hostNow, 0) : a, b.Value is null ? Word.At(guestNow, 0) : b);
                // Marks add up when two libraries meet.
                object? sum = !isFirst || what == "title" ? null : a.Value is false or 0 ? b.Value : b.Value is false or 0 ? a.Value : null;
                var (word, isSure) = Later(host, guest, a, b, sum, _common.GetValueOrDefault((host, guest, (what, song))));
                var says = Story($"{what} of song {song}: {a} / {b} became {hostNow} / {guestNow}");
                if (isWhole && isSure && !canDiffer)
                    Assert.That((hostNow, guestNow), Is.EqualTo((word.Value, word.Value)), says);
                if (isWhole && !canDiffer)
                    Assert.That(hostNow, Is.EqualTo(guestNow), says);
                Assert.That(new[] { a.Value, b.Value }, Does.Contain(hostNow).And.Contain(guestNow), says);
                setHost(Now(a, hostNow));
                setGuest(Now(b, guestNow));
                if (isWhole && !canDiffer)
                    _common[(host, guest, (what, song))] = (Now(a, hostNow), host.Syncs + 1, guest.Syncs + 1);

                Word Now(Word own, object? now) => canDiffer ? Word.Unsure(now)
                    : isWhole && isSure ? word
                    : isWhole || Equals(a.Value, b.Value) ? new(now, Math.Min(a.From, b.From), Math.Max(a.To, b.To))
                    : Equals(now, a.Value) ? a : b;
            }
        }

        CheckLists(host, guest, isKept, isWhole);
    }

    private static State Of(Device device, int song) =>
        device.Songs.TryGetValue(song, out var state) ? state : device.Songs[song] = Of(Word.At(false, 0));

    // A device without the song takes everything about it from the other one.
    private static State Of(Word here) => new() { Here = here, Title = Word.At(null, 0), Like = Word.At(null, 0), Thumb = Word.At(null, 0) };

    // With clocks that are set anew only one thing is sure: what was said on one side since the last sync is the last word when the other side did
    // nothing at all meanwhile.
    private (Word Word, bool IsSure) Later(Device host, Device guest, Word a, Word b, object? wins, (Word Word, int Host, int Guest) last)
    {
        if (Equals(a.Value, b.Value))
            return (new(a.Value, Math.Max(a.From, b.From), Math.Max(a.To, b.To)), true);
        // What stays although the other side removed it is a new word.
        if (wins is not null)
            return (new(wins, Math.Max(a.From, b.From), Math.Max(a.To, b.To) == long.MaxValue ? long.MaxValue : Math.Max(a.To, b.To) + 1), true);
        if (_jumps && last.Word is not null && (a == last.Word && b.By == guest && last.Host == host.Syncs || b == last.Word && a.By == host && last.Guest == guest.Syncs))
            return (a == last.Word ? b : a, true);
        return _jumps ? (new(a.Value, 0, long.MaxValue), false) : a.From > b.To ? (a, true) : b.From > a.To ? (b, true) : (new(a.Value, Math.Min(a.From, b.From), Math.Max(a.To, b.To)), false);
    }

    private void CheckLists(Device host, Device guest, bool isKept, bool isWhole)
    {
        var (atHost, atGuest) = (ListsOf(host), ListsOf(guest));
        var (songsHere, songsThere) = (Shown(host), Shown(guest));
        foreach (var uid in host.Lists.Keys.Union(guest.Lists.Keys).Order(StringComparer.Ordinal).ToList())
        {
            var (h, g) = (host.Lists.GetValueOrDefault(uid), guest.Lists.GetValueOrDefault(uid));
            var (hostNow, guestNow) = (atHost.GetValueOrDefault(uid), atGuest.GetValueOrDefault(uid));
            var says = Story($"playlist {uid}: {h} / {g} became {hostNow} / {guestNow}");
            if (h?.Value is null && g?.Value is null)
            {
                Assert.That((hostNow, guestNow), Is.EqualTo(((Songs?)null, (Songs?)null)), says);
                continue;
            }

            var (word, isSure) = h is null ? (g!, true) : g is null ? (h, true) : h.Value is not null && g.Value is not null ? Later(host, guest, h, g, null, _common.GetValueOrDefault((host, guest, uid)))
                : isKept ? ((h.Value is null ? g : h) with { From = Math.Max(h.From, g.From), To = Math.Max(h.To, g.To) == long.MaxValue ? long.MaxValue : Math.Max(h.To, g.To) + 1 }, true) : Later(host, guest, h, g, null, _common.GetValueOrDefault((host, guest, uid)));
            if (isWhole)
            {
                Assert.That(Seen(hostNow), Is.EqualTo(Seen(guestNow)), says);
                if (isSure)
                {
                    Assert.That(hostNow is null, Is.EqualTo(word.Value is null), says);
                    if (word.Value is Songs last)
                    {
                        Assert.That(hostNow!.Name, Is.EqualTo(last.Name), says);
                        // The order of the last word, and nothing of it missing; what stands between is from the other list.
                        var both = songsHere.Intersect(songsThere).ToHashSet();
                        var wanted = last.List.Where(both.Contains).ToList();
                        Assert.That(hostNow.List.Where(both.Contains).Where(wanted.Contains), Is.EqualTo(wanted), says);
                        var other = (ReferenceEquals(word.Value, h?.Value) ? g : h)?.Value as Songs;
                        Assert.That(hostNow.List.Except(last.List).Except(other?.List ?? []), Is.Empty, says);
                    }
                }
            }

            // A list both sides put together is a new word of now.
            Set(host, h, hostNow);
            Set(guest, g, guestNow);
            if (isWhole && h is not null && g is not null)
                _common[(host, guest, uid)] = (host.Lists[uid], host.Syncs + 1, guest.Syncs + 1);

            void Set(Device device, Word? own, Songs? now)
            {
                if (isWhole && isSure && (now is null) == (word.Value is null))
                    device.Lists[uid] = word with { Value = now, To = Equals(now, word.Value) ? word.To : Math.Max(word.To, Math.Max(h?.To ?? 0, g?.To ?? 0)) };
                else if (own is not null || now is not null)
                    device.Lists[uid] = new(now, Math.Min(h?.From ?? long.MaxValue, g?.From ?? long.MaxValue), Math.Max(h?.To ?? 0, g?.To ?? 0));
            }
        }

        // Only songs both have can stand in both lists.
        (string, string)? Seen(Songs? list) => list is null ? null : (list.Name, string.Join(' ', list.List.Where(s => songsHere.Contains(s) && songsThere.Contains(s))));
        HashSet<int> Shown(Device device) => [.. Look(device).Where(s => s.Value.State == "active" && !_devices.Any(d => d.Songs.GetValueOrDefault(s.Key)?.IsHidden == true)).Select(s => s.Key)];
    }

    private const string Rows =
        """
        SELECT t.id, t.uid, t.state, r.title, EXISTS (SELECT 1 FROM feedback f WHERE f.target_type = 'recording' AND f.target_id = r.id AND f.kind = 'like'),
            coalesce((SELECT max(iif(s.kind = 'more_like', 1, -1)) FROM taste_signal s WHERE s.context_track_id = t.id AND s.kind IN ('more_like', 'less_like')), 0),
            t.hidden_at IS NOT NULL, f.path
        FROM track t JOIN recording r ON r.id = t.recording_id LEFT JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1 LEFT JOIN file f ON f.id = tf.file_id
        WHERE t.state <> 'deleted'
        """;

    // The songs of a device; one song twice is a mistake of the sync.
    private Dictionary<int, Seen> Look(Device device)
    {
        var rows = device.Side.Library.Read(c => c.Query(Rows, r => (Uid: r.GetString(1), Seen: new Seen(r.GetInt64(0), r.GetString(2), r.GetString(3), r.GetBoolean(4), r.GetInt32(5), r.GetBoolean(6), r.GetStringOrNull(7) ?? ""))));
        var songs = new Dictionary<int, Seen>();
        foreach (var (uid, seen) in rows)
        {
            if (File.Exists(seen.Path))
                device.Known[uid] = SongOf(seen.Path);
            if (_doubles.Contains(device.Known[uid]))
                continue;
            var song = device.Known[uid];
            if (songs.TryAdd(song, seen))
                continue;
            // Another recording of a song the library did not know yet to be the one of the other device: that these are two is right.
            Assert.That(_found.Contains(song) && _replaced.Contains(song), Is.True, Story($"song {song} is twice at {device.Side.Name}"));
            _doubles.Add(song);
            songs.Remove(song);
            foreach (var each in _devices)
            {
                each.Songs.Remove(song);
                foreach (var (list, word) in each.Lists.ToList())
                {
                    if (word.Value is Songs all)
                        each.Lists[list] = word with { Value = Songs.Of(all.Name, all.List.Where(s => s != song)) };
                }
            }
        }

        return songs;
    }

    private static int SongOf(string path) => VersionOf(path) & 255;

    // The number of the song and of the recording of it.
    private static int VersionOf(string path)
    {
        using var file = File.OpenRead(path);
        var bytes = new byte[Math.Min(file.Length, 4096)];
        file.Position = file.Length - bytes.Length;
        file.ReadExactly(bytes);
        var at = bytes.AsSpan().LastIndexOf("U3"u8);
        return bytes[at - 2] | bytes[at - 1] << 8;
    }

    private Dictionary<string, Songs> ListsOf(Device device)
    {
        var known = Look(device).ToDictionary(s => s.Value.Track, s => s.Key);
        return device.Side.Library.Read(c => c.Query("SELECT id, uid, name FROM playlist WHERE uid IS NOT NULL", r => (Id: r.GetInt64(0), Uid: r.GetString(1), Name: r.GetString(2)))
            .ToDictionary(p => p.Uid, p => Songs.Of(p.Name, c.Query("SELECT track_id FROM playlist_item WHERE playlist_id = @p AND track_id IS NOT NULL ORDER BY pos", r => r.GetInt64(0), ("@p", p.Id))
                .Where(known.ContainsKey).Select(id => known[id]))));
    }
}
