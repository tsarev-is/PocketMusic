using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Facets;
using PocketMusic.Editions;
using PocketMusic.Settings;
using PocketMusic.ViewModels;

namespace PocketMusic.Home;

/// <summary>
/// The moods of «Моё радио» on «Главная» and on the page of the radio: which can be offered, and which one plays.
/// </summary>
/// <param name="catalog">
/// The moods that have tracks.
/// </param>
/// <param name="radio">
/// Starts the radio.
/// </param>
/// <param name="playback">
/// The queue tells the mood that plays.
/// </param>
/// <param name="clock">
/// The clock of the refresh.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
public sealed class MoodChipsViewModel(MoodCatalog catalog, RadioActions radio, IPlaybackService playback, TimeProvider clock, ILogger<MoodChipsViewModel> logger) : ObservableObject
{
    // The player answers at once; this only ends the wait for an answer that does not come.
    private static readonly TimeSpan Answer = TimeSpan.FromSeconds(2);

    private readonly SettingsRefreshDelay _refresh = new(clock);
    private Task _touches = Task.CompletedTask;
    private bool _loaded, _expected;
    private int _request;

    /// <summary>
    /// The moods that can be offered, in their order.
    /// </summary>
    public IReadOnlyList<RadioMood> Available { get; private set; } = [];

    /// <summary>
    /// The mood «Моё радио» plays now.
    /// </summary>
    public RadioMood? Selected { get; private set; }

    /// <summary>
    /// Whether the row has a place on the screen: until the moods are read only when there is a model, so that nothing jumps when they come.
    /// </summary>
    public bool HasRow => _loaded ? Available.Count > 0 : _expected;

    internal void StartObserving()
    {
        catalog.Changed += OnCatalogChanged;
        playback.StateChanged += OnState;
        _expected = !_loaded && catalog.HasModel;
        Selected = Current;
        OnPropertyChanged(string.Empty);
        _ = LoadAsync();
    }

    internal void StopObserving()
    {
        catalog.Changed -= OnCatalogChanged;
        playback.StateChanged -= OnState;
        _refresh.Cancel();
    }

    /// <summary>
    /// A touch on a chip: starts the radio of the mood, or takes the mood off when it plays. Touches are answered one after another, each by what
    /// the player does then, and after every one the chips show what plays, whatever they showed at the touch.
    /// </summary>
    /// <param name="mood">
    /// The mood.
    /// </param>
    /// <returns>
    /// A task that completes when the player knows.
    /// </returns>
    internal Task ToggleAsync(RadioMood mood) => _touches = ToggleAsync(_touches, mood);

    private async Task ToggleAsync(Task before, RadioMood mood)
    {
        await before;
        var clear = Current == mood;
        if (clear ? await radio.ClearMoodAsync() : await radio.StartMoodAsync(mood))
        {
            await ShownAsync(clear ? null : mood);
        }

        UiThread.Run(Reconcile);
    }

    // The command is done before its state arrives here: the next touch must not be judged by the old one.
    private async Task ShownAsync(RadioMood? mood)
    {
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Look(object? sender, PlaybackState state)
        {
            if (Current == mood)
            {
                shown.TrySetResult();
            }
        }

        playback.StateChanged += Look;
        try
        {
            Look(null, playback.State);
            await shown.Task.WaitAsync(Answer, clock);
        }
        catch (TimeoutException)
        {
            // Something else plays by now: the chips show that.
        }
        finally
        {
            playback.StateChanged -= Look;
        }
    }

    private void Reconcile()
    {
        Selected = Current;
        OnPropertyChanged(nameof(Selected));
    }

    internal async Task LoadAsync()
    {
        var request = Interlocked.Increment(ref _request);
        IReadOnlyList<RadioMood> moods = [];
        try
        {
            moods = await catalog.AvailableAsync();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The moods of the radio could not be read.");
        }

        UiThread.Run(() =>
        {
            if (request != Volatile.Read(ref _request))
            {
                return;
            }

            (_loaded, Available) = (true, moods);
            OnPropertyChanged(nameof(Available));
        });
    }

    private RadioMood? Current => MoodOf(playback.State);

    // While a station plays, the radio of the mood only waits under it.
    private static RadioMood? MoodOf(PlaybackState state) => state.Radio is null ? RadioSeed.Of(state.Queue.Source)?.Mood : null;

    private void OnCatalogChanged() => UiThread.Run(() => _refresh.Schedule(() => _ = LoadAsync()));

    private void OnState(object? sender, PlaybackState state)
    {
        if (MoodOf(state) != Selected)
        {
            UiThread.Run(Reconcile);
        }
    }
}
