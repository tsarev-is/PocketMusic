using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.Core.Recommendations.Recaps;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.Stats;

/// <summary>
/// A recap as cards: one card on the screen, the dots of its place, «Назад» and «Далее» besides the swipe, the picture and the playlist.
/// </summary>
public sealed class RecapView : UserControl
{
    private const int MoreRows = 50;

    private readonly RecapViewModel _model;
    private readonly CardPager _pager = new() { Name = "RecapPager", Margin = new Thickness(16, 8) };
    private readonly StackPanel _dots = new() { Name = "RecapDots", Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(16, 4) };
    private readonly TextBlock _through = Ui.Paragraph("", "Subhead");
    private readonly Button _back, _next, _playlist;
    private readonly Control _page;
    private readonly ContentControl _state = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private IReadOnlyList<RecapCard> _shown = [];

    /// <summary>
    /// Registers the page of a recap.
    /// </summary>
    /// <param name="pages">
    /// The registry.
    /// </param>
    /// <param name="services">
    /// The container.
    /// </param>
    public static void Register(PageRegistry pages, IServiceProvider services) => pages.Register<RecapRef>(
        target => new RecapViewModel(target, services.GetRequiredService<RecapStore>(), services.GetRequiredService<INavigator>(), services.GetRequiredService<IPlaybackService>(),
            services.GetRequiredService<SharedImageFiles>(), services.GetRequiredService<IShareImage>(), services.GetRequiredService<SnackbarQueue>(), services.GetRequiredService<TimeProvider>(),
            services.GetRequiredService<ILogger<RecapViewModel>>(), services.GetService<IAccessibilityAnnouncer>(),
            services.GetService<IArtworkPalette>() is { } palette && services.GetService<ThumbnailCache>() is { } thumbnails && services.GetService<IPublishFileSystem>() is { } files
                ? cover => Task.Run(async () => await thumbnails.GetThumbnailAsync(cover, 160).ConfigureAwait(false) is { } path
                    ? await palette.ReadAsync(cover, () => files.OpenRead(path), default).ConfigureAwait(false) : null)
                : null),
        model => new RecapView((RecapViewModel)model));

    /// <summary>
    /// Creates the page.
    /// </summary>
    /// <param name="model">
    /// The recap.
    /// </param>
    public RecapView(RecapViewModel model)
    {
        _model = model;
        _back = Ui.Button(RecapTexts.Back, () => _pager.Show(_pager.Index - 1), "secondary");
        _next = Ui.Button(RecapTexts.Next, () => _pager.Show(_pager.Index + 1), "secondary");
        (_back.Name, _next.Name) = ("RecapBack", "RecapNext");
        AutomationProperties.SetName(_back, RecapTexts.BackName);
        AutomationProperties.SetName(_next, RecapTexts.NextName);
        var steps = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 8, Margin = new Thickness(16, 0) };
        foreach (var (button, column) in new[] { (_back, 0), (_next, 1) })
        {
            button.Classes.Add("muted-disabled");
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            steps.Place(button, column);
        }

        var hint = Ui.Paragraph(RecapTexts.ShareHint, "Caption");
        hint.Name = "RecapShareHint";
        hint.Margin = new Thickness(16, 4);
        hint.TextAlignment = TextAlignment.Center;
        hint.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        var share = Ui.Button(RecapTexts.Share, () => _ = model.ShareAsync());
        share.Name = "RecapShare";
        _playlist = Ui.Button(RecapTexts.Playlist, model.OpenPlaylist);
        _playlist.Name = "RecapPlaylist";
        var actions = new WrapPanel { ItemsAlignment = WrapPanelItemsAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, ItemSpacing = 8, Margin = new Thickness(16, 0, 16, 8), Children = { share, _playlist } };

        AutomationProperties.SetAccessibilityView(_dots, AccessibilityView.Content);
        var bottom = new StackPanel { Children = { _dots, steps, hint, actions } };
        DockPanel.SetDock(bottom, Dock.Bottom);
        _through.Name = "RecapThrough";
        _through.Margin = new Thickness(0, 0, 12, 0);
        _through.IsVisible = false;
        _through.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        _page = new DockPanel { Name = "RecapPage", IsVisible = false, Children = { bottom, _pager } };
        Content = SettingsLayout.PageWithContent(model.Title, new Panel { Children = { _page, _state } }, subtitle: _through);
        if (Ui.Service<ISystemGestureInsets>() is { } insets)
        {
            _pager.Exclusion = new SystemGestureExclusion(insets, () => TopLevel.GetTopLevel(this) is { } top ? (top.Bounds.Width, top.Bounds.Height) : (Bounds.Width, Bounds.Height));
        }

