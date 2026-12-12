using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Car;
using PocketMusic.Library;
using PocketMusic.Player;

namespace PocketMusic.Shell;

internal sealed record CarPin(string Title, bool Shuffle, NavRef Target);

/// <summary>
/// Reuses the current player, radio and library actions. Opening this screen never sends a playback command.
/// </summary>
public sealed class CarModeViewModel(CarModeController controller, NowPlayingViewModel player,
    LibraryActions library, IHaptics haptics) : ObservableObject
{
    private int _generation;
    internal CarModeController Controller => controller;
    internal NowPlayingViewModel Player => player;
    internal IReadOnlyList<CarPin> Pins { get; private set; } = [];

    internal void LoadPins()
    {
        var generation = ++_generation;
        Pins = [];
        OnPropertyChanged(nameof(Pins));
        library.Run(async () =>
        {
            await library.Ready;
            var tiles = new List<CarPin>();
            foreach (var pin in (await library.Pins.ReadAsync()).Take(4))
            {
                var target = LibraryActions.NavTargetOf(pin.Target);
                if (await library.ObjectAsync(target) is { } row)
                    tiles.Add(new(row.Title, pin.Action == "shuffle", target));
            }
            if (_generation != generation || tiles.Count == 0) return;
            Pins = tiles;
            OnPropertyChanged(nameof(Pins));
        });
    }

    internal void Play(CarPin pin) => library.Run(async () =>
    {
        if (!await library.PlayAsync(LibraryScreenModel.Contents(pin.Target), pin.Title, shuffle: pin.Shuffle,
                order: pin.Shuffle ? QueueOrder.Owner : QueueOrder.AsListed))
            library.Notice(CarTexts.Unavailable);
    });

    internal void Continue() => library.Run(async () =>
    {
        if (player.Session.HasCurrent)
            await player.Session.Playback.Play();
        else if ((await library.Resume.GetRecentAsync()).FirstOrDefault() is not { } item || !await library.Resume.ResumeAsync(item.Target))
            library.Notice(CarTexts.Unavailable);
    });

    internal void Radio() => library.Radio?.StartMine();

    internal void ToggleFavorite()
    {
        // The shared favorite action already confirms additions.
        if (player.Favorite.IsFavorite) haptics.Perform(Haptic.Confirm);
        library.Run(player.Favorite.ToggleAsync);
    }

    internal void Confirm(Action action)
    {
        haptics.Perform(Haptic.Confirm);
        action();
    }

    internal void Exit() => Confirm(controller.Exit);
}
