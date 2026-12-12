using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using PocketMusic.Core.Acquisition;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Texts;

namespace PocketMusic.Downloads;

/// <summary>
/// The sheet «Нужен ваш выбор»: the copies that a job offers, a preview of each and «Ни один не подходит». The list of «Загрузки» and the
/// cards of the search show the same sheet.
/// </summary>
public static class CandidateSheet
{
    /// <summary>
    /// Builds the sheet.
    /// </summary>
    /// <param name="host">
    /// The host that shows the sheet and closes it on a choice.
    /// </param>
    /// <param name="subtitle">
    /// The title of the track with its source.
    /// </param>
    /// <param name="candidates">
    /// The copies.
    /// </param>
    /// <param name="preview">
    /// Plays a fragment of a copy, or <see langword="null"/> when the app cannot.
    /// </param>
    /// <param name="choose">
    /// Takes the chosen copy.
    /// </param>
    /// <param name="reject">
    /// Takes «Ни один не подходит».
    /// </param>
    /// <returns>
    /// The sheet.
    /// </returns>
    public static BottomSheet Create(SheetHost host, string subtitle, IReadOnlyList<DownloadCandidate> candidates, ICandidatePreview? preview,
        Func<DownloadCandidate, Task> choose, Func<Task> reject)
    {
        var body = new StackPanel { Name = "ChoiceList", Spacing = 4 };
        var line = Ui.Text(subtitle, "Body", 2);
        line.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        body.Children.Add(line);
        foreach (var candidate in candidates)
        {
            var text = DownloadTexts.CandidateLine(candidate);
            var label = Ui.Text(text, "Body", 2);
            label.Margin = new Thickness(12, 0);
            var play = preview?.CanPlay(candidate) != true ? null : Ui.IconButton(Icons.PlayArrow, DownloadTexts.Preview, () => preview.Play(candidate));
            var row = new ItemRow(text, async () =>
            {
                host.TryCloseTop();
                await choose(candidate);
            }, label, play);
            body.Children.Add(row);
        }

        var none = Ui.Button(DownloadTexts.NoneFits, () =>
        {
            host.TryCloseTop();
            _ = reject();
        });
        none.Name = "NoneFitsButton";
        var heading = Ui.Text(DownloadTexts.ChoiceTitle, "Title2");
        heading.Name = "ChoiceSheetTitle";
        return new BottomSheet(heading, body, none);
    }
}
