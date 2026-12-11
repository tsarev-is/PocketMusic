using Avalonia.Automation;
using Avalonia.Controls;
using PocketMusic.Core.Library.Health;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;
using PocketMusic.Texts;

namespace PocketMusic.Health;

/// <summary>
/// The sheet «Возможно, это одно и то же»: every copy with its format, bitrate, album, source and path, «Послушать» as an element of its
/// own and the switch «Оставить эту» with its state spoken; «Готово» and «Это разные треки» stay at the bottom while the copies scroll.
/// </summary>
internal static class DuplicateGroupSheet
{
    /// <summary>
    /// Builds the sheet.
    /// </summary>
    /// <param name="group">
    /// The group.
    /// </param>
    /// <param name="model">
    /// The category that runs the actions.
    /// </param>
    /// <param name="host">
    /// The host that shows it.
    /// </param>
    /// <returns>
    /// The sheet.
    /// </returns>
    internal static BottomSheet Create(DuplicateGroup group, HealthCategoryViewModel model, SheetHost host)
    {
        var kept = group.Copies[0];
        var rows = new List<(DuplicateCopy Copy, SettingsRow Row)>();
        var body = new StackPanel { Name = "DuplicateCopies" };
        foreach (var copy in group.Copies)
        {
            var quality = HealthTexts.Quality(copy);
            var row = new SettingsRow(quality, HealthTexts.KeepThis, () => Select(copy), HealthTexts.KeptOn, HealthTexts.KeptOff)
            {
                Description = string.Join(" · ", new[] { copy.Album, HealthTexts.Source(copy.Source), copy.Path }.Where(part => !string.IsNullOrEmpty(part))),
                Name = "DuplicateCopy" + copy.TrackId,
            };
            row.SetAction(Ui.IconButton(Icons.PlayArrow, $"{HealthTexts.Listen}, {quality}", () => model.Listen(copy)));
            rows.Add((copy, row));
            body.Children.Add(row);
        }

        Select(kept);
        var done = SettingsLayout.Button(HealthTexts.Done, async () =>
        {
            if (host.TryCloseTop())
            {
                await model.MergeAsync(group, kept);
            }
        }, "secondary");
        done.Name = "DuplicateDone";
        var separate = SettingsLayout.Button(HealthTexts.DifferentTracks, async () =>
        {
            if (host.TryCloseTop())
            {
                await model.SeparateAsync(group);
            }
        });
        separate.Name = "DuplicateSeparate";
        var title = SettingsLayout.Heading(HealthTexts.GroupTitle);
        AutomationProperties.SetName(title, $"{HealthTexts.GroupTitle}, {kept.Title}, {kept.Artist}");
        return new BottomSheet(new StackPanel { Children = { title, SettingsLayout.Text($"{kept.Title} · {kept.Artist}", "Subhead") } },
            body, new StackPanel { Children = { done, separate } });

        void Select(DuplicateCopy chosen)
        {
            kept = chosen;
            foreach (var (copy, row) in rows)
            {
                row.IsOn = copy == chosen;
            }
        }
    }
}
