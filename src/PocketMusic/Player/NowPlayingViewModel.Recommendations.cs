using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Recommendations;
using PocketMusic.ViewModels;

namespace PocketMusic.Player;

/// <summary>
/// «Почему?» and «Сессия не учитывается» of «Сейчас играет».
/// </summary>
public sealed partial class NowPlayingViewModel
{
    private (long Entry, long Track)? _whyEntry;
    private string _whySurface = PlaybackSurfaces.NowPlaying;

    /// <summary>
    /// The reason the app chose the current track, or <see langword="null"/> when the owner chose it.
    /// </summary>
    [ObservableProperty]
    private Explanation? _why;

    internal RecommendationActions? Recommendations { get; }

    /// <summary>
    /// Whether this session does not change the taste.
    /// </summary>
    public bool IsSessionExcluded => Recommendations?.Session.IsActive == true;

    /// <summary>
    /// Opens «Почему этот трек» of the current track.
    /// </summary>
    internal void ShowWhy(SheetHost host, Control returnTo)
    {
        if (Why is { } reason && Session.Queue.Current is { } current && Recommendations is { } recommendations)
        {
            recommendations.Run(() => recommendations.ShowWhyAsync(host, current.TrackId, reason, _whySurface, returnTo, OpenFromWhy));
        }
    }

    /// <summary>
    /// Opens «Почему этот трек» of a track in the queue.
    /// </summary>
    internal void ShowWhy(SheetHost host, QueueEntry entry, Control returnTo)
    {
        if (Recommendations is { } recommendations)
        {
            recommendations.Run(async () =>
            {
                if (await recommendations.WhyAsync(entry) is { } why)
                {
                    await recommendations.ShowWhyAsync(host, entry.TrackId, why.Reason, why.Surface, returnTo, OpenFromWhy);
                }
            });
        }
    }

    private void OpenFromWhy(Shell.NavRef target) => _navigator.Open(target);

    private void OnExcludedChanged() => UiThread.Run(() => OnPropertyChanged(nameof(IsSessionExcluded)));

    private void BindWhy()
    {
        var entry = Session.IsPreview || Session.State.Episode is not null ? null : Session.Queue.Current;
        (long, long)? key = entry is null ? null : (entry.EntryId, entry.TrackId);
        if (Recommendations is not { } recommendations || key == _whyEntry)
        {
            return;
        }

        // The button belongs to the track: the one of the previous track goes at once.
        _whyEntry = key;
        Why = null;
        if (entry is null)
        {
            return;
        }

        recommendations.Run(async () =>
        {
            var why = await recommendations.WhyAsync(entry);
            UiThread.Run(() =>
            {
                if (_whyEntry == key && why is { } found)
                {
                    _whySurface = found.Surface;
                    Why = found.Reason;
                }
            });
        });
    }
}
