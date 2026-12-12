using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Resources;

namespace PocketMusic.Imports;

public sealed partial class TransferredArtistsViewModel(AccountTransferService transfers, ArtistFollows follows,
    ILogger<TransferredArtistsViewModel> logger) : ObservableObject
{
    private readonly HashSet<(string Source, string Key)> _pendingFollows = [];
    internal IReadOnlySet<(string Source, string Key)> PendingFollows => _pendingFollows;
    public ObservableCollection<TransferredArtist> Rows { get; } = [];
    [ObservableProperty] private bool _loading = true;
    [ObservableProperty] private string _message = "";
    private int _revision;

    internal async Task LoadAsync()
    {
        var revision = ++_revision;
        Loading = Rows.Count == 0;
        Message = "";
        try
        {
            // Populate the shared buttons from one local read, including subscriptions made outside this list.
            if (!follows.Loaded)
                await follows.LoadAsync();
            var rows = await transfers.ArtistsAsync();
            if (revision == _revision)
                Apply(rows);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not read transferred artists.");
            if (revision == _revision)
                Message = Strings.Transfer_ListFailed;
        }
        finally
        {
            if (revision == _revision)
                Loading = false;
        }
    }

    private int IndexOf(TransferredArtist artist, int start = 0)
    {
        for (var i = start; i < Rows.Count; i++)
            if (Rows[i].Identity == artist.Identity)
                return i;
        return -1;
    }

    private void Apply(IReadOnlyList<TransferredArtist> next)
    {
        // Preserve the controls of unchanged rows across navigation and undo.
        var keys = next.Select(row => row.Identity).ToHashSet();
        for (var i = Rows.Count - 1; i >= 0; i--)
            if (!keys.Contains(Rows[i].Identity))
                Rows.RemoveAt(i);

        for (var i = 0; i < next.Count; i++)
        {
            var position = IndexOf(next[i], i);
            if (position < 0)
                Rows.Insert(i, next[i]);
            else
            {
                if (position != i)
                    Rows.Move(position, i);
                if (Rows[i] != next[i])
                    Rows[i] = next[i];
            }
        }
        OnPropertyChanged(nameof(Rows));
    }

    internal async Task<LibraryUndo> RemoveAsync(TransferredArtist artist)
    {
        var undo = await transfers.RemoveArtistAsync(artist.Source, artist.Key);
        ++_revision;
        var index = IndexOf(artist);
        if (index >= 0)
            Rows.RemoveAt(index);
        OnPropertyChanged(nameof(Rows));
        return new LibraryUndo(async () =>
        {
            using (undo)
                await undo.UndoAsync();
            await LoadAsync();
        }, undo.Dispose);
    }

    internal async Task RunFollowAsync(TransferredArtist artist, Func<Task> follow)
    {
        if (!_pendingFollows.Add(artist.Identity))
            return;
        OnPropertyChanged(nameof(PendingFollows));
        Message = "";
        try
        {
            await follow();
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not follow the transferred artist.");
            Message = Strings.Transfer_FollowFailed;
        }
        finally
        {
            _pendingFollows.Remove(artist.Identity);
            OnPropertyChanged(nameof(PendingFollows));
        }
    }

    internal Task<bool> HasDisclosureAsync() => transfers.HasFollowDisclosureAsync();

    internal async Task RecordFollowAsync(TransferredArtist artist, FollowedArtist followed)
    {
        try
        {
            await transfers.RecordFollowAsync(artist, followed.Id);
            // Keep the position in a long list and retain the chosen identity after an unfollow.
            var index = IndexOf(artist);
            if (index >= 0)
            {
                var current = Rows[index];
                Rows[index] = current with { Target = current.Target with { LocalId = followed.Id, Mbid = followed.Mbid } };
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not link the subscription to the transferred artist.");
            Message = Strings.Transfer_UpdateFailed;
        }
    }
}
