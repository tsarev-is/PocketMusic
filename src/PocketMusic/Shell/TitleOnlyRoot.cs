using Avalonia.Automation;
using Avalonia.Controls;
using PocketMusic.DesignSystem.Controls;

namespace PocketMusic.Shell;

/// <summary>
/// The root of a tab whose screens are not in the app yet: its header only.
/// </summary>
/// <param name="Title">
/// The tab's title.
/// </param>
public sealed record TitleOnlyRoot(string Title)
{
    /// <summary>
    /// Creates the page of a tab.
    /// </summary>
    /// <param name="tab">
    /// The tab.
    /// </param>
    /// <returns>
    /// The page.
    /// </returns>
    public static ShellPage Page(TabId tab)
    {
        return new ShellPage(new TitleOnlyRoot(TabViewModel.TitleOf(tab)), model => View((TitleOnlyRoot)model));
    }

    private static Control View(TitleOnlyRoot model)
    {
        return new ScrollViewer { Content = new StackPanel { Children = { new RootHeader(model.Title, "RootHeader") } } };
    }
}
