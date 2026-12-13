using Microsoft.Extensions.Logging;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Facets;
using PocketMusic.DesignSystem;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Editions;

/// <summary>
/// Starts «Моё радио», a radio of a track, an artist, an album or a playlist, and «Умное перемешивание» from any screen, and says when
/// there is nothing to play.
/// </summary>
public sealed class RadioActions : IDisposable
{
    private readonly EndlessQueue _endless;
    private readonly SnackbarQueue _messages;
    private readonly ILogger<RadioActions> _logger;

    /// <summary>
    /// Creates the actions.
    /// </summary>
    /// <param name="endless">
    /// The queue that does not end.
    /// </param>
    /// <param name="messages">
    /// The snackbar.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    public RadioActions(EndlessQueue endless, SnackbarQueue messages, ILogger<RadioActions> logger)
    {
        _endless = endless;
        _messages = messages;
        _logger = logger;
        endless.Ended += OnEnded;
    }

    /// <inheritdoc />
    public void Dispose() => _endless.Ended -= OnEnded;

    /// <summary>
    /// Starts «Моё радио».
    /// </summary>
    internal void StartMine() => Run(() => StartAsync(RadioSeed.MyRadio, EditionTexts.MyRadio));

    /// <summary>
    /// Starts a radio.
    /// </summary>
    /// <param name="seed">
    /// What it starts from.
    /// </param>
    /// <param name="title">
    /// Its name in «Играет из».
    /// </param>
    /// <returns>
    /// Whether it plays.
    /// </returns>
    internal async Task<bool> StartAsync(RadioSeed seed, string title)
    {
        var outcome = await _endless.PlayAsync(seed, title);
        if (outcome != RecommendationOutcome.Ready)
        {
            Say(EditionTexts.NoRadio(outcome, seed));
        }

        return outcome == RecommendationOutcome.Ready;
    }

    /// <summary>
    /// Plays a list in a random order with fitting tracks of the collection between its own.
    /// </summary>
    /// <param name="source">
    /// The list.
    /// </param>
    /// <param name="trackIds">
    /// Its tracks with files.
    /// </param>
    /// <returns>
    /// A task that completes when the queue is installed.
    /// </returns>
    internal async Task SmartShuffleAsync(QueueSource source, IReadOnlyList<long> trackIds)
    {
        if (trackIds.Count > 0 && await _endless.PlaySmartShuffleAsync(source, trackIds) == 0)
        {
            // The list plays shuffled all the same.
            Say(EditionTexts.NothingSimilar);
        }
    }

    /// <summary>
    /// Starts «Моё радио» of one mood.
    /// </summary>
    /// <param name="mood">
    /// The mood.
    /// </param>
    /// <returns>
    /// Whether it plays; the snackbar says why not.
    /// </returns>
    internal async Task<bool> StartMoodAsync(RadioMood mood)
    {
        var started = false;
        await RunAsync(async () => started = await StartAsync(RadioSeed.Of(mood), EditionTexts.MoodRadio(mood)));
        return started;
    }

    /// <summary>
    /// Takes the mood off «Моё радио»; the track that sounds goes on.
    /// </summary>
    /// <returns>
    /// Whether the player took it; the snackbar says when it did not.
    /// </returns>
    internal async Task<bool> ClearMoodAsync()
    {
        var cleared = false;
        await RunAsync(async () =>
        {
            cleared = await _endless.ClearMoodAsync(EditionTexts.MyRadio);
            if (!cleared)
            {
                Say(EditionTexts.Failed);
            }
        });
        return cleared;
    }

    internal void Run(Func<Task> work) => _ = RunAsync(work);

    private async Task RunAsync(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "A radio could not be started.");
            Say(EditionTexts.Failed);
        }
    }

    private void OnEnded() => Say(EditionTexts.RadioEnded);

    private void Say(string text) => UiThread.Run(() => _messages.Show(new(text)));
}
