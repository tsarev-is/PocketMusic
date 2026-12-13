using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Upgrades;
using PocketMusic.ViewModels;

namespace PocketMusic.Upgrades;

/// <summary>
/// «Проба улучшений»: the list the owner confirms, the separate consent, the progress and the report.
/// </summary>
public sealed partial class UpgradePilotViewModel(UpgradePilot pilot, ILogger<UpgradePilotViewModel> logger) : ObservableObject
{
    private readonly HashSet<long> _chosen = [];
    private bool _editing;

    /// <summary>
    /// Where the pilot stands, once it is read.
    /// </summary>
    [ObservableProperty]
    public partial PilotStatus? Status { get; private set; }

    /// <summary>
    /// The tracks below the target, while the owner chooses.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlyList<PilotCandidate> Candidates { get; private set; } = [];

    /// <summary>
    /// Whether the list is being chosen.
    /// </summary>
    [ObservableProperty]
    public partial bool Choosing { get; private set; }

    /// <summary>
    /// The line of the choice: the tracks and their traffic.
    /// </summary>
    [ObservableProperty]
    public partial string Chosen { get; private set; } = "";

    /// <summary>
    /// Whether an action runs.
    /// </summary>
    [ObservableProperty]
    public partial bool Busy { get; private set; }

    /// <summary>
    /// Whether the last action failed.
    /// </summary>
    [ObservableProperty]
    public partial bool Failed { get; private set; }

    /// <summary>
    /// Whether anything is chosen.
    /// </summary>
    public bool CanConfirm => _chosen.Count > 0 && !Busy;

    internal bool IsChosen(long trackId) => _chosen.Contains(trackId);

    internal void Choose(long trackId, bool chosen)
    {
        if (chosen ? _chosen.Add(trackId) : _chosen.Remove(trackId))
            Summarize();
    }

    internal void StartObserving()
    {
        pilot.Changed += OnChanged;
        _ = RefreshAsync();
    }

    internal void StopObserving() => pilot.Changed -= OnChanged;

    internal Task RefreshAsync() => RunAsync(async () =>
    {
        var status = await pilot.ReadStatusAsync().ConfigureAwait(false);
        var choosing = _editing || status.Stage == PilotStage.NoList;
        if (choosing && Candidates.Count == 0)
        {
            var candidates = await pilot.PreviewAsync().ConfigureAwait(false);
            UiThread.Run(() =>
            {
                _chosen.Clear();
                _chosen.UnionWith(candidates.Take(UpgradePilot.SuggestedTracks).Select(track => track.TrackId));
                Candidates = candidates;
                Summarize();
            });
        }

        UiThread.Run(() =>
        {
            Choosing = choosing;
            Status = status;
        });
    });

    /// <summary>
    /// «Подтвердить список»: nothing is requested until the consent.
    /// </summary>
    internal Task ConfirmAsync() => ActAsync(async () =>
    {
        await pilot.ConfirmAsync(Candidates.Where(track => _chosen.Contains(track.TrackId)).Select(track => track.TrackId).ToList()).ConfigureAwait(false);
        _editing = false;
    });

    /// <summary>
    /// «Изменить список» before the consent.
    /// </summary>
    internal Task ChangeListAsync()
    {
        _editing = true;
        Candidates = [];
        return RefreshAsync();
    }

    /// <summary>
    /// «Разрешить пробу» of the consent sheet.
    /// </summary>
    internal Task AllowAsync() => ActAsync(pilot.AllowAsync);

    /// <summary>
    /// «Остановить пробу».
    /// </summary>
    internal Task StopAsync() => ActAsync(pilot.StopAsync);

    /// <summary>
    /// «Закрыть итог».
    /// </summary>
    internal Task CloseAsync() => ActAsync(pilot.CloseAsync);

    private void Summarize()
    {
        Chosen = PocketMusic.Texts.UpgradeTexts.Chosen(_chosen.Count, Candidates.Where(track => _chosen.Contains(track.TrackId)).Sum(track => track.EstimatedBytes));
        OnPropertyChanged(nameof(CanConfirm));
    }

    private async Task ActAsync(Func<Task> action)
    {
        if (Busy)
            return;
        Busy = true;
        OnPropertyChanged(nameof(CanConfirm));
        try
        {
            await RunAsync(action).ConfigureAwait(false);
        }
        finally
        {
            UiThread.Run(() =>
            {
                Busy = false;
                OnPropertyChanged(nameof(CanConfirm));
            });
        }

        if (!Failed)
            await RefreshAsync().ConfigureAwait(false);
    }

    private async Task RunAsync(Func<Task> action)
    {
        var failed = false;
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The pilot of the upgrades could not be read or changed.");
            failed = true;
        }

        UiThread.Run(() => Failed = failed);
    }

    private void OnChanged() => _ = RefreshAsync();
}
