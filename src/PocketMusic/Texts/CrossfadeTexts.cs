using System.Globalization;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of «Кроссфейд» and «Мягкая пауза и перемотка» in «Воспроизведение».
/// </summary>
public static class CrossfadeTexts
{
    /// <summary>
    /// The row, its value while the crossfade is off, its hint and the switch of the soft fades.
    /// </summary>
    internal const string Title = "Кроссфейд",
        Off = "Выключен",
        Hint = "Альбомы по порядку играют без наплыва",
        Smooth = "Плавные переходы",
        SmoothHint = "Переход начинается, где трек затихает; длина зависит от темпа и тональности",
        SoftFades = "Мягкая пауза и перемотка";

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
        seconds <= 0 ? Off : seconds.ToString(CultureInfo.InvariantCulture) + " с";
}
