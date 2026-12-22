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
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Recommendations.Stats;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Home;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Resources;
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
    private readonly WrapPanel _listeningPeriods;
    private readonly WrapPanel _recommendationPeriods;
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
        _listening = Ui.Segment(Strings.Stats_Listening, "StatsListening", () => model.SelectSegment(false));
        _recommendations = Ui.Segment(Strings.Stats_Recommendations, "StatsRecommendations", () => model.SelectSegment(true));
        var segments = new AdaptiveGridPanel { ColumnSpacing = 8, RowSpacing = 8, Margin = new Thickness(16, 0), MaxWidth = 448, Children = { _listening, _recommendations } };
        _days = new()
        {
            [ListeningPeriod.Week] = Period(Strings.Stats_Days7, () => model.SelectPeriod(ListeningPeriod.Week)),
            [ListeningPeriod.Month] = Period(Strings.Stats_Days30, () => model.SelectPeriod(ListeningPeriod.Month)),
            [ListeningPeriod.Year] = Period(Strings.Stats_Year, () => model.SelectPeriod(ListeningPeriod.Year)),
            [ListeningPeriod.All] = Period(Strings.Stats_AllTime, () => model.SelectPeriod(ListeningPeriod.All)),
        };
        _weeks = new()
        {
            [RecommendationPeriod.Week] = Period(Strings.Stats_Week, () => model.SelectPeriod(RecommendationPeriod.Week)),
            [RecommendationPeriod.FourWeeks] = Period(Strings.Stats_FourWeeks, () => model.SelectPeriod(RecommendationPeriod.FourWeeks)),
        };
        _listeningPeriods = Periods(_days.Values);
        _recommendationPeriods = Periods(_weeks.Values);
        var recaps = new SettingsCard(new SettingsRow(RecapTexts.Shelf, Strings.SettingsChoice, model.OpenRecaps)
        {
            Name = "StatsRecaps", Description = RecapTexts.SectionHint,
        })
        {
            IsVisible = model.HasRecaps, Margin = new Thickness(16, 8, 16, 16),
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

    private static WrapPanel Periods(IEnumerable<Chip> chips)
    {
        var panel = new WrapPanel { Margin = new Thickness(16, 4), ItemSpacing = 4, LineSpacing = 4 };
        panel.Children.AddRange(chips);
        return panel;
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

        _body.Content = _model.State switch
        {
            ReportState.Ready => ShowList(),
            ReportState.Skeleton => Skeletons(recommendations),
            ReportState.Empty => Message(new EmptyState(Icons.BarChart, Strings.Stats_EmptyTitle,
                Strings.Stats_EmptyText, Strings.Stats_ToLibrary, _model.Library)),
            ReportState.EmptyPeriod => Message(new EmptyState(Icons.BarChart, Strings.Stats_EmptyPeriod, "")),
            ReportState.Error => Message(new ErrorState(Strings.Stats_Failed, Strings.Stats_TryAgain,
                Strings.Stats_ReadFailed, new RelayCommand(() => _ = _model.RefreshAsync()))),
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
            var heading = Ui.Paragraph(Strings.Stats_Artists, "Title2");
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

        if (item is Readout { Summary: true } total)
        {
            // The time heard leads the report; TalkBack reads it together with the counts.
            var time = Ui.Paragraph(total.Title, "Display");
            AutomationProperties.SetName(time, total.Speech);
            var counts = Ui.Paragraph(total.Detail, "Subhead");
            AutomationProperties.SetAccessibilityView(counts, AccessibilityView.Raw);
            counts.Role(TextBlock.ForegroundProperty, "Text.Secondary");
            return new StackPanel { Margin = new Thickness(16, 12, 16, 0), Children = { time, counts } };
        }

        if (item is Readout value)
        {
            var row = new SettingsRow(value.Title.Length > 0 ? value.Title : value.Detail)
            {
                Description = value.Title.Length > 0 ? value.Detail : null,
                Margin = new Thickness(16, 0),
                MinHeight = 56,
            };
            AutomationProperties.SetName(row.FocusTarget, value.Speech);
            return row;
        }

        var entry = (RankedItem)item;
        var face = new Grid { ColumnDefinitions = new("Auto,Auto,*"), ColumnSpacing = 12, Margin = new Thickness(16, 4) };
        var rank = Ui.Paragraph(entry.Rank.ToString(), "Subhead");
        rank.MinWidth = 20;
        rank.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        var titleText = Ui.Paragraph(entry.Name, "Headline");
        titleText.FontWeight = FontWeight.Medium;
        var detail = Ui.Paragraph(entry.Detail, "Subhead");
        detail.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        foreach (var label in new[] { rank, titleText, detail })
            AutomationProperties.SetAccessibilityView(label, AccessibilityView.Raw);
        face.Place(rank, 0);
        face.Place(Picture(entry), 1);
        face.Place(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { titleText, detail } }, 2);
        if (entry.Activate is { } activate) return new ItemRow(entry.Speech, activate, face) { MinHeight = 64 };

        // Nothing opens here: no button, and TalkBack reads the row as one text.
        AutomationProperties.SetAccessibilityView(titleText, AccessibilityView.Content);
        AutomationProperties.SetName(titleText, entry.Speech);
        face.MinHeight = 64;
        return face;
    }

    private static Artwork Picture(RankedItem entry)
    {
        // An artist is round, as everywhere in the app.
        var picture = new Artwork(48, entry.Round ? 24 : 8) { Fallback = entry.Fallback, VerticalAlignment = VerticalAlignment.Center };
        if (entry.Artwork is { } artwork && Ui.Service<IArtworkProvider>() is { } thumbnails)
        {
            var cover = new OwnedCover(picture, id => OwnedCover.ReadAsync(() => thumbnails.GetThumbnailAsync(id, ThumbnailSizes.Small)));
            picture.AttachedToVisualTree += (_, _) => cover.Show(artwork);
            picture.DetachedFromVisualTree += (_, _) => cover.Dispose();
        }

        return picture;
    }
}
