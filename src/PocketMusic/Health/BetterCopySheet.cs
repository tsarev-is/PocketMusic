using Avalonia.Automation;
using Avalonia.Controls;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Search.Online;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Search;
using PocketMusic.Settings;
using PocketMusic.Texts;

namespace PocketMusic.Health;

/// <summary>
/// What the sheet «Найти копию лучше» knows while the sources answer.
/// </summary>
/// <param name="Title">
/// The track.
/// </param>
/// <param name="Choices">
/// The weighed candidates.
/// </param>
/// <param name="Searching">
/// Whether sources still answer («Ищем ещё»).
/// </param>
/// <param name="Offline">
/// «Нет сети. Проверьте подключение и повторите».
/// </param>
public sealed record BetterCopyView(string Title, BetterCopyChoices Choices, bool Searching = false, bool Offline = false)
{
    /// <summary>
    /// The line of the sources: which still answer and what each found.
    /// </summary>
    public IReadOnlyList<SourceState> Sources { get; init; } = [];

    /// <summary>
    /// What the sheet says instead of the candidates, when nothing was looked for («В библиотеке не все треки этого издания»).
    /// </summary>
    public string? Note { get; init; }
}

/// <summary>
/// The sheet «Найти копию лучше»: the candidates with their source, quality and reason and «Скачать и заменить»; «Эта копия уже звучит
/// хорошо» with the other copies folded; «Лучшей копии не найдено» with «В желаемое»; the refused candidates folded under «Отклонённые (N)».
/// </summary>
internal static class BetterCopySheet
{
    /// <summary>
    /// Builds the sheet.
    /// </summary>
    /// <param name="state">
    /// The state.
    /// </param>
    /// <param name="replace">
    /// «Скачать и заменить» of a row.
    /// </param>
    /// <param name="wishlist">
    /// «В желаемое».
    /// </param>
    /// <param name="retry">
    /// «Повторить».
    /// </param>
    /// <returns>
    /// The sheet; its body (<see cref="BetterCopyBody"/>) takes the next states.
    /// </returns>
    internal static BottomSheet Create(BetterCopyView state, Action<CopyChoice> replace, Action wishlist, Action retry)
    {
        var body = new BetterCopyBody(replace, wishlist, retry);
        body.Update(state);
        var title = new SheetTitle(SettingsLayout.Text(HealthTexts.BetterCopy, "Title1"), SettingsLayout.Text(state.Title, "Subhead"),
            $"{HealthTexts.BetterCopy}, {state.Title}");
        return new BottomSheet(title, body, body.Footer);
    }
}

/// <summary>
/// The rows of «Найти копию лучше». A new answer of the sources adds its rows at the end of the list: a row already shown keeps its place
/// and its control (and with it the focus of TalkBack), so that a late answer never moves what the owner looks at.
/// </summary>
internal sealed class BetterCopyBody : StackPanel
{
    private readonly Action<CopyChoice> _replace;
    private readonly Action _wishlist;
    private readonly Action _retry;
    private readonly StackPanel _sources = new() { Name = "BetterCopySources" };
    private readonly StackPanel _status = new();
    private readonly StackPanel _offered = new() { Name = "BetterCopyOffered" };
    private readonly StackPanel _folded = new();
    private readonly TextBlock _searching;
    private readonly Dictionary<string, Control> _rows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _open = new(StringComparer.Ordinal);
    private BetterCopyView? _shown;

    /// <summary>
    /// The fixed footer of the sheet: «Повторить» or «В желаемое» stay in reach under a long list and at a large font.
    /// </summary>
    internal StackPanel Footer { get; } = new() { Name = "BetterCopyFooter", IsVisible = false };

    /// <summary>
    /// Creates the rows.
    /// </summary>
    /// <param name="replace">
    /// «Скачать и заменить» of a row.
    /// </param>
    /// <param name="wishlist">
    /// «В желаемое».
    /// </param>
    /// <param name="retry">
    /// «Повторить».
    /// </param>
    internal BetterCopyBody(Action<CopyChoice> replace, Action wishlist, Action retry)
    {
        _replace = replace;
        _wishlist = wishlist;
        _retry = retry;
        Name = "BetterCopyRows";
        _searching = SettingsLayout.Text(HealthTexts.SearchingMore, "Subhead");
        _searching.Name = "BetterCopySearching";
        Children.Add(_sources);
        Children.Add(_status);
        Children.Add(_offered);
        Children.Add(_folded);
        Children.Add(_searching);
    }

