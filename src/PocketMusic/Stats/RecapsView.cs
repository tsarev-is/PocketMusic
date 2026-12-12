using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Recommendations.Recaps;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Stats;

/// <summary>
/// The section «Итоги» of «Статистика»: every recap.
/// </summary>
public sealed record RecapsRef : NavRef;

/// <summary>
/// The list of all recaps, the newest first.
/// </summary>
public sealed class RecapsView : UserControl
{
    private readonly RecapStore _store;
    private readonly INavigator _navigator;
    private readonly TimeProvider _clock;
    private readonly ILogger<RecapsView> _logger;
    private readonly ObservableCollection<Item> _items = [];
    private readonly Control _empty, _error;
    private readonly RowListBox _list;
    private int _version;

    /// <summary>
    /// Registers the page.
    /// </summary>
    /// <param name="pages">
    /// The registry.
    /// </param>
    /// <param name="services">
    /// The container.
    /// </param>
    public static void Register(PageRegistry pages, IServiceProvider services) => pages.Register<RecapsRef>(target => target, _ => new RecapsView(
        services.GetRequiredService<RecapStore>(), services.GetRequiredService<INavigator>(), services.GetRequiredService<TimeProvider>(), services.GetRequiredService<ILogger<RecapsView>>()));

    /// <summary>
    /// Creates the page.
    /// </summary>
    /// <param name="store">
    /// The recaps.
    /// </param>
    /// <param name="navigator">
    /// Opens a recap.
    /// </param>
    /// <param name="clock">
    /// The clock of the phone.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    public RecapsView(RecapStore store, INavigator navigator, TimeProvider clock, ILogger<RecapsView> logger)
    {
        (_store, _navigator, _clock, _logger) = (store, navigator, clock, logger);
        _list = new RowListBox
        {
            Name = "Recaps", Margin = new Thickness(16, 8, 16, 24), ItemsSource = _items,
            ItemTemplate = new FuncDataTemplate<Item>((item, _) => item is null ? null : new SettingsRow(item.Title, null, () => _navigator.Open(item.Target))
            {
                Name = "Recap." + item.Target.RecapId, Description = item.Detail,
            }),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _empty = new EmptyState(Icons.BarChart, RecapTexts.EmptyTitle, RecapTexts.EmptyText) { Name = "RecapsEmpty", Margin = new Thickness(24, 32), IsVisible = false };
        _error = new ErrorState(RecapTexts.Failed, "Попробуйте ещё раз.", "Не удалось прочитать данные на телефоне.", new RelayCommand(() => Pending = LoadAsync()))
        {
            Name = "RecapsFailed", Margin = new Thickness(24, 32), IsVisible = false,
        };
        Content = SettingsLayout.PageWithContent(RecapTexts.Shelf, new Panel { Children = { _list, _empty, _error } });
        ViewLifetime.While(this, () =>
        {
            store.Changed += OnChanged;
            Pending = LoadAsync();
        }, () => store.Changed -= OnChanged);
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
            var recaps = await _store.ArchiveAsync();
            if (version != _version)
            {
                return;
            }

            var today = DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);
            KeyedRows.Apply(_items, recaps.Select(r => new Item(new RecapRef(r.Id, RecapTexts.Title(r.Period, today)), RecapTexts.Totals(r))).ToList(), item => item.Target.RecapId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            _error.IsVisible = false;
            _empty.IsVisible = _items.Count == 0;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The recaps could not be read.");
            _error.IsVisible = _items.Count == 0;
            _empty.IsVisible = false;
        }
    }

    private sealed record Item(RecapRef Target, string Detail)
    {
        internal string Title => Target.Title;
    }
}
