using PocketMusic.Core.Text;
using PocketMusic.Core.Upgrades;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of «Улучшения»: the pilot of the quality upgrades and the marks for Soulseek.
/// </summary>
public static class UpgradeTexts
{
    internal const string Title = "Улучшения",
        Pilot = "Проба улучшений",
        PilotHint = "Приложение проверит на вашем списке, стоит ли искать копии лучше без нажатия",
        PilotIntro = "Выберите скачанные треки ниже цели качества. Приложение поищет для них копии лучше в YouTube Music и посчитает, есть ли от этого польза. Треков не из списка проба не касается.",
        PilotLimits = "Только на зарядке и в сети без тарификации, не больше 5 треков и 50 МБ в сутки.",
        NothingBelow = "Подходящих треков нет",
        NothingBelowText = "Пробе нужны скачанные из YouTube Music треки ниже цели качества",
        ConfirmList = "Подтвердить список",
        ChangeList = "Изменить список",
        Allow = "Разрешить пробу",
        NotNow = "Не сейчас",
        ConsentTitle = "Согласие на пробу",
        ConsentSends = "В YouTube Music уходят исполнитель и название треков из вашего списка, затем ID выбранной копии. История прослушиваний не отправляется.",
        ConsentGood = "Когда трек уже звучит хорошо, Pocket Music больше не ищет копию.",
        ConsentSwap = "Файл заменяется сам, только если проверка подтвердила ту же версию. Прежний файл 30 дней лежит в корзине.",
        ConsentStop = "Остановить пробу можно в любой момент.",
        Stop = "Остановить пробу",
        Report = "Итог пробы",
        CloseReport = "Закрыть итог",
        AwaitsCheck = "Пока недоступна",
        AwaitsCheckText = "Сравнение копий ещё настраивается. Пока оно не может само подтвердить ту же версию, каждая копия ждала бы вашего решения, и проба зря тратила бы трафик. Она станет доступна с обновлением приложения.",
        Decision = "Работа без нажатия",
        Passes = "Подходит для работы без нажатия",
        Failed = "Не удалось открыть улучшения";

    internal const string Marks = "Отметки Soulseek",
        MarksList = "Отмеченные для улучшения",
        MarksHint = "Поиск отмеченных треков, пока клиент Soulseek подключён",
        MarksConsentSends = "В сеть Soulseek уходят исполнитель и название отмеченных треков.",
        MarksConsentWhen = "Поиск идёт, только когда Soulseek уже подключён по другой причине, и не чаще, чем разрешает сервер. Сам он клиент не подключает.",
        MarksConsentPress = "Найденное появится в «Нужна проверка». Загрузка начнётся только по вашему нажатию.",
        MarksAllow = "Искать по отметкам",
        MarksLowYield = "Поиск по отметкам почти ничего не находит",
        MarksEmpty = "Отмеченных треков нет",
        MarksEmptyText = "Откройте «О треке» и выберите «Искать лучше в Soulseek»",
        MarkTrack = "Искать лучше в Soulseek",
        Marked = "Трек отмечен",
        MarkedButOff = "Трек отмечен. Поиск по отметкам выключен",
        OpenMarks = "Открыть",
        Unmark = "Убрать отметку",
        NotSuitable = "Не подходит",
        FindChanged = "Файл трека или копия уже другие. Посмотрите список снова";

    internal static string MarksValue(bool enabled, bool lowYield) => enabled ? "Включены" : lowYield ? "Выключены. " + MarksLowYield : "Выключены";

    internal static string MarkStatus(MarkState state) => state switch
    {
        MarkState.Found => "Найдена копия лучше",
        MarkState.NothingYet => "Пока ничего лучше",
        MarkState.AtTarget => "Уже звучит хорошо",
        MarkState.NotMeasured => "Качество ещё не измерено",
        _ => "Ждёт поиска",
    };

    internal static string Find(MarkFind find) => $"Soulseek: {find.Offered} вместо {find.Current} · {RuSize.Format(find.Size)}";

