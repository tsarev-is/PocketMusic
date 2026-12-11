using Avalonia.Automation;
using Avalonia.Controls;
using PocketMusic.Core.Library.Ui;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Shell;

namespace PocketMusic.Library;

internal sealed class LibraryListOptions(LibraryScreenModel model, Action<ListState> change)
{
    private LibraryActions actions => model.Actions;

    internal void ShowSort()
    {
        if (actions.Sheets is not { } sheet) return;
        var spec = model.MakeSpec();
        var body = new StackPanel { Spacing = 4 };
        foreach (var sort in model.Target is ArtistRef ? new[] { ListSort.Year, ListSort.Name } : SortCatalog.Options(spec.Section))
            body.Children.Add(Choice(LibraryLabels.Sort(sort), "sort", spec.State.Sort == sort, () => change(model.MakeSpec().State with { Sort = sort })));
        foreach (var desc in new[] { false, true }) body.Children.Add(Choice(desc ? Strings.LibDescending : Strings.LibAscending, "direction",
            spec.State.Descending == desc, () => change(model.MakeSpec().State with { Descending = desc })));
        sheet.Show(new BottomSheet(PlayerSheets.Header(Strings.LibSort), body, Ui.Button(Strings.LibDone, () => sheet.TryCloseTop())));
    }

    private static RadioButton Choice(string text, string group, bool selected, Action choose)
    {
        var radio = new RadioButton { Content = Ui.Text(text, "Body", 2), GroupName = group, IsChecked = selected };
        AutomationProperties.SetName(radio, text);
        radio.Classes.Add("choice");
        radio.Click += (_, _) => choose();
        return radio;
    }

    internal async Task ShowFilters()
    {
        if (actions.Sheets is not { } sheet) return;
        var spec = model.MakeSpec();
        var body = new StackPanel();
        void Add(string text, bool on, Func<FilterSet, bool, FilterSet> set)
        {
            var check = new CheckBox { Content = text, IsChecked = on, Classes = { "row" } };
            AutomationProperties.SetName(check, text);
            check.IsCheckedChanged += (_, _) =>
            {
                var state = model.MakeSpec().State;
                change(state with { Filters = set(state.Active, check.IsChecked == true) });
            };
            body.Children.Add(check);
        }
        if (model.Target is PlaylistRef)
            Add(Strings.LibShowHidden, spec.State.Active.ShowHidden, (f, b) => f with { ShowHidden = b });
        else
        {
            body.Children.Add(Ui.Text(Strings.LibFormat, "Headline"));
            foreach (var format in await actions.Catalogue.FormatsAsync())
                Add(Core.Presentation.FormatLabel.Of(format, null), spec.State.Active.Formats?.Contains(format) == true,
                    (f, b) => f with { Formats = b ? [.. (f.Formats ?? []), format] : f.Formats?.Where(x => x != format).ToArray() });
            Add(Strings.LibOnlyFavorites, spec.State.Active.OnlyFavorite, (f, b) => f with { OnlyFavorite = b });
            if (spec.Section == Section.Albums)
                Add(Texts.AccountTransferTexts.SavedFilter, spec.State.Active.SavedInServices, (f, b) => f with { SavedInServices = b });
            if (spec.Section == Section.Tracks) Add(Strings.LibWithLyrics, spec.State.Active.WithLyrics, (f, b) => f with { WithLyrics = b });
        }
        sheet.Show(new BottomSheet(PlayerSheets.Header(Strings.Filters), body, Ui.Button(Strings.LibDone, () => sheet.TryCloseTop())));
    }
}
