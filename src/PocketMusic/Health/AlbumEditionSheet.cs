using Avalonia.Controls;
using PocketMusic.Core.Library.Health;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;
using PocketMusic.Texts;

namespace PocketMusic.Health;

/// <summary>
/// The sheet «Какое это издание?»: the editions scattered tracks fit, each with its year, country, discs and how many of its tracks the library has;
/// «Собрать альбом» and «Оставить как есть» stay at the bottom while the editions scroll.
/// </summary>
internal static class AlbumEditionSheet
{
    /// <summary>
    /// Builds the sheet.
    /// </summary>
    /// <param name="item">
    /// The offer.
    /// </param>
    /// <param name="editions">
    /// Its editions, the likeliest first.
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
    internal static BottomSheet Create(HealthItem item, IReadOnlyList<AlbumEdition> editions, HealthCategoryViewModel model, SheetHost host)
    {
        var chosen = editions[0];
        var rows = new List<(AlbumEdition Edition, SettingsRow Row)>();
        var body = new StackPanel { Name = "AlbumEditions" };
        foreach (var edition in editions)
        {
            var row = new SettingsRow(edition.Title, HealthTexts.ThisEdition, () => Select(edition), HealthTexts.EditionOn, HealthTexts.EditionOff)
            {
                Description = HealthTexts.Edition(edition),
                Name = "AlbumEdition" + rows.Count,
            };
            rows.Add((edition, row));
            body.Children.Add(row);
        }

        Select(chosen);
        var gather = SettingsLayout.Button(HealthTexts.GatherAlbum, async () =>
        {
            if (host.TryCloseTop())
            {
                await model.GatherAsync(item, chosen);
            }
        }, "secondary");
        gather.Name = "AlbumGather";
        var keep = SettingsLayout.Button(HealthTexts.KeepNames, async () =>
        {
            if (host.TryCloseTop())
            {
                await model.KeepScatteredAsync(item);
            }
        });
        keep.Name = "AlbumKeep";
        var title = new SheetTitle(SettingsLayout.Text(HealthTexts.WhichEdition, "Title1"), SettingsLayout.Text($"{item.Title} · {item.Subtitle}", "Subhead"),
            $"{HealthTexts.WhichEdition}, {item.Title}, {item.Subtitle}");
        return new BottomSheet(title, body, new StackPanel { Children = { gather, keep } });

        void Select(AlbumEdition edition)
        {
            chosen = edition;
            foreach (var (candidate, row) in rows)
            {
                row.IsOn = candidate == edition;
            }
        }
    }
}
