using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Recommendations;
using PocketMusic.ViewModels;

namespace PocketMusic.Player;

/// <summary>
/// The thumbs, «Почему этот трек» and «Сессия не учитывается» of «Сейчас играет».
/// </summary>
public sealed partial class NowPlayingViewModel
{
    private (long Entry, long Track)? _whyEntry;
    private bool _reacting;
    private int _reactionRead;
    private string _whySurface = PlaybackSurfaces.NowPlaying;
    private ReactionTargets? _targets;

    /// <summary>
    /// The reason the app chose the current track, or <see langword="null"/> when the owner chose it.
    /// </summary>
    [ObservableProperty]
    private Explanation? _why;

    /// <summary>
    /// Whether the current track has thumbs: the app chose it, or it is not in the collection yet.
    /// </summary>
    [ObservableProperty]
    private bool _canReact;

    /// <summary>
    /// Whether <see cref="CanReact"/> is the last word about the current track: why it plays is read a moment after it has begun.
    /// </summary>
    [ObservableProperty]
    private bool _isReactKnown = true;

    /// <summary>
    /// The answer the owner gave to the current track: more or less like it, or <see langword="null"/>.
    /// </summary>
    [ObservableProperty]
    private TasteReaction? _reaction;

    internal RecommendationActions? Recommendations { get; }

    /// <summary>
    /// A thumb of the current track: the answer is written, or taken back when it was given before.
    /// </summary>
    /// <param name="reaction">
    /// The thumb.
    /// </param>
    /// <param name="host">
    /// Where the choice of the artist to exclude opens after a thumb down.
    /// </param>
    internal void React(TasteReaction reaction, SheetHost? host = null)
    {
        // A second touch before the first is written would not see it and would write another answer.
        if (_reacting || !CanReact || Session.Queue.Current is not { } current || Recommendations is not { } recommendations)
        {
            return;
        }

        _reacting = true;
        recommendations.Run(async () =>
        {
            try
            {
                await recommendations.ToggleAsync(current, reaction, _whySurface, host);
            }
            finally
            {
                _reacting = false;
            }
        });
    }

    private void OnReactionsChanged() => UiThread.Run(ReadReaction);

    private void ReadReaction()
    {
        if (Recommendations is not { } recommendations || _whyEntry is not { } key)
        {
            return;
        }

        // Two answers can follow each other faster than they are read: the reading that began last knows both.
        var read = ++_reactionRead;
        recommendations.Run(async () =>
        {
            var given = await recommendations.Reactions.GivenAsync(key.Track);
            var targets = await recommendations.Reactions.TargetsAsync(key.Track);
            UiThread.Run(() =>
            {
                if (_whyEntry == key && _reactionRead == read)
                {
                    Reaction = given?.Reaction;
                    _targets = targets;
                }
            });
        });
    }

    /// <summary>
    /// «Исключить исполнителя» and «Вернуть исполнителя» of the current track. They are read with the track, so that the menu opens at once.
    /// </summary>
    /// <param name="host">
    /// Where the choice between several artists opens.
    /// </param>
    /// <param name="returnTo">
    /// Takes the focus when the choice closes.
    /// </param>
    /// <returns>
    /// The items; none for a track without a known artist.
    /// </returns>
    internal IReadOnlyList<MenuAction> ArtistItems(SheetHost host, Control returnTo) =>
        Recommendations is { } recommendations && _whyEntry is { } key && _targets is { } targets
            ? recommendations.ArtistItems(host, key.Track, targets, PlaybackSurfaces.NowPlaying, returnTo) : [];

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
        _whySurface = PlaybackSurfaces.NowPlaying;
        CanReact = entry is not null && (NetworkTrackIds.IsNetwork(entry.TrackId) || Session.Queue.IsOffer(entry));
        Reaction = null;
        _targets = null;
        IsReactKnown = entry is null || CanReact;
        if (entry is null)
        {
            return;
        }

        ReadReaction();

        recommendations.Run(async () =>
        {
            (Explanation Reason, string Surface)? why = null;
            try
            {
                why = await recommendations.WhyAsync(entry);
            }
            finally
            {
                UiThread.Run(() =>
                {
                    if (_whyEntry != key)
                    {
                        return;
                    }

                    if (why is { } found)
                    {
                        _whySurface = found.Surface;
                        Why = found.Reason;
                        CanReact = true;
                    }

                    IsReactKnown = true;
                });
            }
        });
    }
}
