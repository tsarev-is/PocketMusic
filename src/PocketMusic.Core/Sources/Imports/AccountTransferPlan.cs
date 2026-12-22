using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Sources.Imports;

public enum TransferRowState { New, Skipped, Removed }
public sealed record TransferLocalChoice(long Id, string Title);
public sealed record TransferTrackRow(int Playlist, int Index, string Title, string Artist, PlannedPair Match, TransferRowState State);
public sealed record TransferItemRow(string Kind, string Key, string Title, string Artist, bool SelectedByDefault,
    TransferRowState State, PlannedPair? Match = null, long? LocalId = null, string? SourceId = null,
    IReadOnlyList<TransferLocalChoice>? Choices = null);
public sealed record TransferPreviewNumbers(int Playlists, int Found, int Review, int Missing, int Saved, int Albums,
    int OwnedAlbums, int Artists);

public sealed class TransferPlaylistPlan
{
    private readonly Dictionary<long, List<TransferPlaylists.Entry>> _entries;
    private readonly IReadOnlyDictionary<string, PlannedPair> _matches;
    private readonly long? _automatic;
    private readonly IReadOnlySet<long> _absent;
    private readonly IReadOnlySet<long> _withoutSourceId;

    internal TransferPlaylistPlan(int index, ExportPlaylist export, TransferPlaylists.Occurrence[] occurrences,
        long? automatic, IReadOnlyList<TransferPlaylistCandidate> candidates, IReadOnlyList<TransferPlaylistCandidate> alternatives,
        Dictionary<long, List<TransferPlaylists.Entry>> entries, IReadOnlyDictionary<string, PlannedPair> matches, IReadOnlySet<long> absent, IReadOnlySet<long> withoutSourceId)
    {
        Index = index;
        Export = export;
        Occurrences = occurrences;
        _automatic = automatic;
        Candidates = candidates;
        Alternatives = alternatives;
        _entries = entries;
        _matches = matches;
        _absent = absent;
        _withoutSourceId = withoutSourceId;
    }

    internal ExportPlaylist Export { get; }
    internal TransferPlaylists.Occurrence[] Occurrences { get; }
    public int Index { get; }
    public string Title => Export.Shown;
    public int ExportTrackCount => Occurrences.Length;
    public bool WasRemoved => Binding is long binding && _absent.Contains(binding);
    public bool IsNewOrRemoved => Binding is null or 0 || WasRemoved;
    public long? Answer { get; private set; }
    public long? Binding => _automatic ?? Answer;
    public bool RequiresAnswer => Candidates.Count > 0 && Binding is null;
    public bool HasBindingChange => Binding is long binding && binding != 0 && !_absent.Contains(binding)
        && (Answer == binding || Export.SourceId is not null && _withoutSourceId.Contains(binding))
        && Rows().All(row => row.State != TransferRowState.New);
    public IReadOnlyList<TransferPlaylistCandidate> Candidates { get; }
    public IReadOnlyList<TransferPlaylistCandidate> Alternatives { get; }

    internal bool Choose(long binding)
    {
        if (_automatic is not null || Candidates.Count == 0 || binding != 0 && Alternatives.All(candidate => candidate.Id != binding))
            return false;
        Answer = binding;
        return true;
    }

    public IReadOnlyList<TransferTrackRow> Rows()
    {
        var existing = Binding is long binding && _entries.TryGetValue(binding, out var entries) ? entries : [];
        var matched = TransferPlaylists.Match(Occurrences, existing);
        var rows = new List<TransferTrackRow>();
        for (var i = 0; i < Occurrences.Length; i++)
        {
            if (matched[i]?.State is "applied" or "removed_by_owner")
                continue;
            var track = Occurrences[i].Track;
            var match = _matches[AccountTransferPlan.MatchKey(track)];
            rows.Add(new(Index, i, match.Title, match.Artist, match, AccountTransferPlan.RowState(matched[i]?.State)));
        }
        return rows;
    }
}

public sealed class AccountTransferPlan
{
    internal AccountTransferPlan(LibraryExport export, IReadOnlyDictionary<string, PlannedPair> pairs,
        IReadOnlyList<TransferPlaylistPlan> playlists, IReadOnlyList<TransferItemRow> items)
    {
        Export = export;
        Pairs = pairs;
        Playlists = playlists;
        Items = items;
    }

    public LibraryExport Export { get; }
    internal IReadOnlyDictionary<string, PlannedPair> Pairs { get; }
    public IReadOnlyList<TransferPlaylistPlan> Playlists { get; }
    public IReadOnlyList<TransferItemRow> Items { get; }

    public bool ChoosePlaylist(int index, long binding)
    {
        if (binding != 0 && Playlists.Any(list => list.Index != index && list.Binding == binding))
            return false;
        return Playlists[index].Choose(binding);
    }

    public TransferPreviewNumbers Numbers()
    {
        var bands = Export.Playlists.SelectMany(list => list.Tracks).Select(track => Pairs[MatchKey(track)].Shown).ToLookup(band => band);
        return new(Playlists.Count, bands[MatchBand.Found].Count(), bands[MatchBand.Review].Count(), bands[MatchBand.Missing].Count(),
            Export.SavedTracks.Count, Export.Albums.Count,
            Export.Albums.Count(album => OwnedAlbumKeys.Contains(ItemKey(album.Artist, album.Title, album.SourceId))), Export.Artists.Count);
    }

    internal HashSet<string> OwnedAlbumKeys { get; } = new(StringComparer.Ordinal);

    internal static string MatchKey(ExportTrack track) => HistoryMatcher.Key(track.Artist, track.Title, track.VideoId, track.Path);
    internal static string ItemKey(string artist, string title, string? id) => id ?? TransferPlaylists.Pair(artist, title);

    internal static TransferRowState RowState(string? state) => state switch
    {
        "skipped" => TransferRowState.Skipped,
        "undone" => TransferRowState.Removed,
        _ => TransferRowState.New,
    };

    internal static string NameKey(string? name) => TranslitKey.Compute(TextNormalizer.Normalize(name));
}

public sealed record TransferSelection(
    IReadOnlySet<(int Playlist, int Index)> Tracks,
    IReadOnlySet<int> Playlists,
    IReadOnlySet<(string Kind, string Key)> Items,
    IReadOnlyDictionary<string, long> AlbumChoices,
    ImportSwitches Switches)
{
    public int Count => Tracks.Count + Playlists.Count + Items.Count;
}
