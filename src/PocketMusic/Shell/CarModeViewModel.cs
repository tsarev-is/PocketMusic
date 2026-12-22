using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Car;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Library;
using PocketMusic.Player;

namespace PocketMusic.Shell;

internal sealed record CarPin(string Title, bool Shuffle, NavRef Target);

/// <summary>
/// Reuses the current player, radio and library actions. Opening this screen never sends a playback command.
/// </summary>
public sealed class CarModeViewModel(CarModeController controller, NowPlayingViewModel player,
    LibraryActions library, IHaptics haptics, ResumePointRepository resumePoints, ILogger<CarModeViewModel> logger) : ObservableObject
{
    private int _generation;
    private int _tileTrackLoad;
    private long? _recentTrack;
    private long? _lastRadioTrack;
    internal CarModeController Controller => controller;
    internal NowPlayingViewModel Player => player;
    internal IReadOnlyList<CarPin> Pins { get; private set; } = [];
    internal long? ContinueTrack => player.Session.Queue.Current?.TrackId ?? _recentTrack;

    internal long? RadioTrack
    {
        get
        {
            var queue = player.Session.Queue;
            if (RadioSeed.Of(queue.Source) == RadioSeed.MyRadio && queue.Current is { } entry)
                _lastRadioTrack = entry.TrackId;
            return _lastRadioTrack;
        }
    }

    internal async Task LoadTileTracksAsync()
    {
        var load = ++_tileTrackLoad;
        var radioBeforeRead = _lastRadioTrack;
        var recent = ReadTileArtworkAsync(async () => (await library.Resume.GetRecentAsync(1)).FirstOrDefault(), "Continue resume point");
        var radio = ReadTileArtworkAsync(() => resumePoints.GetAsync(ResumeObjectType.MyRadio, RadioSeed.MyRadio.Id), "My Radio resume point");
        await Task.WhenAll(recent, radio);
        if (load != _tileTrackLoad) return;
        _recentTrack = (await recent)?.TrackId;
        var point = await radio;
        if (_lastRadioTrack == radioBeforeRead && point is not null) _lastRadioTrack = point.TrackId;
        OnPropertyChanged(nameof(ContinueTrack));
    }

    internal Task<Bitmap?> LoadTileCoverAsync(long trackId) => ReadTileArtworkAsync(async () =>
    {
        var track = (await library.Artwork.GetTracksAsync([trackId])).GetValueOrDefault(trackId);
        return track?.ArtworkHash is { } hash ? await library.Artwork.LoadCoverAsync(hash, ThumbnailSizes.Small) : null;
    }, "tile cover");

    private async Task<T?> ReadTileArtworkAsync<T>(Func<Task<T?>> read, string item) where T : class
    {
        try
        {
            return await read();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogDebug(exception, "Could not read car mode {Item}.", item);
            return null;
        }
    }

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
        else if ((await library.Resume.GetRecentAsync(1)).FirstOrDefault() is not { } item || !await library.Resume.ResumeAsync(item.Target))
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
