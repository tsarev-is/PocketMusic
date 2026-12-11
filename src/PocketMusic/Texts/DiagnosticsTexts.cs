using System.Globalization;
using PocketMusic.Core.Diagnostics;

namespace PocketMusic.Texts;

/// <summary>
/// Interface texts of «Диагностика» in Settings.
/// </summary>
public static class DiagnosticsTexts
{
    /// <summary>
    /// The row in «О приложении» and the heading of its sheet.
    /// </summary>
    public const string Title = "Диагностика";

    /// <summary>
    /// The heading of the list of earlier ends of the app.
    /// </summary>
    public const string ExitsHeading = "Последние завершения";

    /// <summary>
    /// The list is empty.
    /// </summary>
    public const string NoExits = "Завершений не было";

    /// <summary>
    /// The button that opens the system share sheet with the log archive.
    /// </summary>
    public const string Share = "Поделиться журналом";

    /// <summary>
    /// How many earlier ends the sheet shows.
    /// </summary>
    public const int Shown = 5;

    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    /// <summary>
    /// One earlier end: «сегодня, 14:07 · Приложение закрылось само, код 255».
    /// </summary>
    /// <param name="exit">
    /// The end as Android reported it.
    /// </param>
    /// <param name="now">
    /// The current time, for «сегодня» and «вчера».
    /// </param>
    /// <returns>
    /// The line.
    /// </returns>
    public static string Exit(ProcessExit exit, DateTimeOffset now) => When(exit.Time, now) + " · " + Reason(exit);

    /// <summary>
    /// What ended the app, in the owner's words.
    /// </summary>
    /// <param name="exit">
    /// The end as Android reported it.
    /// </param>
    /// <returns>
    /// The reason with its code or signal, when it has one.
    /// </returns>
    public static string Reason(ProcessExit exit)
    {
        var status = exit.Status.ToString(CultureInfo.InvariantCulture);
        return exit.Reason switch
        {
            ProcessExit.ExitSelf => "Приложение закрылось само, код " + status,
            ProcessExit.Signaled => "Аварийное завершение, сигнал " + status,
            ProcessExit.Crash => "Ошибка в приложении",
            ProcessExit.CrashNative => "Аварийное завершение в системной библиотеке",
            ProcessExit.Anr => "Приложение не отвечало",
            ProcessExit.LowMemory => "Системе не хватило памяти",
            ProcessExit.UserRequested or ProcessExit.UserStopped => "Остановлено вручную",
            9 => "Система остановила из-за нагрузки",
            15 or 16 => "Обновление приложения",
            _ => "Закрыто системой",
        };
    }

    private static string When(DateTimeOffset time, DateTimeOffset now)
    {
        var local = time.ToLocalTime();
        var today = now.ToLocalTime().Date;
        var clock = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (local.Date == today) return "сегодня, " + clock;
        if (local.Date == today.AddDays(-1)) return "вчера, " + clock;
        var day = local.Year == today.Year ? local.ToString("d MMMM", Russian) : local.ToString("d MMMM yyyy", Russian);
        return day + ", " + clock;
    }
}
