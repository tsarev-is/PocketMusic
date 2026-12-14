using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Credits;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Texts;

namespace PocketMusic.Player;

/// <summary>
/// The section «Кредиты» of the sheet «О треке»: what it showed when the sheet opened, and what it can do.
/// </summary>
/// <param name="TrackId">
/// The track.
/// </param>
/// <param name="State">
/// The credits read from the phone when the sheet opened.
/// </param>
/// <param name="Credits">
/// Reads and loads the credits.
/// </param>
/// <param name="OpenArtist">
/// Opens the page of an artist of the library; <see langword="null"/> when names are not links.
/// </param>
/// <param name="Clock">
/// The clock of the 150 ms before the skeletons.
/// </param>
public sealed record CreditsSectionModel(long TrackId, CreditsState State, ITrackCredits Credits, Action<long>? OpenArtist = null, TimeProvider? Clock = null);

/// <summary>
/// The section «Кредиты»: the people of a recording in four groups, or why there are none and what to do about it. Nothing is asked
/// from the network until the owner taps «Загрузить кредиты».
/// </summary>
internal sealed class CreditsSection : StackPanel
{
    private readonly CreditsSectionModel _model;
    private readonly DelayedLoading _loading;
    private bool _busy;
    private int _version;

    /// <summary>
    /// Creates the section.
    /// </summary>
    /// <param name="model">
    /// The state and the actions.
    /// </param>
    public CreditsSection(CreditsSectionModel model)
    {
        _model = model;
        _loading = new DelayedLoading(model.Clock ?? TimeProvider.System);
        Name = "CreditsSection";
        Spacing = 4;
        Render(model.State);
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // A portion of the enrichment may store the credits while the sheet is open.
        _model.Credits.Changed += OnChanged;
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _model.Credits.Changed -= OnChanged;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// Gets the lines of loaded credits: the group, then «Имя: что делал» for every person of the group, one line per person.
    /// </summary>
    /// <param name="credits">
    /// The credits.
    /// </param>
    /// <returns>
    /// The groups that have people, in their order; empty groups are left out.
    /// </returns>
    public static IReadOnlyList<(CreditGroup Group, string Title, IReadOnlyList<(MbRecordingCredit Credit, string Line)> People)> Groups(MbRecordingCredits credits)
    {
        return credits.Credits.GroupBy(c => c.Group).OrderBy(g => g.Key).Select(group =>
        {
            // One person with several roles of a group is one line: «Thom Yorke: вокал, гитара».
            var people = group.GroupBy(c => c.ArtistMbid ?? c.Name).Select(person =>
            {
                var details = person.Select(c => ShellTexts.CreditDetail(c.Role, c.Attributes)).Where(d => !string.IsNullOrEmpty(d)).Distinct().ToList();
                var first = person.First();
                return (first, details.Count == 0 ? first.Name : first.Name + ": " + string.Join(", ", details));
            }).ToList();
            return (group.Key, Title(group.Key), (IReadOnlyList<(MbRecordingCredit, string)>)people);
        }).ToList();
    }

    private static string Title(CreditGroup group) => group switch
    {
        CreditGroup.Writers => ShellTexts.CreditsWriters,
        CreditGroup.Performers => ShellTexts.CreditsPerformers,
        CreditGroup.Producers => ShellTexts.CreditsProducers,
        _ => ShellTexts.CreditsEngineers,
    };

    private void OnChanged(object? sender, EventArgs e) => _ = RefreshAsync();

    private async Task RefreshAsync()
    {
        try
        {
            var version = Volatile.Read(ref _version);
            var state = await _model.Credits.GetAsync(_model.TrackId);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!_busy && version == _version)
                {
                    Render(state);
                }
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Ui.Service<ILoggerFactory>()?.CreateLogger<CreditsSection>().LogWarning(exception, "The credits section could not be refreshed.");
        }
    }

    private void Render(CreditsState state)
    {
        _version++;
        Children.Clear();
        switch (state.Status)
        {
            case CreditsStatus.Loaded when state.Credits is { IsEmpty: false } credits:
                var rows = new List<(MbRecordingCredit Credit, string Line, ContentControl Host)>();
                foreach (var (group, title, people) in Groups(credits))
                {
                    var caption = Ui.Text(title, "Subhead", 2);
                    caption.MaxLines = 0;
                    caption.TextTrimming = Avalonia.Media.TextTrimming.None;
                    caption.Name = "CreditsGroup" + group;
                    caption.Margin = new Thickness(0, 8, 0, 0);
                    caption.Role(TextBlock.ForegroundProperty, "Text.Secondary");
                    Children.Add(caption);
                    foreach (var (credit, line) in people)
                    {
                        var host = Person(line);
                        rows.Add((credit, line, host));
                        Children.Add(host);
                    }
                }

                if (_model.OpenArtist is { } open)
                {
                    _ = LinkAsync(rows, open, _version);
                }

                break;
            case CreditsStatus.Loaded:
                Message("CreditsEmpty", ShellTexts.CreditsEmpty);
                break;
            case CreditsStatus.NotMatched:
                Message("CreditsNotMatched", ShellTexts.CreditsNotMatched);
                break;
            case CreditsStatus.Disabled:
                Message("CreditsDisabled", ShellTexts.CreditsDisabled);
                Action("CreditsEnable", ShellTexts.CreditsEnable, Enable);
                break;
            case CreditsStatus.Unavailable:
                Message("CreditsUnavailable", ShellTexts.CreditsUnavailable);
                Action("CreditsRetry", ShellTexts.CreditsRetry, Load);
                break;
            default:
                Message("CreditsNotLoaded", ShellTexts.CreditsNotLoaded);
                Action("LoadCredits", ShellTexts.LoadCredits, Load);
                break;
        }
    }

