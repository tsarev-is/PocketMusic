using Avalonia.Automation;
using Avalonia.Controls;
using PocketMusic.Core.Library.Health;
using PocketMusic.DesignSystem.Controls;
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
public sealed record BetterCopyView(string Title, BetterCopyChoices Choices, bool Searching = false, bool Offline = false);

/// <summary>
/// The sheet «Найти копию лучше»: the candidates with their source, quality and reason and «Скачать и заменить»; «Эта копия уже звучит
/// хорошо» with the other copies folded; «Лучшей копии не найдено» with «В желаемое»; the refused candidates folded under «Отклонённые (N)».
/// Rows are added at the end, so that a late answer never moves what is visible.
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
    /// The sheet.
    /// </returns>
    internal static BottomSheet Create(BetterCopyView state, Action<CopyChoice> replace, Action wishlist, Action retry)
    {
        var body = new StackPanel { Name = "BetterCopyRows" };
        if (state.Offline)
        {
            body.Children.Add(SettingsLayout.Text(HealthTexts.NoNetwork));
            body.Children.Add(SettingsLayout.Button(HealthTexts.Retry, retry, "secondary"));
        }
        else
        {
            var choices = state.Choices;
            switch (choices.State)
            {
                case BetterCopyState.AlreadyGood:
                    body.Children.Add(SettingsLayout.Text(HealthTexts.AlreadyGood));
                    Folded(body, HealthTexts.ShowOthers, choices.Others, choice => Row(choice, null, replace));
                    break;
                case BetterCopyState.NoneBetter when !state.Searching:
                    body.Children.Add(SettingsLayout.Text(HealthTexts.NoneBetter));
                    body.Children.Add(SettingsLayout.Button(HealthTexts.ToWishlist, wishlist, "secondary"));
                    break;
                default:
                    foreach (var choice in choices.Offered)
                    {
                        body.Children.Add(Row(choice, choice.Decision.Reason, replace));
                    }

                    break;
            }

            if (choices.Rejected.Count > 0)
            {
                Folded(body, HealthTexts.RejectedRow(choices.Rejected.Count), choices.Rejected, choice => Row(choice, HealthTexts.YouRejected, replace));
            }

            if (state.Searching)
            {
                var searching = SettingsLayout.Text(HealthTexts.SearchingMore, "Subhead");
                searching.Name = "BetterCopySearching";
                body.Children.Add(searching);
            }
        }

        var title = SettingsLayout.Heading(HealthTexts.BetterCopy);
        AutomationProperties.SetName(title, $"{HealthTexts.BetterCopy}, {state.Title}");
        return new BottomSheet(new StackPanel { Children = { title, SettingsLayout.Text(state.Title, "Subhead") } }, body);
    }

    private static SettingsRow Row(CopyChoice choice, string? reason, Action<CopyChoice> replace)
    {
        var label = $"{choice.Candidate.Source} · {choice.Candidate.Quality.Caption}";
        var row = new SettingsRow(label) { Description = string.IsNullOrEmpty(reason) ? null : reason };
        row.SetAction(SettingsLayout.TextAction(HealthTexts.DownloadAndReplace, () => replace(choice)));
        AutomationProperties.SetName(row.Children[^1], $"{HealthTexts.DownloadAndReplace}, {label}");
        return row;
    }

    private static void Folded(StackPanel body, string label, IReadOnlyList<CopyChoice> rows, Func<CopyChoice, Control> make)
    {
        if (rows.Count == 0)
        {
            return;
        }

        var items = new StackPanel { IsVisible = false };
        foreach (var choice in rows)
        {
            items.Children.Add(make(choice));
        }

        var header = new SettingsRow(label, activate: () => items.IsVisible = !items.IsVisible);
        body.Children.Add(header);
        body.Children.Add(items);
    }
}
