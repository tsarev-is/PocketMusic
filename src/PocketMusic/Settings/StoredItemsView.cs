using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.VisualTree;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Settings;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.ViewModels;

namespace PocketMusic.Settings;

/// <summary>
/// Loads either the trash or hidden items and runs their reversible and confirmed operations.
/// </summary>
public sealed class StoredItemsViewModel(IStorageSettings storage, ILibraryCommands commands, LibraryEvents library,
    SnackbarQueue messages, TimeProvider clock, ILogger<StoredItemsViewModel> logger) : ObservableObject
{
    private readonly SettingsRefreshDelay _libraryRefresh = new(clock);
    private int _request;
    private bool _observing;
    private bool _trash;

    internal SnackbarQueue Messages => messages;
    internal StoredItems? Items { get; private set; }

    internal void StartObserving(bool trash)
    {
        _trash = trash;
        _observing = true;
        library.Changed += LibraryChanged;
        _ = LoadAsync(trash);
    }

    internal void StopObserving()
    {
        _observing = false;
        library.Changed -= LibraryChanged;
        _libraryRefresh.Cancel();
    }

    internal async Task LoadAsync(bool trash)
    {
        _libraryRefresh.Cancel();
        var request = ++_request;
        await RunAsync(async () =>
        {
            var items = await storage.ReadItemsAsync(trash);
            if (request != _request) return;
            Items = items;
            OnPropertyChanged(nameof(Items));
        });
    }

    private void LibraryChanged(object? sender, LibraryChange change) => UiThread.Run(() =>
    {
        if (!_observing || change.Kind == LibraryChangeKind.Added) return;
        _libraryRefresh.Schedule(() => _ = LoadAsync(_trash));
    });

    internal int Remaining(DateTimeOffset? trashedAt)
    {
        var days = (int)TrashPurger.RetentionPeriod.TotalDays;
        if (trashedAt is not { } time) return days;
        return Math.Clamp(days - (int)Math.Floor((clock.GetUtcNow() - time).TotalDays), 0, days);
    }

    internal Task RestoreAsync(StoredTrack track) => ApplyWithUndoAsync(() => commands.RestoreTracksAsync([track.Id]),
        () => commands.UndoRestoreTrackAsync(track.Id, track.TrashedAt), Strings.SettingsRestored, true);

    internal Task UnhideTrackAsync(long id) => ApplyWithUndoAsync(() => commands.UnhideTracksAsync([id]),
        () => commands.HideTracksAsync([id]), Strings.SettingsReturned, false);

    internal Task UnhideAlbumAsync(long id) => ApplyWithUndoAsync(() => commands.UnhideReleaseAsync(id),
        () => commands.HideReleaseAsync(id), Strings.SettingsReturned, false);

    internal Task DeleteAsync(IReadOnlyList<long> ids) => RunAsync(async () =>
    {
        var result = await commands.PurgeNowAsync(ids);
        if (result.NoAccess || result.FailedTracks > 0) messages.Show(new(Strings.SettingsDeleteFailed));
        await LoadAsync(trash: true);
    });

    private Task ApplyWithUndoAsync(Func<Task> apply, Func<Task> undo, string text, bool trash) => RunAsync(async () =>
    {
        await apply();
        messages.Show(new(text, new UndoOperation(() => _ = RunAsync(async () =>
        {
            await undo();
            await LoadAsync(trash);
        }))));
        await LoadAsync(trash);
    });

    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "A stored library item could not be updated.");
            messages.Show(new(Strings.SettingsFailed));
        }
    }

    private sealed class UndoOperation(Action undo) : IUndoableOperation
    {
        public void Undo() => undo();
    }
}

/// <summary>
/// Presents the stored library items in a virtualized list.
/// </summary>
public sealed class StoredItemsView : UserControl
{
    private readonly StoredItemsViewModel _model;
    private readonly bool _trash;
    private readonly AvaloniaList<object> _rows = [];

    private enum RowKind
    {
        Empty,
        Tracks,
        Albums,
        EmptyTrash,
    }

    /// <summary>
    /// Creates the trash or hidden-items page.
    /// </summary>
    public StoredItemsView(StoredItemsViewModel model, bool trash)
    {
        _model = model;
        _trash = trash;
        var list = new ItemsControl
        {
            ItemsSource = _rows,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<object>((row, _) => MakeRow(row), supportsRecycling: false),
        };
        var scroll = new ScrollViewer { Content = list, Margin = new Thickness(16, 8, 16, 0) };
        Content = SettingsLayout.PageWithList(trash ? Strings.SettingsTrash : Strings.SettingsHidden, scroll);
        UpdateRows();
        AttachedToVisualTree += (_, _) =>
        {
            _model.PropertyChanged += ModelChanged;
            _model.StartObserving(_trash);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _model.PropertyChanged -= ModelChanged;
            _model.StopObserving();
        };
    }

