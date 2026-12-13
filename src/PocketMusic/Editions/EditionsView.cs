using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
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
            Name = "Editions", Margin = new Thickness(16, 8, 16, 24), ItemsSource = _items,
            ItemTemplate = new FuncDataTemplate<Item>((item, _) => item is null ? null : Row(item)),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        Content = SettingsLayout.PageWithContent(EditionTexts.Title, list);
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
                items.Add(new Item("radio", EditionTexts.MyRadio, EditionTexts.MyRadioHint, null));
            }

            var soundModelOffered = _soundModel?.IsOffered == true;
            items.AddRange(states.Select(s => new Item(s.List.Generator + "." + s.Slot, EditionTexts.Name(s),
                EditionTexts.Line(s, today, soundModelOffered), new EditionRef(s.List.Generator, s.Slot))));
            KeyedRows.Apply(_items, items, item => item.Key);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The generated lists could not be read.");
        }
    }

    private SettingsRow Row(Item item) => item.Target is { } target
        ? new SettingsRow(item.Title, Strings.SettingsOpen, () => _navigator.Open(target)) { Name = "Edition." + item.Key, Description = item.Detail }
        : new SettingsRow(item.Title, EditionTexts.Play, () => _radio?.StartMine()) { Name = "MyRadio", Description = item.Detail };

    private sealed record Item(string Key, string Title, string Detail, EditionRef? Target);
}
