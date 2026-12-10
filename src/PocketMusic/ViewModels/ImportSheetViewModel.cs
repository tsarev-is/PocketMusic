using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Import;
using PocketMusic.Texts;

namespace PocketMusic.ViewModels;

/// <summary>
/// The «Импорт» sheet: every file of the imports with its state, «Повторить» for the ones that can be tried again and
/// «Очистить» for the finished ones.
/// </summary>
public sealed partial class ImportSheetViewModel : ObservableObject, IDisposable
{
    private readonly ImportProgressService _progress;
    private readonly ImportService _import;
    private readonly IImportNavigator _navigator;
    private readonly ILogger<ImportSheetViewModel> _logger;

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyCanExecuteChangedFor(nameof(ClearCommand))]
    private bool _hasRows;

    /// <summary>
    /// The most lines the sheet lists. An archive of two thousand tracks must not become two thousand controls; the lines that
    /// need the owner (failures, waiting files, files in work) come before the finished ones, and the rest is counted.
    /// </summary>
    public const int MaxRows = 200;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMore))]
    private string _moreText = string.Empty;

    private ImportSnapshot _snapshot = ImportSnapshot.Empty;

    public ImportSheetViewModel(ImportProgressService progress, ImportService import, IImportNavigator navigator, ILogger<ImportSheetViewModel> logger)
    {
        _progress = progress;
        _import = import;
        _navigator = navigator;
        _logger = logger;
        _progress.Changed += OnProgressChanged;
        Apply(_progress.Current);
    }

    /// <summary>
    /// The lines.
    /// </summary>
    public ObservableCollection<ImportRowViewModel> Rows { get; } = [];

    /// <summary>
    /// Whether there is nothing to list.
    /// </summary>
    public bool IsEmpty => !HasRows;

    /// <summary>
    /// The heading.
    /// </summary>
    public string Title => ImportTexts.SheetTitle;

    /// <summary>
    /// Text shown when the list is empty.
    /// </summary>
    public string EmptyText => ImportTexts.SheetEmpty;

    /// <summary>
    /// Whether the line «И ещё N» is shown.
    /// </summary>
    public bool HasMore => MoreText.Length > 0;

    /// <summary>
    /// Text of «Очистить».
    /// </summary>
    public string ClearText => ImportTexts.Clear;

    partial void OnIsOpenChanged(bool value)
    {
        if (!value)
        {
            // The lines are made when the sheet opens, and nothing of them is kept while it is closed.
            Rows.Clear();
            MoreText = string.Empty;
        }
    }

    /// <summary>
    /// Opens the sheet; the owner has looked at the failures, so the strip stops calling them out.
    /// </summary>
    /// <returns>
    /// A task that completes after the failures are marked as seen.
    /// </returns>
    public async Task OpenAsync()
    {
        UiThread.Run(() =>
        {
            IsOpen = true;
            Apply(_snapshot);
        });
        try
        {
            await _progress.MarkErrorsSeenAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The import failures could not be marked as seen.");
        }
    }

    /// <summary>
    /// Closes the sheet.
    /// </summary>
    public void Close()
    {
        IsOpen = false;
    }

    /// <summary>
    /// Closes the sheet for the system back gesture.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the sheet was open.
    /// </returns>
    public bool HandleBack()
    {
        if (!IsOpen)
        {
            return false;
        }

        Close();
        return true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _progress.Changed -= OnProgressChanged;
    }

    [RelayCommand(CanExecute = nameof(HasRows))]
    private Task ClearAsync()
    {
        return _import.ClearAsync();
    }

    private void OnProgressChanged(object? sender, ImportSnapshot snapshot)
    {
        UiThread.Run(() => Apply(snapshot));
    }

    private void Apply(ImportSnapshot snapshot)
    {
        _snapshot = snapshot;
        HasRows = snapshot.Rows.Count > 0;

        // A closed sheet builds nothing: the lines are made when it opens.
        if (!IsOpen)
        {
            return;
        }

        var shown = Select(snapshot.Rows);
        var existing = Rows.ToDictionary(r => r.Row.ItemId);
        var wanted = new List<ImportRowViewModel>(shown.Count);
        foreach (var row in shown)
        {
            if (existing.TryGetValue(row.ItemId, out var current))
            {
                current.Update(row);
                wanted.Add(current);
            }
            else
            {
                wanted.Add(new ImportRowViewModel(row, RetryRowAsync, OpenRow, _navigator.CanOpen));
            }
        }

        // The collection is brought to the wanted order by the smallest changes, so lines that stay keep their controls (and focus).
        for (var i = Rows.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(Rows[i]))
            {
                Rows.RemoveAt(i);
            }
        }

        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < Rows.Count && ReferenceEquals(Rows[i], wanted[i]))
            {
                continue;
            }

            var at = Rows.IndexOf(wanted[i]);
            if (at >= 0)
            {
                Rows.Move(at, i);
            }
            else
            {
                Rows.Insert(i, wanted[i]);
            }
        }

        MoreText = snapshot.Rows.Count > shown.Count ? ImportTexts.MoreRows(snapshot.Rows.Count - shown.Count) : string.Empty;
    }

    private static int Tier(ImportRow row)
    {
        return row.State switch
        {
            ImportItemState.Failed => 0,
            ImportItemState.Skipped => 2,
            ImportItemState.Done or ImportItemState.AlreadyInLibrary when row.Reason == ImportReasons.SourceNotRemoved => 2,
            ImportItemState.Done or ImportItemState.AlreadyInLibrary => 3,
            _ => 1,
        };
    }

    /// <summary>
    /// Orders the lines for reading and keeps the first <see cref="MaxRows"/>: what needs the owner comes first (the newest
    /// failures, then files still in work, then skipped ones), the finished files come last.
    /// </summary>
    private static IReadOnlyList<ImportRow> Select(IReadOnlyList<ImportRow> rows)
    {
        return rows
            .Select((row, index) => (row, index))
            .OrderBy(x => Tier(x.row))
            .ThenBy(x => Tier(x.row) == 0 ? -x.index : x.index)
            .Take(MaxRows)
            .Select(x => x.row)
            .ToList();
    }

    private Task RetryRowAsync(ImportRow row)
    {
        return _import.RetryAsync(row.ItemId);
    }

    private void OpenRow(ImportRow row)
    {
        if (row.TrackId is { } trackId)
        {
            Close();
            _navigator.OpenTracks([trackId], []);
        }
    }
}
