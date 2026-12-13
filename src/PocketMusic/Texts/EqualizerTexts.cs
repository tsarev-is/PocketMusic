using PocketMusic.Core.Playback;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of the screen «Эквалайзер».
/// </summary>
public static class EqualizerTexts
{
    /// <summary>
    /// The screen, its row in «Воспроизведение», its item in the menu of «Сейчас играет» and its switch.
    /// </summary>
    internal static string Title => Strings.Equalizer_Title;
    internal static string Off => Strings.Equalizer_Off;
    internal static string Unavailable => Strings.Equalizer_Unavailable;
    internal static string Hint => Strings.Equalizer_Hint;
    internal static string Shared => Strings.Equalizer_Shared;
    internal static string SharedHint => Strings.Equalizer_SharedHint;
    internal static string Presets => Strings.Equalizer_Presets;
    internal static string Outputs => Strings.Equalizer_Outputs;
    internal static string Now => Strings.Equalizer_Now;
    internal static string Reset => Strings.Equalizer_Reset;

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
        EqualizerPreset.Flat => Strings.Equalizer_PresetFlat,
        EqualizerPreset.BassBoost => Strings.Equalizer_PresetBassBoost,
        EqualizerPreset.BassCut => Strings.Equalizer_PresetBassCut,
        EqualizerPreset.Voice => Strings.Equalizer_PresetVoice,
        EqualizerPreset.TrebleBoost => Strings.Equalizer_PresetTrebleBoost,
        _ => Strings.Equalizer_PresetCustom,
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
        EqualizerProfile.Speaker => Strings.Equalizer_ProfileSpeaker,
        EqualizerProfile.Car => Strings.Equalizer_ProfileCar,
        EqualizerProfile.Wired => Strings.Equalizer_ProfileWired,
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
        hertz < 1000
            ? Loc.Format(Strings.Equalizer_Hz, TextFormat.Number(hertz))
            : Loc.Format(Strings.Equalizer_KHz, TextFormat.Number(hertz / 1000m));

    /// <summary>
    /// The frequency as TalkBack says it: «125 герц», «2 килогерца».
    /// </summary>
    /// <param name="hertz">
    /// The centre of the band, Hz.
    /// </param>
    /// <returns>
    /// The spoken frequency.
    /// </returns>
    public static string SpokenFrequency(int hertz) => hertz < 1000 ? Loc.Count("Equalizer.Hertz", hertz) : Loc.Count("Equalizer.Kilohertz", hertz / 1000);

    /// <summary>
    /// The gain above a slider: «+3 дБ», «-0,5 дБ», «0 дБ».
    /// </summary>
    /// <param name="gain">
    /// The gain, dB.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string Gain(decimal gain) =>
        Loc.Format(Strings.Equalizer_Gain, (gain switch { > 0 => "+", < 0 => "−", _ => "" }) + TextFormat.Number(Math.Abs(gain)));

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
        var format = gain switch { > 0 => Strings.Equalizer_BandPlus, < 0 => Strings.Equalizer_BandMinus, _ => Strings.Equalizer_Band };
        return Loc.Format(format, SpokenFrequency(hertz), TextFormat.Number(Math.Abs(gain)));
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
    public static string Lower(int hertz) => Loc.Format(Strings.Equalizer_Lower, SpokenFrequency(hertz));

    /// <summary>
    /// The name of the button that raises a band.
    /// </summary>
    /// <param name="hertz">
    /// The centre of the band, Hz.
    /// </param>
    /// <returns>
    /// The name.
    /// </returns>
    public static string Raise(int hertz) => Loc.Format(Strings.Equalizer_Raise, SpokenFrequency(hertz));
}
