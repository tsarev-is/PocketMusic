using PocketMusic.Core.Resources;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Playback.Car;

/// <summary>
/// The texts of the tree and of the errors shown by Android Auto.
/// </summary>
public static class CarTexts
{
    /// <summary>
    /// The second line of a track outside the collection.
    /// </summary>
    public static string FromNetwork => CoreStrings.Car_FromNetwork;

    /// <summary>
    /// The folders of the tree.
    /// </summary>
    public static string Home => CoreStrings.Car_Home;

    public static string Playlists => CoreStrings.Car_Playlists;

    public static string Library => CoreStrings.Car_Library;

    public static string Continue => CoreStrings.Car_Continue;

    public static string MyRadio => CoreStrings.Car_MyRadio;

    public static string Liked => CoreStrings.Car_Liked;

    public static string Recent => CoreStrings.Car_Recent;

    public static string Artists => CoreStrings.Car_Artists;

    public static string Albums => CoreStrings.Car_Albums;

    public static string Tracks => CoreStrings.Car_Tracks;

    /// <summary>
    /// The first rows of a list and the mark of an edition that came out today.
    /// </summary>
    public static string Play => CoreStrings.Car_Play;

    public static string Shuffle => CoreStrings.Car_Shuffle;

    public static string NewEdition => CoreStrings.Car_NewEdition;

    /// <summary>
    /// The buttons beside the transport.
    /// </summary>
    public static string Like => CoreStrings.Car_Like;

    public static string Unlike => CoreStrings.Car_Unlike;

    /// <summary>
    /// The button of an episode that goes back 15 seconds.
    /// </summary>
    public static string Back15 => CoreStrings.Car_Back15;

    /// <summary>
    /// The button of an episode that goes forward 30 seconds.
    /// </summary>
    public static string Forward30 => CoreStrings.Car_Forward30;

    public static string ShuffleOn => CoreStrings.Car_ShuffleOn;

    public static string ShuffleOff => CoreStrings.Car_ShuffleOff;

    public static string RepeatAll => CoreStrings.Car_RepeatAll;

    public static string RepeatOne => CoreStrings.Car_RepeatOne;

    public static string RepeatOff => CoreStrings.Car_RepeatOff;

    /// <summary>
    /// The chosen item has nothing that can play now.
    /// </summary>
    public static string Unavailable => CoreStrings.Car_Unavailable;

    /// <summary>
    /// The answer to a voice query that matches nothing.
    /// </summary>
    /// <param name="query">
    /// The query.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string NotFound(string query) => CoreText.Format(CoreStrings.Car_NotFound, query.Trim());

    /// <summary>
    /// What plays after a track of the search results was chosen.
    /// </summary>
    /// <param name="query">
    /// The query.
    /// </param>
    /// <returns>
    /// The name in «Играет из», the same as in the search of the app.
    /// </returns>
    public static string SearchSource(string query) => CoreText.Format(CoreStrings.Car_SearchSource, query.Trim());

    /// <summary>
    /// The numbers of the items in one part of a long list.
    /// </summary>
    /// <param name="first">
    /// The number of the first item, from 1.
    /// </param>
    /// <param name="last">
    /// The number of the last item.
    /// </param>
    /// <returns>
    /// «101...200».
    /// </returns>
    public static string Range(int first, int last) => TextFormat.Number(first) + "…" + TextFormat.Number(last);

    /// <summary>
    /// The letters of one part of an alphabetical list.
    /// </summary>
    /// <param name="first">
    /// The letter of the first item.
    /// </param>
    /// <param name="last">
    /// The letter of the last item.
    /// </param>
    /// <returns>
    /// «А...Г», or «А» when the part has one letter.
    /// </returns>
    public static string Letters(string first, string last) => first == last ? first : first + "…" + last;
}
