using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.DesignSystem;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Health;

/// <summary>
/// One field of the editor.
/// </summary>
public enum TagField
{
    /// <summary>
    /// «Название».
    /// </summary>
    Title,

    /// <summary>
    /// «Исполнитель».
    /// </summary>
    Artist,

    /// <summary>
    /// «Альбом».
    /// </summary>
    Album,

    /// <summary>
    /// «Исполнитель альбома».
    /// </summary>
    AlbumArtist,

    /// <summary>
    /// «Год».
    /// </summary>
    Year,

    /// <summary>
    /// «Номер трека».
    /// </summary>
    TrackNumber,

    /// <summary>
    /// «Номер диска».
    /// </summary>
    DiscNumber,

    /// <summary>
    /// «Жанр».
    /// </summary>
    Genre,
}

/// <summary>
/// «Изменить теги» of a track or of an album: the fields with their current values, a hint at a wrong field, «Сохранить» only while every
/// field is right and something changed, and «Теги изменены · Отменить» after the save.
/// </summary>
public sealed class TagEditorViewModel(OwnerTagEditor editor, IHealthNavigation navigation, SnackbarQueue messages, ILogger<TagEditorViewModel> logger,
    ILibraryCommands? commands = null) : ObservableObject
{
    private readonly Dictionary<TagField, string> _values = [];
    private readonly Dictionary<TagField, string> _original = [];
    private OwnerTags? _originalTags;
    private byte[]? _cover;
    private bool _saving;
    private Task? _reading;

    /// <summary>
    /// The track of a track editor.
    /// </summary>
    public long? TrackId { get; private set; }

    /// <summary>
    /// The album of an album editor.
    /// </summary>
    public long? ReleaseId { get; private set; }

    /// <summary>
    /// Whether the editor changes an album.
    /// </summary>
    public bool IsAlbum => ReleaseId is not null;

    /// <summary>
    /// Whether the current values are read.
    /// </summary>
    public bool Loaded { get; private set; }

    /// <summary>
    /// Whether the values could not be read: the page offers to read again instead of staying empty.
    /// </summary>
    public bool Failed { get; private set; }

    /// <summary>
    /// «Теги этого формата хранятся только в библиотеке», said before the edit.
    /// </summary>
    public bool LibraryOnly { get; private set; }

    /// <summary>
    /// The fields of the editor, in order.
    /// </summary>
    public IReadOnlyList<TagField> Fields => IsAlbum
        ? [TagField.Album, TagField.AlbumArtist, TagField.Year, TagField.Genre]
        : [TagField.Title, TagField.Artist, TagField.Album, TagField.AlbumArtist, TagField.Year, TagField.TrackNumber, TagField.DiscNumber, TagField.Genre];

    /// <summary>
    /// Whether a new cover was chosen.
    /// </summary>
    public bool CoverChosen => _cover is not null;

    /// <summary>
    /// Whether something differs from the values the editor opened with.
    /// </summary>
    public bool HasChanges => _cover is not null || Fields.Any(tag => !IsUnchanged(tag));

    /// <summary>
    /// The files are being written: «назад» leaves the page and the save goes on.
    /// </summary>
    public bool Saving => _saving;

    /// <summary>
    /// Whether «Сохранить» is available.
    /// </summary>
    public bool CanSave => Loaded && !_saving && HasChanges && Fields.All(tag => Error(tag) is null || IsUnchanged(tag));

    /// <summary>
    /// Raised when the editor is done and its page closes.
    /// </summary>
    public event Action? Closed;

    /// <summary>
    /// Opens the editor of a track.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// A task that completes when the values are read.
    /// </returns>
    public Task OpenTrackAsync(long trackId)
    {
        TrackId = trackId;
        ReleaseId = null;
        Loaded = false;
        return ReloadAsync();
    }

    /// <summary>
    /// Opens the editor of an album with the values of its first track.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <returns>
    /// A task that completes when the values are read.
    /// </returns>
    public Task OpenAlbumAsync(long releaseId)
    {
        ReleaseId = releaseId;
        Loaded = false;
        return ReloadAsync();
    }

    /// <summary>
    /// Reads the values of the opened track or album, also again after a failure. One read runs at a time, and values already shown are not
    /// read again: a late answer would take the place of what the owner typed.
    /// </summary>
    /// <returns>
    /// A task that completes when the values are read or the page says that they could not be.
    /// </returns>
    public Task ReloadAsync()
    {
        if (Loaded)
        {
            return Task.CompletedTask;
        }

        if (_reading is not { IsCompleted: false })
        {
            _reading = ReadAsync();
        }

        return _reading;
    }

    private async Task ReadAsync()
    {
        try
        {
            if (ReleaseId is { } release)
            {
                TrackId = await editor.FirstTrackAsync(release);
            }

            if (TrackId is { } track && await editor.ReadAsync(track) is { } form)
            {
                LibraryOnly = !IsAlbum && !form.Writable;
                Failed = false;
                Fill(form.Tags);
                return;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The tags for the editor could not be read.");
        }

        Failed = true;
        OnPropertyChanged(string.Empty);
    }

    /// <summary>
    /// Gets the text of a field.
    /// </summary>
    /// <param name="field">
    /// The field.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public string Value(TagField field) => _values.GetValueOrDefault(field, string.Empty);

    /// <summary>
    /// Sets the text of a field.
    /// </summary>
    /// <param name="field">
    /// The field.
    /// </param>
    /// <param name="value">
    /// The text.
    /// </param>
    public void SetValue(TagField field, string? value)
    {
        _values[field] = value ?? string.Empty;
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged("Error" + field);
    }

    /// <summary>
    /// The hint at a wrong field.
    /// </summary>
    /// <param name="field">
    /// The field.
    /// </param>
    /// <returns>
    /// «Укажите название», «Год: четыре цифры», «Номер: целое число больше нуля», or <see langword="null"/>.
    /// </returns>
    public string? Error(TagField field)
    {
        var text = Value(field).Trim();
        return field switch
        {
            TagField.Title when !IsAlbum && text.Length == 0 => HealthTexts.TitleRequired,
            TagField.Year when text.Length > 0 && !(text.Length == 4 && text.All(char.IsAsciiDigit) && text[0] != '0') => HealthTexts.YearInvalid,
            TagField.TrackNumber or TagField.DiscNumber when text.Length > 0
                && !(int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is > 0 and < 1000) => HealthTexts.NumberInvalid,
            _ => null,
        };
    }

    /// <summary>
    /// «Обложка»: the system picker of pictures; a file that is not a JPEG or PNG picture is refused with «Нужна картинка JPEG или PNG».
    /// </summary>
    /// <returns>
    /// A task that completes when the picture is chosen.
    /// </returns>
    public async Task PickCoverAsync()
    {
        byte[]? cover;
        try
        {
            var bytes = await navigation.PickImageAsync();
            if (bytes is null)
            {
                return;
            }

            // Decoding and encoding a large picture would stall the screen: the cover is prepared once, in the background.
            cover = await Task.Run(() => OwnerTagEditor.PrepareCover(bytes));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The chosen picture could not be read.");
            cover = null;
        }

        if (cover is null)
        {
            messages.Show(new SnackbarMessage(HealthTexts.NotAnImage));
            return;
        }

        _cover = cover;
        OnPropertyChanged(nameof(CoverChosen));
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(CanSave));
    }

    /// <summary>
    /// «Сохранить».
    /// </summary>
    /// <returns>
    /// The outcome, or <see langword="null"/> when nothing was saved.
    /// </returns>
    public async Task<OwnerTagOutcome?> SaveAsync()
    {
        if (!CanSave || _originalTags is null)
        {
            return null;
        }

        _saving = true;
        OnPropertyChanged(nameof(Saving));
        OnPropertyChanged(nameof(CanSave));
        try
        {
            var edited = Tags();
            var outcome = IsAlbum
                ? await editor.SaveAlbumAsync(ReleaseId!.Value, edited, _originalTags, _cover)
                : await editor.SaveTrackAsync(TrackId!.Value, edited, _originalTags);
            switch (outcome.Result)
            {
                case OwnerTagResult.NotAnImage:
                    messages.Show(new SnackbarMessage(HealthTexts.NotAnImage));
                    return outcome;
                case OwnerTagResult.FileMissing when outcome.Changed == 0:
                    messages.Show(new SnackbarMessage(HealthTexts.FileMissing, ActionLabel: HealthTexts.FindFile, Action: FindFile));
                    return outcome;
                case OwnerTagResult.Failed or OwnerTagResult.FileMissing when outcome.Changed == 0:
                    messages.Show(new SnackbarMessage(HealthTexts.Failed));
                    return outcome;
                case OwnerTagResult.WaitingAccess when outcome.Failed == 0:
                    messages.Show(new SnackbarMessage(HealthTexts.SavedWaitingAccess, new UndoTags(outcome, messages, logger)));
                    break;
                default:
                    messages.Show(new SnackbarMessage(outcome.Failed > 0 ? HealthTexts.Partial(outcome.Changed, outcome.Failed) : HealthTexts.TagsChanged,
                        new UndoTags(outcome, messages, logger)));
                    if (outcome.Failed > 0)
                    {
                        // «Подробнее»: which files kept their tags.
                        messages.Show(new SnackbarMessage(HealthTexts.FailedFiles(outcome.Files.Where(f => !f.Changed).Select(f => f.Title))));
                    }

                    break;
            }

            _original.Clear();
            foreach (var (field, value) in _values)
            {
                _original[field] = value;
            }

            _cover = null;
            Closed?.Invoke();
            return outcome;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The owner's tags could not be saved.");
            messages.Show(new SnackbarMessage(HealthTexts.Failed));
            return null;
        }
        finally
        {
            _saving = false;
            OnPropertyChanged(nameof(Saving));
            OnPropertyChanged(nameof(CanSave));
            OnPropertyChanged(nameof(HasChanges));
        }
    }

    /// <summary>
    /// «Не сохранять»: the edit is dropped and the page closes.
    /// </summary>
    public void Discard()
    {
        _values.Clear();
        foreach (var (field, value) in _original)
        {
            _values[field] = value;
        }

        _cover = null;
        OnPropertyChanged(string.Empty);
        Closed?.Invoke();
    }

    private void FindFile()
    {
        if (TrackId is { } track && commands is not null)
        {
            _ = commands.FindFileAsync(track);
        }
    }

    private void Fill(OwnerTags tags)
    {
        _originalTags = tags;
        static string Number(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        var values = new Dictionary<TagField, string>
        {
            [TagField.Title] = tags.Title ?? string.Empty,
            [TagField.Artist] = tags.Artist ?? string.Empty,
            [TagField.Album] = tags.Album ?? string.Empty,
            [TagField.AlbumArtist] = tags.AlbumArtist ?? string.Empty,
            [TagField.Year] = Number(tags.Year),
            [TagField.TrackNumber] = Number(tags.TrackNumber),
            [TagField.DiscNumber] = Number(tags.DiscNumber),
            [TagField.Genre] = tags.Genre ?? string.Empty,
        };
        _values.Clear();
        _original.Clear();
        foreach (var (field, value) in values)
        {
            _values[field] = value;
            _original[field] = value;
        }

        Loaded = true;
        OnPropertyChanged(string.Empty);
    }

    // What the file has already and the owner left alone is not saved, so it does not have to be right.
    private bool IsUnchanged(TagField field) => Value(field).Trim() == _original.GetValueOrDefault(field, string.Empty).Trim();

    private OwnerTags Tags()
    {
        static int? Number(string text) => int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
        static string? Text(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        return new OwnerTags(Text(Value(TagField.Title)), Text(Value(TagField.Artist)), Text(Value(TagField.Album)), Text(Value(TagField.AlbumArtist)),
            Number(Value(TagField.Year)), Number(Value(TagField.TrackNumber)), Number(Value(TagField.DiscNumber)), Text(Value(TagField.Genre)));
    }

    private sealed class UndoTags(OwnerTagOutcome outcome, SnackbarQueue messages, ILogger logger) : IUndoableOperation
    {
        public void Undo() => _ = Task.Run(async () =>
        {
            try
            {
                await outcome.Undo.UndoAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                logger.LogWarning(exception, "The owner's tags could not be put back.");
                UiThread.Post(() => messages.Show(new SnackbarMessage(HealthTexts.Failed)));
            }
        });
    }
}
