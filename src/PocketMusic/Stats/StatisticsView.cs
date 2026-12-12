using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.Recommendations.Stats;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Stats;

/// <summary>
/// The two statistics segments with period chips and a virtualized report.
/// </summary>
public sealed class StatisticsView : UserControl
{
    private readonly StatisticsViewModel _model;
    private readonly Button _listening;
    private readonly Button _recommendations;
    private readonly Dictionary<ListeningPeriod, Chip> _days;
    private readonly Dictionary<RecommendationPeriod, Chip> _weeks;
    private readonly ChipStrip _listeningPeriods;
    private readonly ChipStrip _recommendationPeriods;
    private readonly ContentControl _body = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch,
        ClipToBounds = true,
    };
    private readonly RowListBox _list = new()
    {
        Name = "StatsRows",
        ItemTemplate = new FuncDataTemplate<StatsRow>((item, _) => item is null ? null : MakeRow(item)),
    };

    /// <summary>
    /// Registers the Home statistics route with a fresh view model for each opening.
    /// </summary>
    public static void Register(PageRegistry pages, Func<StatisticsViewModel> create) =>
        pages.Register<StatisticsRef>(_ => create(), model => new StatisticsView((StatisticsViewModel)model));

    /// <summary>
    /// Builds the page and refreshes the report when it returns to the foreground.
    /// </summary>
    public StatisticsView(StatisticsViewModel model)
    {
        _model = model;
        _listening = Ui.Segment("Прослушивания", "StatsListening", () => model.SelectSegment(false));
        _recommendations = Ui.Segment("Рекомендации", "StatsRecommendations", () => model.SelectSegment(true));
        var segments = new AdaptiveGridPanel { Margin = new Thickness(16, 0), MaxWidth = 448, Children = { _listening, _recommendations } };
        _days = new()
        {
            [ListeningPeriod.Week] = Period("7 дней", () => model.SelectPeriod(ListeningPeriod.Week)),
            [ListeningPeriod.Month] = Period("30 дней", () => model.SelectPeriod(ListeningPeriod.Month)),
            [ListeningPeriod.Year] = Period("Год", () => model.SelectPeriod(ListeningPeriod.Year)),
            [ListeningPeriod.All] = Period("Всё время", () => model.SelectPeriod(ListeningPeriod.All)),
        };
        _weeks = new()
        {
            [RecommendationPeriod.Week] = Period("Неделя", () => model.SelectPeriod(RecommendationPeriod.Week)),
            [RecommendationPeriod.FourWeeks] = Period("4 недели", () => model.SelectPeriod(RecommendationPeriod.FourWeeks)),
        };
        _listeningPeriods = new ChipStrip(_days.Values) { Margin = new Thickness(16, 4) };
        _recommendationPeriods = new ChipStrip(_weeks.Values) { Margin = new Thickness(16, 4) };
        var recaps = new SettingsRow(RecapTexts.Shelf, null, model.OpenRecaps)
        {
            Name = "StatsRecaps", Description = RecapTexts.SectionHint, IsVisible = model.HasRecaps, Margin = new Thickness(16, 0, 16, 8),
        };
        var controls = new StackPanel { Children = { recaps, segments, _listeningPeriods, _recommendationPeriods } };
        DockPanel.SetDock(controls, Dock.Top);
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        Content = SettingsLayout.PageWithContent(StatsText.Title, new DockPanel { Children = { controls, _body } });
        ViewLifetime.Observe(this, model, _ => Render());
        // The shell leaves the top page attached when switching tabs.
        ViewLifetime.Observe(this, model.Home, property =>
        {
            if (property is not (null or nameof(TabViewModel.IsSelected))) return;
            if (model.Home.IsSelected && model.Home.Stack.Top.ViewModel == model) _ = model.RefreshAsync();
            else model.Cancel();
        });
        DetachedFromVisualTree += (_, _) => model.Cancel();
    }

    private static Chip Period(string label, Action choose)
    {
        var chip = new Chip(label);
        chip.SelectionChanged += _ =>
        {
            chip.SetSelected(true);
            choose();
        };
        return chip;
    }

    private void Render()
    {
        var recommendations = _model.Recommendations;
        Ui.SelectSegment(_listening, !recommendations);
        Ui.SelectSegment(_recommendations, recommendations);
        _listeningPeriods.IsVisible = !recommendations;
        _recommendationPeriods.IsVisible = recommendations;
        foreach (var (period, chip) in _days) chip.SetSelected(period == _model.Days);
        foreach (var (period, chip) in _weeks) chip.SetSelected(period == _model.Weeks);

        if (_model.State == ReportState.Pending)
        {
            var selected = recommendations ? _weeks[_model.Weeks] : _days[_model.Days];
            Dispatcher.UIThread.Post(() => selected.BringIntoView(), DispatcherPriority.Loaded);
        }

        _body.Content = _model.State switch
        {
            ReportState.Ready => ShowList(),
            ReportState.Skeleton => Skeletons(recommendations),
            ReportState.Empty => Message(new EmptyState(Icons.BarChart, "Пока нечего показывать",
                "Статистика появится после первых прослушиваний", "К библиотеке", _model.Library)),
            ReportState.EmptyPeriod => Message(new EmptyState(Icons.BarChart, "За этот период прослушиваний нет", "")),
            ReportState.Error => Message(new ErrorState("Не удалось посчитать статистику", "Попробуйте ещё раз.",
                "Не удалось прочитать данные на телефоне.", new RelayCommand(() => _ = _model.RefreshAsync()))),
            _ => null,
        };
    }

    private Control ShowList()
    {
        var rows = _model.Rows;
        if (ReferenceEquals(_list.ItemsSource, rows)) return _list;

        var scroller = _list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var offset = _body.Content == _list ? scroller?.Offset ?? default : default;
        _list.ItemsSource = rows;
        if (scroller is not null)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_list.ItemsSource, rows)) scroller.Offset = offset;
            }, DispatcherPriority.Loaded);
        }
        return _list;
    }

    private static ScrollViewer Message(EmptyState state)
    {
        foreach (var text in state.Children.OfType<TextBlock>())
        {
            text.MaxLines = 0;
            text.TextTrimming = TextTrimming.None;
        }
        return new ScrollViewer { Content = state, Padding = new Thickness(24, 32) };
    }

    private static Control Skeletons(bool recommendations)
    {
        var placeholders = new StackPanel { IsHitTestVisible = false, Margin = new Thickness(16, 0) };
        AutomationProperties.SetAccessibilityView(placeholders, AccessibilityView.Raw);
        if (!recommendations)
        {
            placeholders.Children.Add(new Skeleton { Height = 72, Margin = new Thickness(0, 8) });
            var heading = Ui.Paragraph("Исполнители", "Title2");
            heading.Margin = new Thickness(0, 16, 0, 4);
            placeholders.Children.Add(heading);
        }
        for (var i = 0; i < 10; i++)
            placeholders.Children.Add(new Skeleton { Height = recommendations ? 112 : 48, Margin = new Thickness(0, 8) });
        return placeholders;
    }

    private static Control MakeRow(StatsRow item)
    {
        if (item is SectionHeading section)
        {
            var heading = Ui.Paragraph(section.Title, "Title2");
            heading.Margin = new Thickness(16, 16, 16, 4);
            AutomationProperties.SetHeadingLevel(heading, 2);
            return heading;
        }

        if (item is Readout value)
        {
            var row = new SettingsRow(value.Title.Length > 0 ? value.Title : value.Detail)
            {
                Description = value.Title.Length > 0 ? value.Detail : null,
                Margin = new Thickness(16, 0),
                MinHeight = value.Summary ? 88 : 56,
            };
            AutomationProperties.SetName(row.FocusTarget, value.Speech);
            return row;
        }

        var entry = (RankedItem)item;
        var face = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12, Margin = new Thickness(16, 6) };
        var rank = Ui.Paragraph(entry.Rank.ToString(), "Subhead");
        rank.MinWidth = 24;
        var titleText = Ui.Paragraph(entry.Name, "Headline");
        var count = Ui.Paragraph(entry.Count, "Subhead");
        foreach (var label in new[] { rank, titleText, count })
            AutomationProperties.SetAccessibilityView(label, AccessibilityView.Raw);
        face.Place(rank, 0);
        face.Place(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { titleText, count } }, 1);
        return new ItemRow(entry.Speech, entry.Activate, face) { MinHeight = 64 };
    }
}