    internal static string Chosen(int tracks, long bytes) =>
        tracks == 0 ? "Ничего не выбрано" : $"Выбрано: {RuPlural.Track.Count(tracks)} · около {RuSize.Format(bytes)} трафика";

    internal static string Stage(PilotStatus status) => status.Stage switch
    {
        PilotStage.AwaitsCheck => AwaitsCheck,
        PilotStage.NoList => "Не начата",
        PilotStage.NeedsConsent => $"Список готов: {RuPlural.Track.Count(status.Tracks)}. Нужно ваше согласие",
        PilotStage.Measuring => $"Сначала измеряем обычные загрузки: {RuNumber.Format(Math.Min(status.BaselineSamples, UpgradePilot.LeastSamples))} из {UpgradePilot.LeastSamples}",
        PilotStage.Running => $"Проверено {RuNumber.Format(status.Done)} из {RuPlural.Track.Count(status.Tracks)}",
        _ => "Закончена",
    };

    internal static string Today(UpgradeDay day) =>
        $"{RuPlural.Track.Count(day.Tracks)} из {UpgradeLimits.Pilot.Tracks} · {RuSize.Format(day.Bytes)} из {RuSize.Format(UpgradeLimits.Pilot.Bytes)}";

    internal static string Route(UpgradeRoute route) => route == UpgradeRoute.Album ? "Альбомный трек вместо звука клипа" : "Лучший поток той же записи";

    internal static string Counts(RouteReport route) =>
        $"Ниже цели: {RuNumber.Format(route.Below)} · найдены копии: {RuNumber.Format(route.Available)} · та же версия: {RuNumber.Format(route.SameVersion)}"
        + $" · заменены: {RuNumber.Format(route.Applied)} · трафик {RuSize.Format(route.Bytes)} · запросы для треков на цели: {RuNumber.Format(route.RequestsOnTarget)}";

    internal static string Yield(RouteReport route) =>
        $"Улучшены {RuNumber.Format((decimal)Math.Round(route.Share * 100))} % треков"
        + (route.BytesPerUpgrade is { } bytes ? $" · {RuSize.Format(bytes)} на одно улучшение" : "");

    internal static string Decide(RouteDecision decision)
    {
        if (decision.Passed)
            return Passes;
        var reasons = new List<string>();
        if (decision.Failed.Count > 0)
            reasons.Add("Не включится: " + string.Join(", ", decision.Failed.Select(FailedThreshold)));
        if (decision.Missing.Count > 0)
            reasons.Add((decision.Failed.Count > 0 ? "Нет данных: " : "Не включится, нет данных: ") + string.Join(", ", decision.Missing.Select(MissingThreshold)));
        return string.Join(". ", reasons);
    }

    private static string FailedThreshold(PilotThreshold threshold) => threshold switch
    {
        PilotThreshold.Share => "улучшено меньше 15 % треков",
        PilotThreshold.Traffic => "больше 25 МБ на одно улучшение",
        PilotThreshold.FalseReplacements => "были ложные замены",
        PilotThreshold.OnTarget => "были запросы для хороших треков",
        _ => "обычные загрузки стали медленнее",
    };

    private static string MissingThreshold(PilotThreshold threshold) => threshold switch
    {
        PilotThreshold.Share => "доля улучшений",
        PilotThreshold.Traffic => "трафик на одно улучшение",
        PilotThreshold.FalseReplacements => "проверка на ложные замены",
        PilotThreshold.OnTarget => "запросы для хороших треков",
        _ => "скорость обычных загрузок",
    };

    internal static string Speed(PilotReport report) =>
        $"до пробы {Seconds(report.BaselineP95Ms)} · во время пробы {Seconds(report.PilotP95Ms)}";

    private static string Seconds(long? milliseconds) => milliseconds is { } ms ? RuNumber.Format(Math.Round(ms / 1000m, 1)) + " с" : "не измерено";
}