        _pager.IndexChanged += () => model.Moved(_pager.Index);
        ViewLifetime.Observe(this, model, _ => Render());
        ViewLifetime.While(this, model.Activate, model.Deactivate);
    }

    internal CardPager Pager => _pager;

    private void Render()
    {
        var ready = _model.Cards.Count > 0;
        _through.Text = _model.Through;
        _through.IsVisible = ready && _through.Text is not null;
        _page.IsVisible = ready;
        _state.IsVisible = !ready;
        if (!ready)
        {
            _state.Content = _model switch
            {
                { Failed: true } => Message(new ErrorState(RecapTexts.Failed, Strings.Stats_TryAgain, Strings.Stats_ReadFailed, new RelayCommand(_model.Reload))),
                { Gone: true } => Message(new EmptyState(Icons.BarChart, RecapTexts.Gone, "")),
                { ShowsSkeleton: true } => new Skeleton { Name = "RecapSkeleton", Margin = new Thickness(16, 8, 16, 220), IsHitTestVisible = false },
                _ => null,
            };
            return;
        }

        if (!ReferenceEquals(_shown, _model.Cards))
        {
            _shown = _model.Cards;
            _pager.SetCards(_shown.Count, Card, _model.Index);
            _playlist.IsVisible = _model.Recap?.PlaylistId is not null;
        }
        var (index, count) = (_model.Index, _shown.Count);
        _back.IsEnabled = index > 0;
        _next.IsEnabled = index < count - 1;
        _back.IsVisible = _next.IsVisible = _dots.IsVisible = count > 1;
        Dots(index, count);
    }

    private void Dots(int index, int count)
    {
        while (_dots.Children.Count < count)
        {
            _dots.Children.Add(new Ellipse { Width = 8, Height = 8 });
        }

        for (var i = 0; i < count; i++)
        {
            ((Ellipse)_dots.Children[i]).Role(Shape.FillProperty, i == index ? "Accent" : "Surface3");
        }

        AutomationProperties.SetName(_dots, RecapTexts.Position(index, count));
    }

    // The card keeps the dark theme on its own color: the text and the press fill of the rows are made for a dark surface.
    private ThemeVariantScope Card(int index)
    {
        var card = _shown[index];
        var content = new StackPanel { Margin = new Thickness(0, 20) };
        var head = new StackPanel { Margin = new Thickness(20, 0, 20, 8), Spacing = 4 };
        var title = Label(card.Title, "Title2");
        title.Name = "RecapCardTitle";
        AutomationProperties.SetHeadingLevel(title, 2);
        head.Children.Add(title);
        if (card.Number is { } number)
        {
            var value = Label(number, "Display");
            value.Name = "RecapCardNumber";
            AutomationProperties.SetName(value, (number + " " + card.Caption).Trim());
            head.Children.Add(value);
        }

        if (card.Caption is { } caption)
        {
            var unit = Label(caption, "Headline");
            AutomationProperties.SetAccessibilityView(unit, AccessibilityView.Raw);
            head.Children.Add(unit);
        }

        if (card.Note is { } note)
        {
            head.Children.Add(Label(note, "Body"));
        }

        content.Children.Add(head);
        var rows = new StackPanel { Name = "RecapRows" };
        rows.Children.AddRange(card.Rows.Take(card.Shown).Select(Row));
        content.Children.Add(rows);
        if (card.Rows.Count > card.Shown)
        {
            // A year may have hundreds of new artists: a press adds a page of them, not all the rows at once.
            Button more = null!;
            more = Ui.Button(RecapTexts.ShowMore(card.Rows.Count - card.Shown), () =>
            {
                rows.Children.AddRange(card.Rows.Skip(rows.Children.Count).Take(MoreRows).Select(Row));
                var left = card.Rows.Count - rows.Children.Count;
                more.Content = RecapTexts.ShowMore(left);
                more.IsVisible = left > 0;
            }, "secondary");
            more.Name = "RecapShowMore";
            more.HorizontalAlignment = HorizontalAlignment.Left;
            more.Margin = new Thickness(20, 8);
            content.Children.Add(more);
        }

        var plate = new Border
        {
            Name = "RecapCard", Background = RecapCardRenderer.Brush(_model.Color), ClipToBounds = true,
            Child = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled },
        };
        plate.Role(Border.CornerRadiusProperty, "Radius.Hero");
        return new ThemeVariantScope { RequestedThemeVariant = ThemeVariant.Dark, Child = plate };
    }

    private Control Row(RecapRow row)
    {
        var face = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12, Margin = new Thickness(20, 6) };
        if (row.Rank is { } rank)
        {
            var place = Label(rank.ToString(System.Globalization.CultureInfo.InvariantCulture), "Headline");
            place.MinWidth = 20;
            face.Place(place, 0);
        }

        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { Label(row.Title, "Headline") } };
        if (row.Detail is { } detail)
        {
            labels.Children.Add(Label(detail, "Subhead"));
        }

        if (row.Share is { } share)
        {
            var bar = new Border { Height = 6, CornerRadius = new CornerRadius(3), Background = RecapCardRenderer.Brush(CardColor.Text) };
            var line = new Grid { ColumnDefinitions = [new ColumnDefinition(Math.Max(share, .01), GridUnitType.Star), new ColumnDefinition(1 - Math.Max(share, .01), GridUnitType.Star)], Margin = new Thickness(0, 2) };
            line.Place(bar, 0);
            labels.Children.Add(line);
        }

        face.Place(labels, row.Rank is null ? 0 : 1);
        if (row.Rank is null)
        {
            Grid.SetColumnSpan(labels, 2);
        }

        if (row.Kind != RecapRowKind.Plain)
        {
            return new ItemRow(row.Speech, () => _model.Open(row), face) { Name = "RecapRow", Tag = row };
        }

        // Nothing opens here: TalkBack reads the row as one text.
        foreach (var label in labels.Children.Concat(face.Children).OfType<TextBlock>().Skip(1))
        {
            AutomationProperties.SetAccessibilityView(label, AccessibilityView.Raw);
        }

        AutomationProperties.SetName(labels.Children[0], row.Speech);
        return face;
    }

    private static TextBlock Label(string text, string style)
    {
        var label = Ui.Paragraph(text, style);
        label.Role(TextBlock.ForegroundProperty, "Text.Primary");
        return label;
    }

    private static ScrollViewer Message(EmptyState state) => new() { Content = state, Padding = new Thickness(24, 32) };
}
