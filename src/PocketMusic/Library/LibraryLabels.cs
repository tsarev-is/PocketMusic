using PocketMusic.Core.Library.Ui;
using PocketMusic.Resources;

namespace PocketMusic.Library;

internal static class LibraryLabels
{
    public static string Action(LibraryAction action) => Strings.ResourceManager.GetString("LibAction" + action)!;
    public static string Sort(ListSort sort) => Strings.ResourceManager.GetString("LibSort" + sort)!;
    public static string Section(Section section) => Strings.ResourceManager.GetString("LibSection" + section)!;
    public static string ReleaseType(string? type) => type switch
    {
        "ep" => "EP",
        "single" => Strings.LibSingle,
        "compilation" => Strings.LibCompilation,
        _ => Strings.LibSortAlbum,
    };
}