    /// <summary>
    /// Shows the next state.
    /// </summary>
    /// <param name="state">
    /// The state.
    /// </param>
    internal void Update(BetterCopyView state)
    {
        if (_shown == state)
        {
            return;
        }

        _shown = state;
        _sources.Children.Clear();
        _status.Children.Clear();
        _folded.Children.Clear();
        Footer.Children.Clear();
        Footer.IsVisible = false;
        if (state.Note is { } note)
        {
            _offered.Children.Clear();
            _rows.Clear();
            _status.Children.Add(SettingsLayout.Text(note));
            _searching.IsVisible = false;
            return;
        }

        if (state.Offline)
        {
            _offered.Children.Clear();
            _rows.Clear();
            _status.Children.Add(SettingsLayout.Text(HealthTexts.NoNetwork));
            ShowFooter(HealthTexts.Retry, _retry);
            _searching.IsVisible = false;
            return;
        }

        // A source that could not answer is named also once the search is over: «Лучшей копии не найдено» alone would claim it had none.
        var failed = state.Sources.Any(source => source.Status == SourceStatus.Failed);
        var allFailed = state.Sources.Count > 0 && state.Sources.All(source => source.Status == SourceStatus.Failed);
        if (state.Sources.Count > 0 && (state.Searching || failed))
        {
            var line = SettingsLayout.Text(string.Join(" · ", state.Sources.Select(OnlineSearchTexts.StatusLine)), "Caption");
            _sources.Children.Add(line);
        }

        var choices = state.Choices;
        switch (choices.State)
        {
            case BetterCopyState.AlreadyGood:
                _status.Children.Add(SettingsLayout.Text(HealthTexts.AlreadyGood));
                Folded(HealthTexts.ShowOthers, choices.Others, null);
                break;
            case BetterCopyState.NoneBetter when !state.Searching && allFailed:
                _status.Children.Add(SettingsLayout.Text(OnlineSearchTexts.SourcesDidNotRespond));
                ShowFooter(HealthTexts.Retry, _retry);
                break;
            case BetterCopyState.NoneBetter when !state.Searching:
                _status.Children.Add(SettingsLayout.Text(HealthTexts.NoneBetter));
                ShowFooter(HealthTexts.ToWishlist, _wishlist);
                break;
        }

        var offered = choices.State == BetterCopyState.Offered ? choices.Offered : [];
        var keys = offered.Select(choice => choice.Candidate.Ref.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in _rows.Keys.Where(key => !keys.Contains(key)).ToList())
        {
            _offered.Children.Remove(_rows[gone]);
            _rows.Remove(gone);
        }

        foreach (var choice in offered)
        {
            if (!_rows.ContainsKey(choice.Candidate.Ref.Key))
            {
                var row = Row(choice, choice.Decision.Reason);
                _rows.Add(choice.Candidate.Ref.Key, row);
                _offered.Children.Add(row);
            }
        }

        if (choices.Rejected.Count > 0)
        {
            Folded(HealthTexts.RejectedRow(choices.Rejected.Count), choices.Rejected, HealthTexts.YouRejected);
        }

        _searching.IsVisible = state.Searching;
    }

    private void ShowFooter(string label, Action action)
    {
        var button = SettingsLayout.Button(label, action, "secondary");
        button.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        Footer.Children.Add(button);
        Footer.IsVisible = true;
    }

    private SettingsRow Row(CopyChoice choice, string? reason)
    {
        var label = $"{choice.Candidate.Source} · {choice.Candidate.Quality.Caption}"
            + (choice.Candidate.Coverage is { } coverage ? " · " + coverage : "");
        // Two copies of one source and quality differ by the release they come from: without it the rows read the same.
        var parts = new[] { reason, choice.Candidate.SourceAlbum is { Length: > 0 } album ? HealthTexts.FromAlbum(album) : null }
            .Where(part => !string.IsNullOrEmpty(part)).ToList();
        var row = new SettingsRow(label) { Description = parts.Count == 0 ? null : string.Join(" · ", parts) };
        row.SetAction(SettingsLayout.TextAction(HealthTexts.DownloadAndReplace, () => _replace(choice)));
        AutomationProperties.SetName(row.Children[^1], $"{HealthTexts.DownloadAndReplace}, {label}");
        return row;
    }

    // A folded list keeps its open state over the updates: «Отклонённые (2)» stays open when a third refused copy comes.
    private void Folded(string label, IReadOnlyList<CopyChoice> rows, string? reason)
    {
        if (rows.Count == 0)
        {
            return;
        }

        var kind = reason ?? "others";
        var items = new StackPanel { IsVisible = _open.Contains(kind) };
        foreach (var choice in rows)
        {
            items.Children.Add(Row(choice, reason));
        }

        var header = new SettingsRow(label, activate: () =>
        {
            items.IsVisible = !items.IsVisible;
            if (items.IsVisible)
            {
                _open.Add(kind);
            }
            else
            {
                _open.Remove(kind);
            }
        });
        _folded.Children.Add(header);
        _folded.Children.Add(items);
    }
}
