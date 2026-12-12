using System.Globalization;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of «Кроссфейд» and «Мягкая пауза и перемотка» in «Воспроизведение».
/// </summary>
public static class CrossfadeTexts
{
    /// <summary>
    /// The row, its value while the crossfade is off, its hint and the switch of the soft fades.
    /// </summary>
    internal static string Title => Strings.Crossfade_Title;
    internal static string Off => Strings.Crossfade_Off;
    internal static string Hint => Strings.Crossfade_Hint;
    internal static string Smooth => Strings.Crossfade_Smooth;
    internal static string SmoothHint => Strings.Crossfade_SmoothHint;
    internal static string SoftFades => Strings.Crossfade_SoftFades;

    /// <summary>
    /// The value of the row and the name of a choice.
    /// </summary>
    /// <param name="seconds">
    /// The length of the crossfade, 0 while it is off.
    /// </param>
    /// <returns>
    /// «Выключен» or «6 с».
    /// </returns>
    public static string Value(int seconds) =>
        seconds <= 0 ? Off : Loc.Format(Strings.Crossfade_Seconds, seconds.ToString(CultureInfo.InvariantCulture));
}
