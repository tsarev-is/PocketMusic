using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Texts;

namespace PocketMusic.Shell;

/// <summary>
/// One tab of the bottom bar with its stack.
/// </summary>
public sealed partial class TabViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    [NotifyPropertyChangedFor(nameof(HasDot))]
    private bool _isSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    [NotifyPropertyChangedFor(nameof(HasDot))]
    private bool _needsAttention;

    /// <summary>
    /// Creates a tab.
    /// </summary>
    /// <param name="id">
    /// Which tab.
    /// </param>
    /// <param name="root">
    /// Its root page.
    /// </param>
    /// <param name="position">
    /// Position in the bar, from 1.
    /// </param>
    /// <param name="count">
    /// Number of tabs.
    /// </param>
    public TabViewModel(TabId id, ShellPage root, int position, int count)
    {
        Id = id;
        Stack = new TabStack(root);
        Position = position;
        Count = count;
    }

    /// <summary>
    /// Gets which tab this is.
    /// </summary>
    public TabId Id { get; }

    /// <summary>
    /// Gets the stack of the tab.
    /// </summary>
    public TabStack Stack { get; }

    /// <summary>
    /// Gets the position in the bar, from 1.
    /// </summary>
    public int Position { get; }

    /// <summary>
    /// Gets the number of tabs.
    /// </summary>
    public int Count { get; }

    /// <summary>
    /// Gets the caption under the icon.
    /// </summary>
    public string Title => TitleOf(Id);

    /// <summary>
    /// Gets the icon.
    /// </summary>
    public string Glyph => Id switch
    {
        TabId.Home => Icons.Home,
        TabId.Search => Icons.Search,
        _ => Icons.LibraryMusic,
    };

    /// <summary>
    /// Gets whether the dot is shown on the icon: the open tab shows itself what waits for the owner.
    /// </summary>
    public bool HasDot => NeedsAttention && !IsSelected;

    /// <summary>
    /// Gets the name TalkBack reads: «Поиск, вкладка, 2 из 3»; with the dot «Библиотека, есть загрузки, требующие внимания,
    /// вкладка, 3 из 3».
    /// </summary>
    public string AccessibleName => ShellTexts.TabName(HasDot ? DownloadTexts.TabAttention(Title) : Title, Position, Count);

    /// <summary>
    /// Gets the title of a tab.
    /// </summary>
    /// <param name="id">
    /// The tab.
    /// </param>
    /// <returns>
    /// «Главная», «Поиск» or «Библиотека».
    /// </returns>
    public static string TitleOf(TabId id) => id switch
    {
        TabId.Home => ShellTexts.Home,
        TabId.Search => ShellTexts.Search,
        _ => ShellTexts.Library,
    };
}
