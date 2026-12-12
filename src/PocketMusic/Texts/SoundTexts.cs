using PocketMusic.Core.Analysis;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Text;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of the sound analysis: the page of the settings and the part of the sheet «О треке».
/// </summary>
public static class SoundTexts
{
    /// <summary>
    /// The page «Анализ звучания».
    /// </summary>
    internal const string Title = "Анализ звучания",
        About = "Модель определяет темп, настроение, вокал и стили треков. Анализ идёт на телефоне, музыка и результаты никуда не отправляются.",
        Sources = "Файлы модели скачиваются с серверов Essentia и Hugging Face.",
        Operation = "Скачать модель",
        Model = "Модель",
        Cancel = "Отменить",
        Delete = "Удалить модель",
        Retry = "Повторить";

    /// <summary>
    /// The part «Звучание» of the sheet.
    /// </summary>
    internal const string Section = "Звучание",
        NotAnalyzed = "Звучание ещё не проанализировано",
        NoModel = "Скачайте модель анализа звучания",
        TooShort = "Слишком короткий для анализа звучания",
        Tempo = "Темп",
        Key = "Тональность",
        NoTempo = "Темп не определён",
        NoMood = "Настроение не определено",
        Unreadable = "Звучание не определено: файл не читается",
        Settings = "Настройки";

    /// <summary>
    /// The state of the model.
    /// </summary>
    internal static string Status(SoundModelState state, long received, long size) => state switch
    {
        SoundModelState.Downloading => $"Скачивание: {RuSize.Format(received)} из {RuSize.Format(size)}",
        SoundModelState.Installed => "Модель установлена",
        SoundModelState.Outdated => "Доступна новая модель",
        SoundModelState.Damaged => "Файл модели повреждён",
        SoundModelState.NoNetwork => "Нет сети",
        SoundModelState.ServerUnavailable => "Сервер недоступен",
        SoundModelState.NoSpace => $"Мало места: нужно ≈ {RuSize.Format(size)}",
        SoundModelState.Interrupted => "Скачивание прервано",
        _ => "Модель не установлена",
    };

    /// <summary>
    /// The one button of the page.
    /// </summary>
    internal static string Action(SoundModelState state, long size) => state switch
    {
        SoundModelState.Downloading => Cancel,
        SoundModelState.Installed => Delete,
        SoundModelState.Outdated => $"Скачать (≈ {RuSize.Format(size)})",
        SoundModelState.Damaged => "Скачать снова",
        SoundModelState.NoNetwork or SoundModelState.ServerUnavailable => Retry,
        SoundModelState.NoSpace => "Освободить место",
        SoundModelState.Interrupted => "Продолжить",
        _ => $"{Operation} (≈ {RuSize.Format(size)})",
    };

    private static readonly string[] Notes =
        ["до", "до-диез", "ре", "ми-бемоль", "ми", "фа", "фа-диез", "соль", "ля-бемоль", "ля", "си-бемоль", "си"];

    internal static string KeyName(TransitionAnalysis facts) => Notes[facts.Key] + (facts.Minor ? " минор" : " мажор");

    internal static string TempoValue(double bpm) => $"{RuNumber.Format((decimal)Math.Round(bpm))} BPM";

    internal static string Progress(long done, long total) => $"{Title}: {RuNumber.Format(done)} из {RuNumber.Format(total)}";

    /// <summary>
    /// How a track sounds in one line: «124 BPM · Энергичное · С вокалом · Synth-pop, Electro». What the models could not tell (no steady beat, no
    /// likely mood) is named, so that the line never looks unfinished.
    /// </summary>
    internal static string Describe(TrackSound sound, bool separateTempo = false)
    {
        var parts = new List<string>();
        if (sound.Bpm is not > 0) parts.Add(NoTempo);
        else if (!separateTempo) parts.Add(TempoValue(sound.Bpm.Value));
        parts.Add(Mood(sound) ?? NoMood);
        if (sound.Voice is { } voice) parts.Add(voice >= 0.5 ? "С вокалом" : "Инструментал");
        // The surest style, and up to two more the model means as well.
        var styles = (sound.Styles ?? []).Where((style, i) => i == 0 || i < 3 && style.Score >= 0.1).Select(style => style.Name.Split("---")[^1]).ToList();
        if (styles.Count > 0) parts.Add(string.Join(", ", styles));
        return string.Join(" · ", parts);
    }

    // The surest of the five moods. When none is likely, the energy says at least whether the track is calm.
    private static string? Mood(TrackSound sound)
    {
        if (sound.Moods is { } moods)
        {
            var (label, score) = new[]
            {
                ("Спокойное", moods.Relaxed), ("Весёлое", moods.Happy), ("Грустное", moods.Sad), ("Агрессивное", moods.Aggressive), ("Для вечеринки", moods.Party),
            }.MaxBy(mood => mood.Item2);
            if (score >= 0.5) return label;
        }

        return sound.Arousal switch { >= 5.5 => "Энергичное", <= 4.5 => "Спокойное", _ => null };
    }

    /// <summary>
    /// What the sheet says about the sound of a track.
    /// </summary>
    /// <param name="sound">
    /// What is stored.
    /// </param>
    /// <param name="hasModel">
    /// Whether the model is on the phone.
    /// </param>
    /// <param name="analysisState">
    /// The outcome of the audio analysis of the file.
    /// </param>
    /// <returns>
    /// The line, and whether the owner has to download the model first.
    /// </returns>
    internal static (string Text, bool NeedsModel) Line(TrackSound sound, bool hasModel, string? analysisState) => sound.State switch
    {
        SoundState.Done => (Describe(sound, separateTempo: true), false),
        SoundState.TooShort => (TooShort, false),
        SoundState.Failed or SoundState.Unsupported => (Unreadable, false),
        _ when analysisState is AnalysisState.Failed or AnalysisState.Unsupported => (Unreadable, false),
        _ => hasModel ? (NotAnalyzed, false) : (NoModel, true),
    };
}