    private void ModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StoredItemsViewModel.Items)) UpdateRows();
    }

    private void UpdateRows()
    {
        if (_model.Items is not { } items) return;
        var next = new List<object>(items.Tracks.Count + items.Albums.Count + 2);
        if (items.Tracks.Count + items.Albums.Count == 0) next.Add(RowKind.Empty);
        if (!_trash && items.Tracks.Count > 0) next.Add(RowKind.Tracks);
        next.AddRange(items.Tracks);
        if (items.Albums.Count > 0)
        {
            next.Add(RowKind.Albums);
            next.AddRange(items.Albums);
        }
        if (_trash && items.Tracks.Count > 0) next.Add(RowKind.EmptyTrash);

        var common = Math.Min(next.Count, _rows.Count);
        var prefix = 0;
        while (prefix < common && Equals(_rows[prefix], next[prefix])) prefix++;
        var suffix = 0;
        while (suffix < common - prefix && Equals(_rows[^(suffix + 1)], next[^(suffix + 1)])) suffix++;
        // Keep unchanged containers on either side of the edit, including their scroll and focus state.
        if (_rows.Count > prefix + suffix) _rows.RemoveRange(prefix, _rows.Count - prefix - suffix);
        if (next.Count > prefix + suffix) _rows.InsertRange(prefix, next.GetRange(prefix, next.Count - prefix - suffix));
    }

    private Control MakeRow(object? item) => item switch
    {
        StoredTrack track => TrackRow(track),
        HiddenAlbum album => AlbumRow(album),
        RowKind.Tracks => SettingsLayout.Heading(Strings.SettingsTracks, "Title2", 2),
        RowKind.Albums => SettingsLayout.Heading(Strings.SettingsAlbums, "Title2", 2),
        RowKind.EmptyTrash => SettingsLayout.Button(Strings.SettingsEmptyTrash, ConfirmEmptyTrash),
        RowKind.Empty when _trash => new EmptyState(Icons.Delete, Strings.SettingsTrashEmpty, Strings.SettingsTrashHint),
        _ => new EmptyState(Icons.Block, Strings.SettingsHiddenEmpty, Strings.SettingsHiddenHint),
    };

    private Control TrackRow(StoredTrack track)
    {
        Action? activate = _trash ? () => OpenTrackMenu(track) : null;
        var row = new SettingsRow(track.Title, activate: activate) { Description = track.Artist };
        if (_trash)
        {
            row.Value = string.Format(Strings.SettingsRemaining, RuPlural.Day.Count(_model.Remaining(track.TrashedAt)));
            row.SetAction(Ui.IconButton(Icons.MoreVert, $"{Strings.SettingsMore}, {track.Title}", () => OpenTrackMenu(track)));
            row.OnHold(() => OpenTrackMenu(track));
        }
        else
        {
            row.SetAction(SettingsLayout.Button(Strings.SettingsReturn, async () => await _model.UnhideTrackAsync(track.Id)));
        }
        return row;
    }

    private Control AlbumRow(HiddenAlbum album)
    {
        var row = new SettingsRow(album.Title) { Description = album.Artist };
        row.SetAction(SettingsLayout.Button(Strings.SettingsReturn, async () => await _model.UnhideAlbumAsync(album.Id)));
        return row;
    }

    private void ConfirmEmptyTrash()
    {
        if (_model.Items is { Tracks.Count: > 0 } items)
            ConfirmDelete(items.Tracks.Select(track => track.Id).ToArray());
    }

    private void OpenTrackMenu(StoredTrack track)
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host) return;
        host.Show(ActionMenu.Create(track.Title, track.Artist, null,
            [[new MenuAction(Strings.SettingsRestore, Icons.Check, () => { _ = _model.RestoreAsync(track); return null; })],
             [new MenuAction(Strings.SettingsDeleteNow, Icons.Delete, () => { ConfirmDelete([track.Id]); return null; }, IsDestructive: true)]],
            host, _model.Messages));
    }

    private void ConfirmDelete(IReadOnlyList<long> ids)
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host) return;
        var count = RuPlural.Track.Count(ids.Count);
        var confirm = SettingsLayout.Button(Strings.SettingsDelete, async () =>
        {
            if (host.TryCloseTop()) await _model.DeleteAsync(ids);
        }, "secondary");
        confirm.Role(Button.BackgroundProperty, "State.Error");
        if (confirm.Content is TextBlock label) label.Role(TextBlock.ForegroundProperty, "Bg.Base");
        var cancel = SettingsLayout.Button(Strings.SettingsCancel, () => host.TryCloseTop());
        var actions = new StackPanel { Children = { confirm, cancel } };
        host.Show(new BottomSheet(SettingsLayout.Heading(string.Format(Strings.SettingsDeleteQuestion, count)),
            SettingsLayout.Text(Strings.SettingsDeleteWarning), actions));
    }
}
