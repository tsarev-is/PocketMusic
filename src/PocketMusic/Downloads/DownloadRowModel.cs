using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.Core.Acquisition;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Downloads;

/// <summary>
/// One row of «Загрузки»: cover, title, source and quality, short status, progress, the actions; the bytes and the speed only
/// when the row is open.
/// </summary>
public sealed partial class DownloadRowModel : ObservableObject, IObservedRow
{
    private readonly DownloadsViewModel _owner;

    [ObservableProperty]
    private DownloadJob _job = new();

    /// <summary>
    /// Gets whether the row keeps the place of the bar while it shows none: a download that waits, is paused or goes on has the
    /// same height in each of these states.
    /// </summary>
    public bool KeepsProgressPlace => Job.State is DownloadState.Queued or DownloadState.Resolving or DownloadState.WaitingForNetwork
        or DownloadState.Downloading or DownloadState.Paused or DownloadState.Verifying or DownloadState.Publishing;

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private string _sourceLine = "";

    [ObservableProperty]
    private string _percent = "";

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private bool _showProgress;

    [ObservableProperty]
    private bool _isIndeterminate;

    [ObservableProperty]
    private string _transfer = "";

    [ObservableProperty]
    private bool _isDetailOpen;

    [ObservableProperty]
    private bool _isExpandable;

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private int _depth;

    [ObservableProperty]
    private string _accessibleName = "";

    [ObservableProperty]
    private IReadOnlyList<DownloadAction> _actions = [];

    [ObservableProperty]
    private Avalonia.Media.IImage? _cover;

    /// <summary>
    /// Creates a row.
    /// </summary>
    /// <param name="owner">
    /// The screen.
    /// </param>
    public DownloadRowModel(DownloadsViewModel owner)
    {
        _owner = owner;
    }

    /// <summary>
    /// Gets the job ID.
    /// </summary>
    public long Id => Job.Id;

    internal long? CoverTrackId { get; set; }
    private int _observers;
    internal bool Observed => _observers > 0;

    void IObservedRow.Attach()
    {
        if (++_observers == 1) _owner.RowCovers.Enter(this);
    }

    void IObservedRow.Detach()
    {
        if (--_observers == 0) _owner.RowCovers.Leave(this);
    }

    /// <summary>
    /// Gets the title.
    /// </summary>
    public string Title => DownloadTexts.RowTitle(Job);

    /// <summary>
    /// Gets the screen.
    /// </summary>
    public DownloadsViewModel Owner => _owner;

    /// <summary>
    /// Gets whether a reason or an error is shown (the status takes the error color).
    /// </summary>
    public bool IsError => Job.State == DownloadState.Failed || DownloadActions.IsLostCopy(Job);

    /// <summary>
    /// Gets the label of an action.
    /// </summary>
    /// <param name="action">
    /// The action.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string LabelOf(DownloadAction action) => DownloadTexts.ActionLabel(action);

    private (DownloadJob, string?, int?, DownloadProgress?, bool, bool, int, bool, bool, bool, string) _shown;

    // A job read again holds new copies of the same lists: its plan is compared by what a row shows of it.
    private static DownloadJob Shown(DownloadJob job) => job.Discography is not { } plan ? job : job with
    {
        Discography = plan with { Edition = null, Candidates = null, Track = null },
    };

    internal void Update(DownloadJob job, DownloadProgress? progress, bool hasChildren, bool expanded, int depth, bool canWishlist, bool hasRetryableTracks = false)
    {
        // A download in progress reads the whole list again several times a second; the rows of the others show the same.
        var shown = (Shown(job), job.Discography?.Edition?.Id, job.Discography?.Candidates?.Count, progress, hasChildren, expanded, depth, canWishlist, hasRetryableTracks, _owner.OffersFollow(job),
            System.Globalization.CultureInfo.CurrentUICulture.Name);
        if (_shown.Equals(shown)) return;
        _shown = shown;
        // What is written below is one change for the row on the screen.
        _updating = true;
        try { Write(job, progress, hasChildren, expanded, depth, canWishlist, hasRetryableTracks); }
        finally { _updating = false; }
        OnPropertyChanged(string.Empty);
    }

    private bool _updating;

    /// <inheritdoc />
    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!_updating) base.OnPropertyChanged(e);
    }

    private void Write(DownloadJob job, DownloadProgress? progress, bool hasChildren, bool expanded, int depth, bool canWishlist, bool hasRetryableTracks)
    {
        Job = job;
        Depth = depth;
        IsExpandable = hasChildren;
        IsExpanded = hasChildren && expanded;
        Status = job is { State: DownloadState.Imported, OtherRecording: true } ? Strings.DownloadVerificationMismatch : DownloadTexts.Status(job, progress);
        if (job.CoverMissing)
            Status += " · " + Strings.DownloadCoverMissing;
        SourceLine = DownloadTexts.SourceLine(job);
        var downloading = job.State == DownloadState.Downloading;
        if (progress is { Total: > 0 } parent)
        {
            ShowProgress = job.State is not (DownloadState.Imported or DownloadState.Cancelled);
            IsIndeterminate = false;
            Progress = parent.Imported / (double)parent.Total;
            Percent = "";
            Transfer = DownloadTexts.Transfer(parent.BytesDone, parent.BytesTotal, null);
        }
        else
        {
            ShowProgress = downloading || job.State is DownloadState.Resolving or DownloadState.Verifying or DownloadState.Publishing;
            IsIndeterminate = !downloading || job.BytesTotal is not > 0;
            Progress = job.BytesTotal is > 0 ? Math.Clamp(job.BytesDone / (double)job.BytesTotal.Value, 0, 1) : 0;
            Percent = downloading ? DownloadTexts.Percent(job.BytesDone, job.BytesTotal) : "";
            Transfer = downloading || job.BytesDone > 0 ? DownloadTexts.Transfer(job.BytesDone, job.BytesTotal, job.Speed) : "";
        }

        var actions = DownloadActions.For(job, DownloadCandidates.Read(job.CandidatesJson).Count > 1, hasRetryableTracks,
            progress is { Imported: > 0 } result && result.Imported < result.Total).ToList();
        if (!canWishlist)
        {
            actions.Remove(DownloadAction.AddToWishlist);
        }

        // The summary of a finished discography offers the subscription to its artist.
        if (_owner.OffersFollow(job))
        {
            actions.Insert(0, DownloadAction.Follow);
        }

        if (!actions.SequenceEqual(Actions)) Actions = actions;
        AccessibleName = DownloadTexts.RowName(job, progress);
        if (job.CoverMissing)
            AccessibleName += ". " + Strings.DownloadCoverMissing;
    }
}
