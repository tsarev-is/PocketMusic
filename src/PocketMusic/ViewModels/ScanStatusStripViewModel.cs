using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.ViewModels;

/// <summary>
/// The strip «Сканирование: N из ~M», shown while the scanner reads new or changed files; the screen reader hears only
/// its start and its end.
/// </summary>
public sealed partial class ScanStatusStripViewModel : ObservableObject, IDisposable
{
    private readonly IScanProgress _progress;
    private readonly IAccessibilityAnnouncer _announcer;
    private bool _announced;

    [ObservableProperty]
    private bool _isVisible;

    [ObservableProperty]
    private string _text = string.Empty;

    public ScanStatusStripViewModel(IScanProgress progress, IAccessibilityAnnouncer announcer)
    {
        _progress = progress;
        _announcer = announcer;
        _progress.Changed += OnChanged;
        _progress.Completed += OnCompleted;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _progress.Changed -= OnChanged;
        _progress.Completed -= OnCompleted;
    }

    private void OnChanged(object? sender, ScanProgressState state)
    {
        UiThread.Run(() => Show(state));
    }

    private void OnCompleted(object? sender, ScanResult result)
    {
        UiThread.Run(() =>
        {
            IsVisible = false;
            if (!_announced)
            {
                return;
            }

            // Reset on every outcome; only a scan that ran to its end reports what it added.
            _announced = false;
            if (result.SkipReason == ScanSkipReason.None)
            {
                _announcer.Announce(ScanFinished(result.AddedTracks));
            }
        });
    }

    private void Show(ScanProgressState state)
    {
        if (state.Phase != ScanPhase.Reading)
        {
            IsVisible = false;
            return;
        }

        Text = string.Format(Strings.ProgressOfEstimate, Strings.Scan, RuNumber.Format(state.Processed), RuNumber.Format(state.Discovered));
        IsVisible = true;
        if (!_announced)
        {
            _announced = true;
            _announcer.Announce(Strings.LibraryScanStarted);
        }
    }

    /// <summary>
    /// «Сканирование завершено, добавлено 12 треков»: the participle agrees with the count like the noun does.
    /// </summary>
    private static string ScanFinished(int addedTracks)
    {
        var phrase = new RuPlural(Strings.LibraryScanFinishedOne, Strings.LibraryScanFinishedMany, Strings.LibraryScanFinishedMany);
        return string.Format(phrase.Form(addedTracks), RuPlural.Track.Count(addedTracks));
    }
}
