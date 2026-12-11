using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Sources.Imports;

namespace PocketMusic.Imports;

public sealed partial class TransferredArtistsViewModel(AccountTransferService transfers,
    ILogger<TransferredArtistsViewModel> logger, TransferredArtistFollow? follows = null) : ObservableObject
{
    [ObservableProperty] private string _source = "spotify";
    [ObservableProperty] private IReadOnlyList<TransferredArtist> _rows = [];
    [ObservableProperty] private bool _loading = true;
    [ObservableProperty] private string _message = "";
    private int _revision;

    internal bool CanFollow => follows is not null;

    internal async Task LoadAsync(string? source)
    {
        var revision = ++_revision;
        Loading = true;
        Message = "";
        try
        {
            var selected = source ?? "spotify";
            var rows = await transfers.ArtistsAsync(selected);
            if (source is null && rows.Count == 0)
            {
                var takeout = await transfers.ArtistsAsync("youtube_music");
                if (takeout.Count > 0)
                {
                    selected = "youtube_music";
                    rows = takeout;
                }
            }

            if (revision == _revision)
            {
                Source = selected;
                Rows = rows;
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not read transferred artists.");
            if (revision == _revision)
                Message = "Не удалось открыть список";
        }
        finally
        {
            if (revision == _revision)
                Loading = false;
        }
    }

    internal async Task<LibraryUndo> RemoveAsync(string source, TransferredArtist artist)
    {
        var undo = await transfers.RemoveArtistAsync(source, artist.Key);
        await LoadAsync(Source);
        return new LibraryUndo(async () =>
        {
            using (undo)
                await undo.UndoAsync();
            await LoadAsync(Source);
        }, undo.Dispose);
    }

    internal Task<bool> HasConsentAsync() => follows?.HasConsentAsync() ?? Task.FromResult(false);

    internal async Task<IReadOnlyList<MbArtist>?> FindAsync(TransferredArtist artist)
    {
        try
        {
            return follows is null ? null : await follows.FindAsync(artist);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not look up the selected artist.");
            Message = "Не удалось найти исполнителя · Попробуйте ещё раз";
            return null;
        }
    }

    internal async Task FollowAsync(string source, TransferredArtist artist, MbArtist? choice)
    {
        try
        {
            if (follows is not null)
            {
                await follows.FollowAsync(source, artist, choice);
                await LoadAsync(Source);
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not save an artist follow.");
            Message = "Не удалось подписаться";
        }
    }
}
