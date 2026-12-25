using PocketMusic.Core.Library.Ui;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.Library;

internal static class LibraryLabels
{
    public static string Action(LibraryAction action) => action switch
    {
        LibraryAction.EditRules => Strings.Library_EditRules,
        LibraryAction.CopyPlaylist => Strings.Library_SaveAsCopy,
        LibraryAction.ToFolder => Strings.Library_ToFolder,
        LibraryAction.LessLike => RecommendationTexts.LessLike,
        LibraryAction.Never => RecommendationTexts.ExcludeArtist,
        LibraryAction.ExcludeFromRecommendations => RecommendationTexts.ExcludePlaylist,
        LibraryAction.Radio => EditionTexts.Radio,
        LibraryAction.SmartShuffle => EditionTexts.SmartShuffle,
        _ => Strings.ResourceManager.GetString("LibAction" + action)!,
    };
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
