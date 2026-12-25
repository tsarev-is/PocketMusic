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
/// The answers to the current track in the menu of «Сейчас играет».
/// </summary>
public sealed partial class NowPlayingViewModel
{
    private (long Entry, long Track)? _answered;
    private int _answerRead;
    private ReactionTargets? _targets;
    private TasteReaction? _given;

    internal RecommendationActions? Recommendations { get; }

    /// <summary>
    /// «Исключить исполнителя» and «Не рекомендовать такое» of the current track. They are read with the track, so that the menu opens at once.
    /// </summary>
    /// <param name="host">
    /// Where the choice between several artists opens.
    /// </param>
    /// <param name="returnTo">
    /// Takes the focus when the choice closes.
    /// </param>
    /// <returns>
    /// The items; none while nothing of a list plays.
    /// </returns>
    internal IReadOnlyList<MenuAction> AnswerItems(SheetHost host, Control returnTo) =>
        Recommendations is { } recommendations && _answered is { } key && _targets is { } targets
            ? recommendations.AnswerItems(host, key.Track, targets, _given, PlaybackSurfaces.NowPlaying, returnTo) : [];

    private void OnReactionsChanged() => UiThread.Run(ReadAnswers);

    private void ReadAnswers()
    {
        if (Recommendations is not { } recommendations || _answered is not { } key)
        {
            return;
        }

        // Two answers can follow each other faster than they are read: the reading that began last knows both.
        var read = ++_answerRead;
        recommendations.Run(async () =>
        {
            var given = await recommendations.Reactions.GivenAsync(key.Track);
            var targets = await recommendations.Reactions.TargetsAsync(key.Track);
            UiThread.Run(() =>
            {
                if (_answered == key && _answerRead == read)
                {
                    _given = given?.Reaction;
                    _targets = targets;
                }
            });
        });
    }

    private void BindAnswers()
    {
        var entry = Session.IsPreview || Session.State.Episode is not null ? null : Session.Queue.Current;
        (long, long)? key = entry is null ? null : (entry.EntryId, entry.TrackId);
        if (Recommendations is null || key == _answered)
        {
            return;
        }

        // The answers belong to the track: the ones of the previous track go at once.
        _answered = key;
        _given = null;
        _targets = null;
        ReadAnswers();
    }
}
