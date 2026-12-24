using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of the tracks outside the collection that the radio and the mixes play by a stream.
/// </summary>
public static class NetworkTrackTexts
{
    internal static string FromNetwork => Strings.NetworkTracks_FromNetwork;
    internal static string Title => Strings.NetworkTracks_Title;
    internal static string Hint => Strings.NetworkTracks_Hint;
    internal static string Operation => Strings.NetworkTracks_Operation;
    internal static string NeedsNetwork => Strings.NetworkTracks_NeedsNetwork;
    internal static string SwitchedOff => Strings.NetworkTracks_SwitchedOff;
    internal static string Download => Strings.NetworkTracks_Download;
    internal static string Wish => Strings.NetworkTracks_Wish;
    internal static string Why => Strings.NetworkTracks_Why;
    internal static string WifiAndMobile => Strings.NetworkTracks_WifiAndMobile;
    internal static string WifiOnly => Strings.NetworkTracks_WifiOnly;
    internal static string Off => Strings.NetworkTracks_Off;
    internal static string Cache => Strings.NetworkTracks_Cache;
    internal static string CacheHint => HostFeatures.Current.IsPhone ? Strings.NetworkTracks_CacheHint : Strings.NetworkTracks_CacheHintComputer;
    internal static string KeepReplayed => Strings.NetworkTracks_KeepReplayed;
    internal static string KeepReplayedHint => HostFeatures.Current.IsPhone ? Strings.NetworkTracks_KeepReplayedHint : Strings.NetworkTracks_KeepReplayedHintComputer;
    internal static string Offline => Strings.NetworkTracks_Offline;

    /// <summary>
    /// The line of the player from the press on a track from the network until it sounds.
    /// </summary>
    internal static string Loading => Strings.NetworkTracks_Loading;

    /// <summary>
    /// Names a value of «Новое из сети». A computer has no mobile network to tell apart: there it is only on or off.
    /// </summary>
    /// <param name="mode">
    /// The value.
    /// </param>
    /// <returns>
    /// The text of the choice.
    /// </returns>
    public static string Mode(NetworkTrackMode mode) => mode switch
    {
        NetworkTrackMode.Off => Off,
        _ when !HostFeatures.Current.IsPhone => Strings.NetworkTracks_On,
        NetworkTrackMode.WifiOnly => WifiOnly,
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
    public static string CacheLimit(int megabytes) => megabytes >= 1024
        ? Loc.Format(Strings.NetworkTracks_CacheGigabytes, megabytes / 1024)
        : Loc.Format(Strings.NetworkTracks_CacheMegabytes, megabytes);

    /// <summary>
    /// The explanation of «Запас новой музыки» with the number of tracks that play at once.
    /// </summary>
    /// <param name="ready">
    /// How many are ready.
    /// </param>
    /// <returns>
    /// «Новое для подборок и радио загружается заранее ... Готово: 34 трека»; without ready tracks only the explanation.
    /// </returns>
    internal static string CacheHintWith(int ready) => ready > 0 ? Loc.Format(Strings.NetworkTracks_CacheReady, CacheHint, Nouns.Track.Count(ready)) : CacheHint;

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
        Loc.Format(Loc.Plural("NetworkTracks.SavedWithout").Form(count), TextFormat.Number(count));
}
