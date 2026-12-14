using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of «Искать альбомы в лучшем качестве»: the switch with its sheet, and the better copies found.
/// </summary>
internal static class AlbumQualityTexts
{
    internal static string Operation => Strings.AlbumQuality_Operation;
    internal static string Switch => Strings.AlbumQuality_Switch;
    internal static string SwitchHint => Strings.AlbumQuality_SwitchHint;
    internal static string Prompt => Strings.AlbumQuality_Prompt;
    internal static string Sends => Strings.AlbumQuality_Sends;
    internal static string When => Loc.Format(Strings.AlbumQuality_When, TextFormat.Number(AlbumQualityCheck.PerDay));
    internal static string Result => Strings.AlbumQuality_Result;
    internal static string Never => Strings.AlbumQuality_Never;
    internal static string ServiceConnects => Strings.AlbumQuality_ServiceConnects;
    internal static string Found => Strings.AlbumQuality_Found;
    internal static string Refuse => Strings.AlbumQuality_Refuse;

    /// <summary>
    /// The line of an offer: «MP3 320 · Soulseek вместо Opus 138».
    /// </summary>
    internal static string Offer(AlbumQualityOffer offer) => Loc.Format(Strings.AlbumQuality_Offer, offer.Quality, offer.Source, offer.CurrentQuality);

    /// <summary>
    /// The button on the page of the album: «Есть копия лучше: MP3 320».
    /// </summary>
    internal static string AlbumButton(string quality) => Loc.Format(Strings.AlbumQuality_AlbumButton, quality);
}
