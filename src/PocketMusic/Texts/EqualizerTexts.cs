using PocketMusic.Core.Playback;
using PocketMusic.Core.Text;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of the screen «Эквалайзер».
/// </summary>
public static class EqualizerTexts
{
    private static readonly RuPlural Hertz = new("герц", "герца", "герц");
    private static readonly RuPlural Kilohertz = new("килогерц", "килогерца", "килогерц");

    /// <summary>
    /// The screen, its row in «Воспроизведение», its item in the menu of «Сейчас играет» and its switch.
    /// </summary>
    internal const string Title = "Эквалайзер",
        Off = "Выключен",
        Unavailable = "Эквалайзер недоступен на этом устройстве",
        Hint = "Изменения слышны сразу. Если в телефоне включён системный эквалайзер, он звучит вместе с этим.",
        Shared = "Одна настройка для всех",
        SharedHint = "Одинаково для динамика, наушников, Bluetooth и машины",
        Presets = "Предустановки",
        Outputs = "Вывод звука",
        Now = "сейчас",
        Reset = "Сбросить";

    /// <summary>
    /// The name of a preset on its chip and in the row of the settings.
    /// </summary>
    /// <param name="preset">
    /// The preset.
    /// </param>
    /// <returns>
    /// The name.
    /// </returns>
    public static string Preset(EqualizerPreset preset) => preset switch
    {
        EqualizerPreset.Flat => "Ровно",
        EqualizerPreset.BassBoost => "Больше баса",
        EqualizerPreset.BassCut => "Меньше баса",
        EqualizerPreset.Voice => "Голос",
        EqualizerPreset.TrebleBoost => "Больше высоких",
        _ => "Своя",
    };

    /// <summary>
    /// The name of a segment.
    /// </summary>
    /// <param name="profile">
    /// The kind of output.
    /// </param>
    /// <returns>
    /// The name.
    /// </returns>
    public static string Profile(EqualizerProfile profile) => profile switch
    {
        EqualizerProfile.Speaker => "Динамик",
        EqualizerProfile.Car => "Машина",
        EqualizerProfile.Wired => "Наушники",
        _ => "Bluetooth",
    };

    /// <summary>
    /// The frequency under a slider: «125 Гц», «1 кГц».
    /// </summary>
    /// <param name="hertz">
    /// The centre of the band, Hz.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string Frequency(int hertz) =>
        hertz < 1000 ? $"{RuNumber.Format(hertz)}\u00A0Гц" : $"{RuNumber.Format(hertz / 1000m)}\u00A0кГц";

    /// <summary>
    /// The frequency as TalkBack says it: «125 герц», «2 килогерца».
    /// </summary>
    /// <param name="hertz">
    /// The centre of the band, Hz.
    /// </param>
    /// <returns>
    /// The spoken frequency.
    /// </returns>
    public static string SpokenFrequency(int hertz) => hertz < 1000 ? Hertz.Count(hertz) : Kilohertz.Count(hertz / 1000);

    /// <summary>
    /// The gain above a slider: «+3 дБ», «−0,5 дБ», «0 дБ».
    /// </summary>
    /// <param name="gain">
    /// The gain, dB.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string Gain(decimal gain) =>
        (gain switch { > 0 => "+", < 0 => "−", _ => "" }) + RuNumber.Format(Math.Abs(gain)) + "\u00A0дБ";

    /// <summary>
    /// A band as TalkBack says it: «125 герц, плюс 0,5 дБ».
    /// </summary>
    /// <param name="hertz">
    /// The centre of the band, Hz.
    /// </param>
    /// <param name="gain">
    /// The gain, dB.
    /// </param>
    /// <returns>
    /// The spoken band.
    /// </returns>
    public static string SpokenBand(int hertz, decimal gain)
    {
        var sign = gain switch { > 0 => "плюс ", < 0 => "минус ", _ => "" };
        return $"{SpokenFrequency(hertz)}, {sign}{RuNumber.Format(Math.Abs(gain))} дБ";
    }

    /// <summary>
    /// The name of the button that lowers a band.
    /// </summary>
    /// <param name="hertz">
    /// The centre of the band, Hz.
    /// </param>
    /// <returns>
    /// The name.
    /// </returns>
    public static string Lower(int hertz) => $"Уменьшить, {SpokenFrequency(hertz)}";

    /// <summary>
    /// The name of the button that raises a band.
    /// </summary>
    /// <param name="hertz">
    /// The centre of the band, Hz.
    /// </param>
    /// <returns>
    /// The name.
    /// </returns>
    public static string Raise(int hertz) => $"Увеличить, {SpokenFrequency(hertz)}";
}
