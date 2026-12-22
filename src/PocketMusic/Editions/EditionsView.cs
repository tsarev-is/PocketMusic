using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Editions;

/// <summary>
/// The list of everything the app makes of the collection.
/// </summary>
public sealed record EditionsRef : NavRef;

/// <summary>
/// «Подборки»: «Моё радио» and the generated lists with the day of the next edition.
/// </summary>
public sealed class EditionsView : UserControl
{
    private readonly EditionStore _store;
    private readonly INavigator _navigator;
    private readonly TimeProvider _clock;
    private readonly ILogger<EditionsView> _logger;
    private readonly RadioActions? _radio;
    private readonly SoundModelInstaller? _soundModel;
    private readonly ObservableCollection<Item> _items = [];
    private readonly ErrorState _error;
    private int _version;

    /// <summary>
    /// Creates the page.
    /// </summary>
    /// <param name="store">
    /// The editions.
    /// </param>
    /// <param name="navigator">
    /// Opens an edition.
    /// </param>
    /// <param name="clock">
    /// The clock of the phone.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="radio">
    /// Starts «Моё радио».
    /// </param>
    /// <param name="soundModel">
    /// Availability of the analysis required by the weekly mood.
    /// </param>
    public EditionsView(EditionStore store, INavigator navigator, TimeProvider clock, ILogger<EditionsView> logger, RadioActions? radio = null,
        SoundModelInstaller? soundModel = null)
    {
        (_store, _navigator, _clock, _logger, _radio, _soundModel) = (store, navigator, clock, logger, radio, soundModel);
        var list = new RowListBox
        {
            Name = "Editions", Margin = new Thickness(0, 8, 0, 0), ItemsSource = _items,
            ItemTemplate = new FuncDataTemplate<Item>((item, _) => item is null ? null : Row(item)),
        };
        // The press of a row runs from edge to edge, its content keeps the margins of the page.
        list.SetValue(SettingsRow.InsetProperty, 16d);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        _error = new ErrorState(EditionTexts.Failed, Strings.Editions_ReadFailed, "", new RelayCommand(() => Pending = LoadAsync()))
        {
            Name = "EditionsFailed", Margin = new Thickness(24, 32), IsVisible = false,
        };
        Content = SettingsLayout.PageWithContent(EditionTexts.Title, new Panel { Children = { list, _error } });
        var timer = new EditionTimer(clock, () => Pending = LoadAsync());
        ViewLifetime.While(this, () =>
        {
            store.Changed += OnChanged;
            if (_soundModel is { MayDownload: false }) _soundModel.Changed += OnChanged;
            timer.Start();
            Pending = LoadAsync();
        }, () =>
        {
            timer.Stop();
            store.Changed -= OnChanged;
            if (_soundModel is { MayDownload: false }) _soundModel.Changed -= OnChanged;
        });
    }

    /// <summary>
    /// The reading of the list, for tests.
    /// </summary>
    internal Task Pending { get; private set; } = Task.CompletedTask;

    private void OnChanged() => UiThread.Post(() => Pending = LoadAsync());

    private async Task LoadAsync()
    {
        var version = ++_version;
        try
        {
            var states = await _store.StatesAsync();
            if (version != _version)
            {
                return;
            }

            var today = DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);
            var items = new List<Item>();
            if (_radio is not null)
            {
                items.Add(new Item("radio", EditionTexts.MyRadio, EditionTexts.MyRadioHint, Icons.PlayArrow, RadioCard.Tint, null));
            }

            var soundModelOffered = _soundModel?.IsOffered == true;
            items.AddRange(states.Select(s =>
            {
                var look = EditionCard.Look(s);
                return new Item(s.List.Generator + "." + s.Slot, EditionTexts.Name(s), EditionTexts.Line(s, today, soundModelOffered),
                    look.Glyph, look.Tint, new EditionRef(s.List.Generator, s.Slot));
            }));
            // Said once for the whole list, not under every row.
            if (states.Any(state => state is { IssueId: not null, ColdStart: true }))
            {
                items.Insert(0, new Item("cold", "", EditionTexts.ColdStart, "", default, null));
            }

            KeyedRows.Apply(_items, items, item => item.Key);
            _error.IsVisible = false;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The generated lists could not be read.");
            // Rows that are on the screen already stay there.
            _error.IsVisible = _items.Count == 0;
        }
    }

    private Control Row(Item item)
    {
        if (item.Title.Length == 0)
        {
            var note = Ui.Paragraph(item.Detail, "Subhead");
            note.Margin = new Thickness(16, 0, 16, 8);
            note.Role(TextBlock.ForegroundProperty, "Text.Secondary");
            return note;
        }

        var picture = EditionCard.Tile(item.Glyph, item.Tint);
        return item.Target is { } target
            ? new SettingsRow(item.Title, Strings.SettingsOpen, () => _navigator.Open(target)) { Name = "Edition." + item.Key, Description = item.Detail, Picture = picture, OpensPage = true }
            : new SettingsRow(item.Title, EditionTexts.Play, () => _radio?.StartMine()) { Name = "MyRadio", Description = item.Detail, Picture = picture };
    }

    private sealed record Item(string Key, string Title, string Detail, string Glyph, Color Tint, EditionRef? Target);
}
