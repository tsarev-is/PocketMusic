using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Texts;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Shell;

/// <summary>
/// The root of «Библиотека» until the library screens: the title, «⋮» with the import and the overview of the collection.
/// </summary>
/// <param name="Overview">
/// The committed finds.
/// </param>
/// <param name="ImportEntry">
/// «Добавить файлы» and «Найти музыку на телефоне».
/// </param>
public sealed record LibraryRootViewModel(LibraryOverviewViewModel Overview, ImportEntryViewModel? ImportEntry);

/// <summary>
/// The view of <see cref="LibraryRootViewModel"/>.
/// </summary>
public sealed class LibraryRootView : DockPanel
{
    /// <summary>
    /// Creates the view.
    /// </summary>
    /// <param name="model">
    /// The root.
    /// </param>
    public LibraryRootView(LibraryRootViewModel model)
    {
        DataContext = model;
        var menu = Ui.IconButton(Icons.MoreVert, ImportTexts.More, () => ShowMenu(model));
        menu.Name = "MenuButton";
        menu.IsVisible = model.ImportEntry is not null;
        MenuButton = menu;
        var header = new RootHeader(ShellTexts.Library, "HeaderText", menu);
        SetDock(header, Dock.Top);
        Children.Add(header);

        var overview = new LibraryOverviewView { Name = "Overview", DataContext = model.Overview };
        if (model.ImportEntry is { } entry)
        {
            overview.SetEmptyAction(ImportTexts.AddFiles, entry.AddFilesCommand, ImportTexts.FindMusic, entry.FindMusicCommand);
        }

        Children.Add(new ScrollViewer { Content = overview });
    }

    /// <summary>
    /// Gets the button «⋮».
    /// </summary>
    public Button MenuButton { get; }

    private void ShowMenu(LibraryRootViewModel model)
    {
        if (model.ImportEntry is not { } entry || this.FindAncestorOfType<SheetHost>() is not { } sheets)
        {
            return;
        }

        var header = new TextBlock { Text = ImportTexts.MenuTitle };
        header.Classes.Add("TextTitle2");
        AutomationProperties.SetHeadingLevel(header, 1);
        var items = new StackPanel();
        foreach (var (label, command, name) in new (string, System.Windows.Input.ICommand, string)[]
        {
            (ImportTexts.AddFiles, entry.AddFilesCommand, "AddFilesRow"),
            (ImportTexts.FindMusic, entry.FindMusicCommand, "FindMusicRow"),
        })
        {
            var row = Ui.Button(label, () =>
            {
                if (sheets.TryCloseTop())
                {
                    command.Execute(null);
                }
            });
            row.MinHeight = 56;
            row.HorizontalAlignment = HorizontalAlignment.Stretch;
            row.HorizontalContentAlignment = HorizontalAlignment.Left;

            // A text button pads its label by 12; the row cancels that so its label lines up with the sheet title.
            row.Margin = new Thickness(-12, 0);
            row.Name = name;
            AutomationProperties.SetName(row, label);
            items.Children.Add(row);
        }

        sheets.Show(new BottomSheet(header, items), MenuButton);
    }
}
