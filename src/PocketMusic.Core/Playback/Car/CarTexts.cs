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
    public const string FromNetwork = "Из сети";

    /// <summary>
    /// The folders of the tree.
    /// </summary>
    public const string Home = "Главная", Playlists = "Плейлисты", Library = "Библиотека", Continue = "Продолжить", MyRadio = "Моё радио",
        Liked = "Любимое", Recent = "Недавно добавлено", Artists = "Исполнители", Albums = "Альбомы", Tracks = "Треки";

    /// <summary>
    /// The first rows of a list and the mark of an edition that came out today.
    /// </summary>
    public const string Play = "Играть", Shuffle = "Перемешать", NewEdition = "Новый выпуск";

    /// <summary>
    /// The buttons beside the transport.
    /// </summary>
    public const string Like = "В любимое", Unlike = "Убрать из любимого", ShuffleOn = "Включить перемешивание", ShuffleOff = "Выключить перемешивание",
        RepeatAll = "Повторять очередь", RepeatOne = "Повторять трек", RepeatOff = "Выключить повтор";

    /// <summary>
    /// The chosen item has nothing that can play now.
    /// </summary>
    public const string Unavailable = "Музыка сейчас недоступна";

    /// <summary>
    /// The answer to a voice query that matches nothing.
    /// </summary>
    /// <param name="query">
    /// The query.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string NotFound(string query) => "В коллекции не нашлось: " + query.Trim();

    /// <summary>
    /// What plays after a track of the search results was chosen.
    /// </summary>
    /// <param name="query">
    /// The query.
    /// </param>
    /// <returns>
    /// The name in «Играет из», the same as in the search of the app.
    /// </returns>
    public static string SearchSource(string query) => $"поиска „{query.Trim()}“";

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
    /// «101…200».
    /// </returns>
    public static string Range(int first, int last) => RuNumber.Format(first) + "…" + RuNumber.Format(last);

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
    /// «А…Г», or «А» when the part has one letter.
    /// </returns>
    public static string Letters(string first, string last) => first == last ? first : first + "…" + last;
}
