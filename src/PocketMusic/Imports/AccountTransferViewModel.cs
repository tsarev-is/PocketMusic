using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.Views;

namespace PocketMusic.Imports;

public enum AccountTransferPhase { Intro, Reading, Preview, Applying, Result, Error }

public sealed partial class AccountTransferViewModel(AccountTransferService service, IHistoryFilePicker picker,
    IPublishFileSystem files, ILogger<AccountTransferViewModel> logger, WishlistDownloads? downloads = null) : ObservableObject
{
    private CancellationTokenSource? _reading;
    private string? _initialSource;
    private readonly HashSet<(int Playlist, int Index)> _tracks = [];
    private readonly HashSet<int> _playlists = [];
    private readonly HashSet<(string Kind, string Key)> _items = [];
    private readonly Dictionary<string, long> _albumChoices = [];

    private Func<string>? _message;

    [ObservableProperty] private AccountTransferPhase _phase;
    [ObservableProperty] private int _progress;
    [ObservableProperty] private string? _source;
    [ObservableProperty] private bool _hearts = true;
    [ObservableProperty] private bool _wishlist = true;
    [ObservableProperty] private IReadOnlyList<PastTransfer> _past = [];
    [ObservableProperty] private bool _interrupted;
    [ObservableProperty] private string _searchNote = "";

    public string Message => _message?.Invoke() ?? "";
    public AccountTransferPlan? Plan { get; private set; }
    public PastTransfer? Result { get; private set; }
    internal VkArchiveReport? Report { get; private set; }
    internal string? OtherSource { get; private set; }
    public bool CanUseHistory { get; private set; }
    public int SelectionCount => _tracks.Count + _items.Count + _playlists.Count;
    public int Questions => Plan?.Playlists.Count(list => list.RequiresAnswer) ?? 0;
    public bool CanApply => Phase == AccountTransferPhase.Preview && SelectionCount > 0 && Questions == 0;
    public bool HasChoices => Plan is { } plan && (plan.Items.Count > 0 ||
        plan.Playlists.Any(list => list.RequiresAnswer || list.Rows().Count > 0 || IsEmptyCandidate(list) || list.HasBindingChange));

    internal HistoryFileChoice? Choice { get; private set; }

    private void SetMessage(Func<string>? message)
    {
        _message = message;
        OnPropertyChanged(nameof(Message));
    }

    /// <summary>
    /// Gets or sets the page that shows this transfer; only that one ends it when it goes.
    /// </summary>
    internal Avalonia.Controls.Control? ShownBy { get; set; }

    internal void AttachPicker(Avalonia.Controls.TopLevel? top)
    {
        if (picker is AvaloniaHistoryFilePicker avalonia)
            avalonia.Window.Attach(top);
    }

    internal void Initialize(AccountTransferRef target)
    {
        _initialSource = Source = target.Source;
        Choice = target.File;
    }

    internal async Task LoadPastAsync()
    {
        try
        {
            Interrupted = await service.RecoverAsync();
            Past = await service.PastAsync();
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not read past account transfers.");
        }
    }

    internal async Task PickAsync()
    {
        if (Phase == AccountTransferPhase.Reading)
            return;
        try
        {
            if (await picker.PickAsync() is { } picked)
                await ReadAsync(picked);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not pick an account export.");
            SetMessage(() => Strings.Transfer_OpenFailed);
            Phase = AccountTransferPhase.Error;
        }
    }

    internal async Task ReadAsync(HistoryFileChoice choice)
    {
        if (Choice != choice)
            ReleaseChoice();
        Choice = choice;
        using var reading = new CancellationTokenSource();
        _reading = reading;
        Phase = AccountTransferPhase.Reading;
        Progress = 0;
        SetMessage(null);
        CanUseHistory = false;
        OtherSource = null;
        Report = null;
        SearchNote = "";
        try
        {
            var progress = new Progress<ParseProgress>(value =>
            {
                if (_reading == reading && value.EstimatedTotal > 0)
                    Progress = Math.Clamp((int)(100 * value.Done / value.EstimatedTotal), 0, 100);
            });
            var export = await Task.Run(() => ExportArchive.ReadLibraryAsync(choice.Path, progress, reading.Token), reading.Token);
            reading.Token.ThrowIfCancellationRequested();
            Report = export.Skipped;
            if (Source == "vk" && export.Kind is ExportArchiveKind.SpotifyAccount or ExportArchiveKind.Takeout)
            {
                var other = AccountTransferService.Source(export.Kind);
                OtherSource = other;
                SetMessage(() => Loc.Format(Strings.Transfer_OtherExport, AccountTransferService.SourceName(other)));
                Phase = AccountTransferPhase.Error;
                return;
            }
            if (export.Problem != ExportProblem.None || export.Empty)
            {
                CanUseHistory = export.HasHistory && export.Problem == ExportProblem.None;
                var vk = Source == "vk";
                SetMessage(() => AccountTransferTexts.Problem(export, vk));
                Phase = AccountTransferPhase.Error;
                return;
            }

            var plan = await service.PlanAsync(export, reading.Token);
            reading.Token.ThrowIfCancellationRequested();
            ShowPlan(plan);
        }
        catch (OperationCanceledException) when (reading.IsCancellationRequested)
        {
            Reset();
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not read an account export.");
            SetMessage(() => Strings.Transfer_ReadFailed);
            Phase = AccountTransferPhase.Error;
        }
        finally
        {
            _reading = null;
            if (!(OtherSource != null || CanUseHistory || Phase == AccountTransferPhase.Preview && Plan?.Export.HasHistory == true))
                ReleaseChoice();
        }
    }

    internal void ShowPlan(AccountTransferPlan plan)
    {
        Plan = plan;
        Report = plan.Export.Skipped;
        Source = AccountTransferService.Source(plan.Export.Kind);
        _items.Clear();
        _tracks.Clear();
        _playlists.Clear();
        _albumChoices.Clear();
        Hearts = true;
        Wishlist = true;
        foreach (var item in plan.Items.Where(item => item.SelectedByDefault))
            _items.Add((item.Kind, item.Key));
        foreach (var list in plan.Playlists)
            SelectRows(list);
        Phase = AccountTransferPhase.Preview;
        OnPropertyChanged(nameof(Plan));
        UpdateSelection();
    }

    internal static bool IsEmptyCandidate(TransferPlaylistPlan list) => list.ExportTrackCount == 0 && list.IsNewOrRemoved;
    internal bool Selected(TransferTrackRow row) => _tracks.Contains((row.Playlist, row.Index));
    internal bool Selected(TransferItemRow row) => _items.Contains((row.Kind, row.Key));
    internal bool Selected(TransferPlaylistPlan list) => _playlists.Contains(list.Index);
    internal bool HasAlbumChoice(TransferItemRow row) => _albumChoices.ContainsKey(row.Key);

    internal void Toggle(TransferTrackRow row) => Toggle(_tracks, (row.Playlist, row.Index));
    internal void Toggle(TransferItemRow row) => Toggle(_items, (row.Kind, row.Key));
    internal void Toggle(TransferPlaylistPlan list) => Toggle(_playlists, list.Index);

    private void Toggle<T>(HashSet<T> set, T value)
    {
        if (!set.Remove(value))
            set.Add(value);
        UpdateSelection();
    }

    internal void ChooseAlbum(TransferItemRow row, long? id)
    {
        if (id is long choice)
        {
            _albumChoices[row.Key] = choice;
            _items.Add((row.Kind, row.Key));
        }
        else
        {
            _albumChoices.Remove(row.Key);
            _items.Remove((row.Kind, row.Key));
        }
        UpdateSelection();
    }

    internal bool ChoosePlaylist(TransferPlaylistPlan list, long id)
    {
        if (Plan?.ChoosePlaylist(list.Index, id) != true)
            return false;
        _tracks.RemoveWhere(row => row.Playlist == list.Index);
        _playlists.Remove(list.Index);
        SelectRows(list);
        UpdateSelection();
        return true;
    }

    private void SelectRows(TransferPlaylistPlan list)
    {
        if (list.RequiresAnswer)
            return;
        if (IsEmptyCandidate(list) && !list.WasRemoved || list.HasBindingChange)
            _playlists.Add(list.Index);
        foreach (var row in list.Rows().Where(row => row.State == TransferRowState.New))
            _tracks.Add((row.Playlist, row.Index));
    }

    internal void AnswerTrack(PlannedPair pair, bool answer)
    {
        pair.Answer = answer;
        OnPropertyChanged(nameof(Plan));
    }

    internal async Task ApplyAsync()
    {
        if (!CanApply || Plan is not { } plan)
            return;
        var selection = new TransferSelection(_tracks, _playlists, _items, _albumChoices, new(Hearts, Wishlist));
        Phase = AccountTransferPhase.Applying;
        try
        {
            Result = await service.ApplyAsync(plan, selection);
            if (Result is null)
            {
                ShowPlan(await service.PlanAsync(plan.Export));
                return;
            }
            ReleaseChoice();
            Phase = AccountTransferPhase.Result;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not finish an account transfer.");
            SetMessage(() => Strings.Transfer_ApplyFailed);
            Phase = AccountTransferPhase.Error;
        }
    }

    internal Task SwitchSourceAsync()
    {
        if (OtherSource is not { } source || Choice is not { } choice)
            return Task.CompletedTask;
        Source = source;
        return ReadAsync(choice);
    }

    internal async Task FindMissingAsync()
    {
        if (downloads == null || Result is not { } result || SearchNote == HistoryImportTexts.SearchingCopy)
            return;
        SearchNote = HistoryImportTexts.SearchingCopy;
        try
        {
            await downloads.FindTransferAsync(result.Batch);
            if (Result == result)
                SearchNote = HistoryImportTexts.SearchResults;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not find transfer wishes.");
            if (Result == result)
                SearchNote = HistoryImportTexts.SearchFailed;
        }
    }

    internal async Task<TransferRemoval?> PreviewRemovalAsync(string batch)
    {
        try
        {
            return await service.PreviewRemovalAsync(batch);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not read the effects of removing an account transfer.");
            SetMessage(() => Strings.Transfer_RemovalPreviewFailed);
            return null;
        }
    }

    internal async Task RemoveAsync(string batch)
    {
        try
        {
            await service.RemoveAsync(batch);
            await LoadPastAsync();
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not remove an account transfer.");
            SetMessage(() => Strings.Transfer_RemoveFailed);
        }
    }

    internal void DismissInterrupted()
    {
        service.DismissInterrupted();
        Interrupted = false;
    }

    internal HistoryImportRef TakeHistory()
    {
        var choice = Choice;
        Choice = null;
        return new(choice?.Path, choice?.DeleteAfterRead ?? false, choice?.DisplayName);
    }

    internal void Cancel()
    {
        if (_reading is not null)
            _reading.Cancel();
        else
            Reset();
    }

    internal void Reset()
    {
        Plan = null;
        Source = _initialSource;
        Result = null;
        OtherSource = null;
        Report = null;
        SetMessage(null);
        Phase = AccountTransferPhase.Intro;
    }

    internal void DiscardHistory(HistoryImportRef target)
    {
        if (target.DeleteAfterRead && target.Path is { } path)
        {
            Choice = new(target.DisplayName ?? "", path, DeleteAfterRead: true);
            ReleaseChoice();
        }
    }

    internal void ReleaseChoice()
    {
        var choice = Choice;
        Choice = null;
        if (choice?.DeleteAfterRead != true)
            return;
        try
        {
            files.Delete(choice.Path);
        }
        catch (IOException exception)
        {
            logger.LogWarning(exception, "Could not remove the temporary export copy.");
        }
    }

    partial void OnPhaseChanged(AccountTransferPhase value) => OnPropertyChanged(nameof(CanApply));

    private void UpdateSelection()
    {
        OnPropertyChanged(nameof(SelectionCount));
        OnPropertyChanged(nameof(Questions));
        OnPropertyChanged(nameof(CanApply));
    }
}
