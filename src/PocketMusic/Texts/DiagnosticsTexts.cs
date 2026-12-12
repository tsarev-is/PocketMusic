using System.Globalization;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// Interface texts of «Диагностика» in Settings.
/// </summary>
public static class DiagnosticsTexts
{
    /// <summary>
    /// The row in «О приложении» and the heading of its sheet.
    /// </summary>
    public static string Title => Strings.Diagnostics_Title;

    /// <summary>
    /// The heading of the list of earlier ends of the app.
    /// </summary>
    public static string ExitsHeading => Strings.Diagnostics_ExitsHeading;

    /// <summary>
    /// The list is empty.
    /// </summary>
    public static string NoExits => Strings.Diagnostics_NoExits;

    /// <summary>
    /// The button that opens the system share sheet with the log archive.
    /// </summary>
    public static string Share => Strings.Diagnostics_Share;

    /// <summary>
    /// How many earlier ends the sheet shows.
    /// </summary>
    public const int Shown = 5;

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
            ProcessExit.ExitSelf => Loc.Format(Strings.Diagnostics_ExitSelf, status),
            ProcessExit.Signaled => Loc.Format(Strings.Diagnostics_Signaled, status),
            ProcessExit.Crash => Strings.Diagnostics_Crash,
            ProcessExit.CrashNative => Strings.Diagnostics_CrashNative,
            ProcessExit.Anr => Strings.Diagnostics_Anr,
            ProcessExit.LowMemory => Strings.Diagnostics_LowMemory,
            ProcessExit.UserRequested or ProcessExit.UserStopped => Strings.Diagnostics_UserStopped,
            9 => Strings.Diagnostics_Excessive,
            15 or 16 => Strings.Diagnostics_Update,
            _ => Strings.Diagnostics_OtherExit,
        };
    }

    private static string When(DateTimeOffset time, DateTimeOffset now)
    {
        var local = time.ToLocalTime();
        var today = now.ToLocalTime().Date;
        var clock = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (local.Date == today) return Loc.Format(Strings.Diagnostics_Today, clock);
        if (local.Date == today.AddDays(-1)) return Loc.Format(Strings.Diagnostics_Yesterday, clock);
        var day = TextFormat.Current.Date(local.DateTime, withYear: local.Year != today.Year);
        return day + ", " + clock;
    }
}
