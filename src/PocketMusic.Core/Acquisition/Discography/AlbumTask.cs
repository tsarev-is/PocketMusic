using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Acquisition.Discography;

/// <summary>
/// How one attempt to get a track of an album from a candidate ended.
/// </summary>
public enum AlbumTrackAttempt
{
    /// <summary>
    /// The file was checked and published.
    /// </summary>
    Published,

    /// <summary>
    /// The candidate cannot give anything more: the peer left, the source does not answer.
    /// </summary>
    CandidateFailed,

    /// <summary>
    /// The file of this track did not pass the check; the candidate may still give the other tracks.
    /// </summary>
    FileRejected,
}

/// <summary>
/// Gets one track of an album from one candidate.
/// </summary>
public interface IAlbumTrackDownloader
{
    /// <summary>
    /// Downloads, checks and publishes one track.
    /// </summary>
    /// <param name="candidate">
    /// The candidate.
    /// </param>
    /// <param name="position">
    /// The position of the track in the edition.
    /// </param>
    /// <param name="token">
    /// Cancels the download.
    /// </param>
    /// <returns>
    /// How it ended.
    /// </returns>
    Task<AlbumTrackAttempt> DownloadAsync(AlbumCandidate candidate, int position, CancellationToken token);
}

/// <summary>
/// Where a task of an album stands.
/// </summary>
public enum AlbumTaskState
{
    /// <summary>
    /// Every track of the edition is published.
    /// </summary>
    Done,

    /// <summary>
    /// No candidate is left for the missing tracks: «Скачано 6 из 12 · не найдено 6» with «Повторить альбом» and «В желаемое». The album
    /// is not counted as downloaded.
    /// </summary>
    Incomplete,

    /// <summary>
    /// The next candidate does not fit the space that is left: the task waits with «Освободить место».
    /// </summary>
    WaitingForSpace,
}

/// <summary>
/// The end of a run of a task of an album.
/// </summary>
/// <param name="State">
/// Where the task stands.
/// </param>
/// <param name="Total">
/// The number of tracks of the edition.
/// </param>
/// <param name="Published">
/// The published tracks: the position and the ID of the candidate that gave it.
/// </param>
/// <param name="Failed">
/// The IDs of the candidates that failed (the peer left, the source did not answer).
/// </param>
public sealed record AlbumTaskResult(AlbumTaskState State, int Total, IReadOnlyDictionary<int, string> Published, IReadOnlyList<string> Failed)
{
    /// <summary>
    /// The number of tracks that are missing.
    /// </summary>
    public int Missing => Total - Published.Count;
}

/// <summary>
/// A task of an album that goes on with the next candidate when one fails: it keeps the
/// edition and the budget of space, tries the candidates of the same codec and quality group first, and never downloads again a track that
/// is published (the task is idempotent by the position of the track).
/// </summary>
/// <param name="positions">
/// The positions of the edition.
/// </param>
/// <param name="candidates">
/// The candidates in the order the policy chose, the started one first.
/// </param>
/// <param name="budgetBytes">
/// The space the task may still take.
/// </param>
/// <param name="published">
/// The positions already published (by this task before, or by the collection).
/// </param>
public sealed class AlbumTask(IReadOnlyList<int> positions, IReadOnlyList<AlbumCandidate> candidates, long budgetBytes, IEnumerable<int>? published = null)
{
    private readonly Dictionary<int, string> _published = (published ?? []).ToDictionary(p => p, _ => "");
    private readonly HashSet<string> _failed = [];
    private readonly List<string> _broken = [];
    private readonly Dictionary<int, HashSet<string>> _rejected = [];
    private long _budget = budgetBytes;
    private AlbumCandidate? _current;

    /// <summary>
    /// The candidate that gives tracks now.
    /// </summary>
    public AlbumCandidate? Current => _current;

    /// <summary>
    /// Runs the task until every track is published, no candidate is left, or the next one does not fit the space.
    /// </summary>
    /// <param name="downloader">
    /// Gets the tracks.
    /// </param>
    /// <param name="token">
    /// Cancels the task.
    /// </param>
    /// <returns>
    /// The end of the run; a run after <see cref="AlbumTaskState.WaitingForSpace"/> or with «Повторить альбом» continues from it.
    /// </returns>
    public async Task<AlbumTaskResult> RunAsync(IAlbumTrackDownloader downloader, CancellationToken token)
    {
        var first = _current ?? candidates.FirstOrDefault();
        while (Missing().Any())
        {
            if (_current is null || _failed.Contains(_current.Copy.Id) || !Gives(_current))
            {
                var next = Next(first);
                if (next.Candidate is null)
                    return Result(next.NoSpace ? AlbumTaskState.WaitingForSpace : AlbumTaskState.Incomplete);
                _current = next.Candidate;
            }

            var candidate = _current;
            foreach (var position in Missing().Where(p => candidate.Matches.ContainsKey(p) && !Rejected(p, candidate)).ToList())
            {
                token.ThrowIfCancellationRequested();
                var attempt = await downloader.DownloadAsync(candidate, position, token).ConfigureAwait(false);
                if (attempt == AlbumTrackAttempt.Published)
                {
                    _published[position] = candidate.Copy.Id;
                    _budget -= candidate.Estimate([position]);
                }
                else if (attempt == AlbumTrackAttempt.FileRejected)
                {
                    (_rejected.TryGetValue(position, out var set) ? set : _rejected[position] = []).Add(candidate.Copy.Id);
                }
                else
                {
                    _failed.Add(candidate.Copy.Id);
                    _broken.Add(candidate.Copy.Id);
                    break;
                }
            }

            // A candidate that gave all it could is done with; the tracks it does not have go to the next one.
            _failed.Add(candidate.Copy.Id);
        }

        return Result(AlbumTaskState.Done);
    }