    /// <summary>
    /// Every person takes the height of a touch target, so a name that becomes a link does not open a gap around itself.
    /// </summary>
    private const double PersonHeight = 48;

    /// <summary>
    /// How much of the tertiary text colour a skeleton line shows at the top of its pulse.
    /// </summary>
    private const double SkeletonVeil = .3;

    private static ContentControl Person(string line)
    {
        var text = Ui.Text(line, "Body", 4);
        text.MaxLines = 0;
        text.TextTrimming = Avalonia.Media.TextTrimming.None;
        var host = new ContentControl { Content = text, MinHeight = PersonHeight, VerticalContentAlignment = VerticalAlignment.Center, ClipToBounds = false };
        AutomationProperties.SetName(host, line);
        return host;
    }

    // The name of an artist of the library is a link to their page; the names become links together, when the library answers.
    private async Task LinkAsync(IReadOnlyList<(MbRecordingCredit Credit, string Line, ContentControl Host)> people, Action<long> open, int version)
    {
        try
        {
            var artists = await _model.Credits.FindArtistsAsync([.. people.Select(person => person.Credit)]);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (version != _version)
                {
                    return;
                }

                foreach (var (credit, line, host) in people)
                {
                    if (!artists.TryGetValue(credit, out var artist))
                    {
                        continue;
                    }

                    var link = Ui.SheetRow(line, () => open(artist));
                    link.Name = "CreditArtist" + artist;
                    link.MinHeight = PersonHeight;
                    link.Role(Button.ForegroundProperty, "Accent");
                    host.Content = link;
                }
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Ui.Service<ILoggerFactory>()?.CreateLogger<CreditsSection>().LogWarning(exception, "The credited artists could not be looked up in the library.");
        }
    }

    private void Message(string name, string text)
    {
        var label = Ui.Text(text, "Body", 4);
        label.Name = name;
        label.MaxLines = 0;
        label.TextTrimming = Avalonia.Media.TextTrimming.None;
        label.MinHeight = 32;
        Children.Add(label);
    }

    private void Action(string name, string label, Action click)
    {
        var button = Ui.Button(label, click);
        button.Name = name;
        button.MinHeight = 48;
        button.HorizontalAlignment = HorizontalAlignment.Left;
        button.Margin = PlayerSheets.LevelWithText;
        button.Role(Button.ForegroundProperty, "Accent");
        AutomationProperties.SetName(button, label);
        Children.Add(button);
    }

    private void Enable()
    {
        _model.Credits.EnableMusicBrainz();
        _ = RefreshAsync();
    }

    /// <summary>
    /// «Загрузить кредиты» and «Повторить»: one request at a time; skeletons stand in for the section when the answer takes longer
    /// than 150 ms, at the height the section had, so the sheet does not jump under the finger.
    /// </summary>
    private async void Load()
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        _version++;
        foreach (var button in Children.OfType<Button>())
        {
            button.IsEnabled = false;
        }

        try
        {
            var state = await _loading.RunAsync(_model.Credits.LoadAsync(_model.TrackId), show => Dispatcher.UIThread.Post(() =>
            {
                if (show && _busy)
                {
                    ShowSkeleton();
                }
            }));
            _busy = false;
            MinHeight = 0;
            Render(state);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _busy = false;
            MinHeight = 0;
            Ui.Service<ILoggerFactory>()?.CreateLogger<CreditsSection>().LogWarning(exception, "The credits could not be loaded.");
            Render(new CreditsState(CreditsStatus.Unavailable));
        }
    }

    private void ShowSkeleton()
    {
        MinHeight = Math.Max(Bounds.Height, 96);
        Children.Clear();
        var skeleton = new StackPanel { Name = "CreditsSkeleton", Spacing = 12, Margin = new Thickness(0, 8) };
        foreach (var width in new[] { 220, 160, 190 })
        {
            // The sheet is Surface2: a skeleton of Surface1 was lighter than the sheet and, pulsing, hardly seen. A veil of the
            // tertiary text colour stands out on a light sheet and on a dark one alike.
            var line = new Skeleton { Height = 16, Width = width, CornerRadius = new CornerRadius(6), HorizontalAlignment = HorizontalAlignment.Left };
            line.Role(BackgroundProperty, "Text.Tertiary");
            skeleton.Children.Add(new Border { Child = line, Opacity = SkeletonVeil, HorizontalAlignment = HorizontalAlignment.Left });
        }

        AutomationProperties.SetName(skeleton, ShellTexts.CreditsLoading);
        Children.Add(skeleton);
    }
}
