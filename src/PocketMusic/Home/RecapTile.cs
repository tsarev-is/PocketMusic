using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using PocketMusic.Core.Recommendations.Recaps;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Texts;

namespace PocketMusic.Home;

/// <summary>
/// A card of the shelf «Итоги» on «Главная».
/// </summary>
internal sealed class RecapTile : MediaCard
{
    internal RecapTile(RecapSummary recap, string title, bool single) : base(title)
    {
        Name = "RecapTile" + recap.Id;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        MinHeight = 72;
        Width = single ? double.NaN : 240;
        var detail = recap.Delayed ? RecapTexts.Delayed : RecapTexts.Totals(recap);
        var face = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12, Margin = new Thickness(12, 10) };
        face.Place(new PmIcon { Text = Icons.BarChart }, 0);
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { Ui.Text(title, "Headline", 2) } };
        if (RecapTexts.Through(recap.Period) is { } through)
        {
            labels.Children.Add(Ui.Text(through, "Subhead", 2));
            title += ", " + through;
        }
        labels.Children.Add(Ui.Text(detail, "Subhead", 3));
        face.Place(labels, 1);
        Content = face;
        AutomationProperties.SetName(this, title + ", " + detail);
    }
}