    /// <summary>
    /// Clears the failures for «Повторить альбом»: every candidate may be tried again; published tracks stay.
    /// </summary>
    public void Retry()
    {
        _failed.Clear();
        _broken.Clear();
        _rejected.Clear();
        _current = null;
    }

    private IEnumerable<int> Missing() => positions.Where(p => !_published.ContainsKey(p));

    private bool Rejected(int position, AlbumCandidate candidate) => _rejected.TryGetValue(position, out var set) && set.Contains(candidate.Copy.Id);

    private bool Gives(AlbumCandidate candidate) => Missing().Any(p => candidate.Matches.ContainsKey(p) && !Rejected(p, candidate));

    // The next candidate: the same codec and quality group as the album started with first (an album is not a mix of formats), then the
    // others in their order; one that does not fit the space that is left is passed over.
    private (AlbumCandidate? Candidate, bool NoSpace) Next(AlbumCandidate? first)
    {
        var open = candidates.Where(c => !_failed.Contains(c.Copy.Id) && Gives(c)).ToList();
        var noSpace = false;
        foreach (var candidate in SameFormatFirst(open, c => c, first))
        {
            var need = candidate.Estimate(Missing().Where(p => !Rejected(p, candidate)));
            if (need <= _budget)
                return (candidate, false);
            noSpace = true;
        }

        return (null, noSpace);
    }

    /// <summary>
    /// Orders the candidates an album may go on with: those of the codec and quality group the album started with first, then the others,
    /// each part in its own order.
    /// </summary>
    /// <typeparam name="T">
    /// The item that names a candidate (the candidate or its index in a stored plan).
    /// </typeparam>
    /// <param name="open">
    /// The candidates that are left, in the order of the plan.
    /// </param>
    /// <param name="candidate">
    /// Gets the candidate of an item.
    /// </param>
    /// <param name="first">
    /// The candidate the album started with, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// The items in the order they are tried.
    /// </returns>
    public static IEnumerable<T> SameFormatFirst<T>(IReadOnlyList<T> open, Func<T, AlbumCandidate> candidate, AlbumCandidate? first)
    {
        var sameFormat = first is null ? [] : open.Where(c => SameFormat(candidate(c), first)).ToList();
        return sameFormat.Concat(open.Except(sameFormat));
    }

    private static bool SameFormat(AlbumCandidate a, AlbumCandidate b) =>
        a.Format is { } x && b.Format is { } y && string.Equals(x.Codec, y.Codec, StringComparison.OrdinalIgnoreCase) &&
        QualityProfile.GroupOf(x) == QualityProfile.GroupOf(y);

    private AlbumTaskResult Result(AlbumTaskState state) => new(state, positions.Count,
        _published.Where(p => positions.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value), _broken.ToList());
}

/// <summary>
/// A candidate of an album that the owner reads in the list of candidates.
/// </summary>
/// <param name="Candidate">
/// The candidate.
/// </param>
/// <param name="Source">
/// The source shown: «Soulseek».
/// </param>
/// <param name="Format">
/// The format shown: «MP3 320».
/// </param>
/// <param name="SizeBytes">
/// The size of the matched files.
/// </param>
/// <param name="Matched">
/// The number of matched tracks.
/// </param>
/// <param name="Total">
/// The number of tracks of the edition.
/// </param>
/// <param name="DurationsMatched">
/// The number of tracks whose durations were compared and agree.
/// </param>
/// <param name="Peer">
/// The queue and speed of a Soulseek peer.
/// </param>
public sealed record AlbumCandidateFacts(AlbumCandidate Candidate, string Source, string Format, long SizeBytes, int Matched, int Total, int DurationsMatched,
    PeerState? Peer)
{
    /// <summary>
    /// Gets the facts of a candidate.
    /// </summary>
    /// <param name="candidate">
    /// The candidate.
    /// </param>
    /// <param name="sourceName">
    /// The name of its source.
    /// </param>
    /// <returns>
    /// The facts.
    /// </returns>
    public static AlbumCandidateFacts Of(AlbumCandidate candidate, string sourceName) => new(candidate, sourceName,
        candidate.Format is { } format ? YtDlpProtocol.QualityLabel(format.Codec, format.BitrateKbps) ?? format.Codec.ToUpperInvariant() : "",
        candidate.Size, candidate.Matches.Count, candidate.Total, candidate.DurationsMatched, candidate.Copy.Peer?.State);
}
