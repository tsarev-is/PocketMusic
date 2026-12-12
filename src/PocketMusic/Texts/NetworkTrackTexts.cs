using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Text;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of the tracks outside the collection that the radio and the mixes play by a stream.
/// </summary>
public static class NetworkTrackTexts
{
    internal const string FromNetwork = "из сети",
        Title = "Новое из сети",
        Hint = "Треки, которых нет в коллекции, играют по сети. Наружу уходит только ID трека",
        Operation = "Поток трека из сети",
        NeedsNetwork = "Нужна сеть",
        SwitchedOff = "Выключено в настройках",
        Download = "Скачать",
        Wish = "В желаемое",
        Why = "Почему этот трек",
        WifiAndMobile = "Wi-Fi и мобильные",
        WifiOnly = "Только Wi-Fi",
        Off = "Выключено",
        Cache = "Кэш треков из сети",
        CacheHint = "Сыгранное не скачивается заново. Когда места не хватает, удаляются треки, которые давно не играли",
        Offline = "Нет сети. Играем из коллекции";

    /// <summary>
    /// Names a value of «Новое из сети».
    /// </summary>
    /// <param name="mode">
    /// The value.
    /// </param>
    /// <returns>
    /// The text of the choice.
    /// </returns>
    public static string Mode(NetworkTrackMode mode) => mode switch
    {
        NetworkTrackMode.WifiOnly => WifiOnly,
        NetworkTrackMode.Off => Off,
        _ => WifiAndMobile,
    };

    /// <summary>
    /// Says why a track cannot play now.
    /// </summary>
    /// <param name="refusal">
    /// What stands in the way.
    /// </param>
    /// <returns>
    /// The line under the title, or <see langword="null"/> when the track can play.
    /// </returns>
    public static string? Refusal(NetworkTrackRefusal refusal) => refusal switch
    {
        NetworkTrackRefusal.None => null,
        NetworkTrackRefusal.Off => SwitchedOff,
        _ => NeedsNetwork,
    };

    /// <summary>
    /// Names a limit of the cache.
    /// </summary>
    /// <param name="megabytes">
    /// The limit.
    /// </param>
    /// <returns>
    /// «500 МБ» or «1 ГБ».
    /// </returns>
    public static string CacheLimit(int megabytes) => megabytes >= 1024 ? $"{megabytes / 1024} ГБ" : $"{megabytes} МБ";

    /// <summary>
    /// Says that an edition was saved without its network tracks.
    /// </summary>
    /// <param name="count">
    /// How many were left out.
    /// </param>
    /// <returns>
    /// The text of the snackbar.
    /// </returns>
    public static string SavedWithout(int count) =>
        $"Сохранено без {RuNumber.Format(count)} {(count % 10 == 1 && count % 100 != 11 ? "трека" : "треков")} из сети";
}
