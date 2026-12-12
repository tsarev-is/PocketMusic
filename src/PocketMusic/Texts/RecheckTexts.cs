using System.Globalization;
using PocketMusic.Core.Acquisition.WishlistRecheck;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Text;
using PocketMusic.Core.Upgrades;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of «Перепроверка желаемого»: the switch and the last pass in «Желаемое», the sheet «Что уходит наружу» and the row of «Внешние
/// сервисы».
/// </summary>
public static class RecheckTexts
{
    internal const string Operation = "Перепроверка желаемого",
        Switch = "Перепроверять ночью",
        ServiceHint = "Ночью на Wi-Fi: исполнитель и название из «Желаемого» в YouTube Music, SoundCloud, Bandcamp и Soulseek",
        Label = "Перепроверка",
        SheetTitle = "Что уходит наружу",
        Sends = "Исполнитель и название каждого трека или альбома из «Желаемого», затем ID выбранной копии.",
        Where = "Куда",
        When = "Ночью с 01:00 до 06:00: на Wi-Fi без тарификации, на зарядке и пока не играет музыка.",
        Downloads = "Уверенные находки скачиваются сами в пределах дневного лимита. Остальное ждёт вашего выбора.",
        Never = "Прослушивания, отметки ♥, коллекция и история поиска не отправляются никогда.",
        TurnOn = "Включить",
        NotNow = "Не сейчас",
        Limit = "Дневной лимит",
        Mode = "Режим",
        Any = "Любая копия",
        Better = "Копия лучше",
        NextNight = "Продолжится ночью",
        Mismatch = "Похоже, это другая запись",
        AddAnyway = "Добавить в библиотеку",
        Listen = "Послушать новую",
        OwnedBelow = "в коллекции ниже цели",
        Running = "Перепроверка идёт";

    /// <summary>
    /// What happens with a service, for the sheet.
    /// </summary>
    internal static string Service(OutboundProvider provider, RecheckService state)
    {
        var name = provider switch
        {
            OutboundProvider.YouTubeMusic => "YouTube Music",
            OutboundProvider.SoundCloud => "SoundCloud",
            OutboundProvider.Bandcamp => "Bandcamp",
            _ => "Soulseek",
        };
        return name + ": " + state switch
        {
            RecheckService.Used => "используется",
            RecheckService.Off => "источник выключен, не используется",
            RecheckService.SignedOut => "вход не выполнен, не используется",
            _ => "используется, только пока приложение уже подключено к нему",
        };
    }

    /// <summary>
    /// «Экономный · 5 элементов, 50 МБ».
    /// </summary>
    internal static string LimitOf(DailyLimitPreset preset) =>
        (preset == DailyLimitPreset.Normal ? "Обычный" : "Экономный") + " · " + new RuPlural("элемент", "элемента", "элементов").Count(preset.Items)
            + ", " + RuSize.Format(preset.Bytes);

    /// <summary>
    /// «Последняя перепроверка: сегодня 03:12 · проверено 12 · скачивается 2 · ждут выбора 1».
    /// </summary>
    /// <param name="run">
    /// The last pass.
    /// </param>
    /// <param name="running">
    /// Whether a pass runs now.
    /// </param>
    /// <param name="now">
    /// The present moment, in the time of the phone.
    /// </param>
    /// <returns>
    /// The line under the switch.
    /// </returns>
    internal static string Summary(RecheckRun run, bool running, DateTimeOffset now)
    {
        var at = (run.FinishedAt ?? run.StartedAt).ToOffset(now.Offset);
        var day = at.Date == now.Date ? "сегодня" : at.Date == now.Date.AddDays(-1) ? "вчера" : at.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
        var parts = new List<string>
        {
            running && run.FinishedAt is null ? Running : $"Последняя перепроверка: {day} {at.ToString("HH:mm", CultureInfo.InvariantCulture)}",
            $"проверено {run.Checked}",
        };
        if (run.Queued > 0)
            parts.Add($"скачивается {run.Queued}");
        if (run.Choice > 0)
            parts.Add($"ждут выбора {run.Choice}");
        if (run.BelowTarget > 0)
            parts.Add($"ниже цели {run.BelowTarget}");
        if (!running && Stopped(run.Stop ?? RecheckStop.System) is { } reason)
            parts.Add("остановлено: " + reason);
        if (run.Bytes > 0)
            parts.Add("трафик " + RuSize.Format(run.Bytes));
        return string.Join(" · ", parts);
    }

    private static string? Stopped(RecheckStop stop) => stop switch
    {
        RecheckStop.Done => null,
        RecheckStop.Limit => "лимит на сегодня",
        RecheckStop.Music => "играла музыка",
        RecheckStop.Network => "не было Wi-Fi без тарификации",
        RecheckStop.Charging => "телефон сняли с зарядки",
        RecheckStop.Window => "закончилась ночь",
        RecheckStop.Consent => "перепроверка выключена",
        RecheckStop.Sources => "источники недоступны",
        _ => "прервал телефон",
    };
}
