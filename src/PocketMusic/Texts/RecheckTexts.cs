using System.Globalization;
using PocketMusic.Core.Acquisition.WishlistRecheck;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Text;
using PocketMusic.Core.Upgrades;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of «Перепроверка желаемого»: the switch and the last pass in «Желаемое», the sheet «Что уходит наружу» and the row of «Внешние
/// сервисы».
/// </summary>
public static class RecheckTexts
{
    internal static string Operation => Strings.Recheck_Operation;
    internal static string Switch => Strings.Recheck_Switch;
    internal static string ServiceHint => Strings.Recheck_ServiceHint;
    internal static string Label => Strings.Recheck_Label;
    internal static string SheetTitle => Strings.Recheck_SheetTitle;
    internal static string Sends => Strings.Recheck_Sends;
    internal static string Where => Strings.Recheck_Where;
    internal static string When => Strings.Recheck_When;
    internal static string Downloads => Strings.Recheck_Downloads;
    internal static string Never => Strings.Recheck_Never;
    internal static string TurnOn => Strings.Recheck_TurnOn;
    internal static string NotNow => Strings.Recheck_NotNow;
    internal static string Limit => Strings.Recheck_Limit;
    internal static string Mode => Strings.Recheck_Mode;
    internal static string Any => Strings.Recheck_Any;
    internal static string Better => Strings.Recheck_Better;
    internal static string NextNight => Strings.Recheck_NextNight;
    internal static string Mismatch => Strings.Recheck_Mismatch;
    internal static string AddAnyway => Strings.Recheck_AddAnyway;
    internal static string Listen => Strings.Recheck_Listen;
    internal static string OwnedBelow => Strings.Recheck_OwnedBelow;
    internal static string Running => Strings.Recheck_Running;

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
            RecheckService.Used => Strings.Recheck_ServiceUsed,
            RecheckService.Off => Strings.Recheck_ServiceOff,
            RecheckService.SignedOut => Strings.Recheck_ServiceSignedOut,
            _ => Strings.Recheck_ServiceIfConnected,
        };
    }

    /// <summary>
    /// «Экономный · 5 элементов, 50 МБ».
    /// </summary>
    internal static string LimitOf(DailyLimitPreset preset) =>
        (preset == DailyLimitPreset.Normal ? Strings.Recheck_LimitNormal : Strings.Recheck_LimitEconomy) + " · " + Loc.Count("Recheck.Items", preset.Items)
            + ", " + TextFormat.Size(preset.Bytes);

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
        var day = at.Date == now.Date ? Strings.Recheck_Today : at.Date == now.Date.AddDays(-1) ? Strings.Recheck_Yesterday
            : at.ToString("d", TextFormat.Current.Culture);
        var parts = new List<string>
        {
            running && run.FinishedAt is null ? Running
                : Loc.Format(Strings.Recheck_LastRun, day, at.ToString("HH:mm", CultureInfo.InvariantCulture)),
            Loc.Format(Strings.Recheck_Checked, run.Checked),
        };
        if (run.Queued > 0)
            parts.Add(Loc.Format(Strings.Recheck_Queued, run.Queued));
        if (run.Choice > 0)
            parts.Add(Loc.Format(Strings.Recheck_AwaitingChoice, run.Choice));
        if (run.BelowTarget > 0)
            parts.Add(Loc.Format(Strings.Recheck_BelowTarget, run.BelowTarget));
        if (!running && Stopped(run.Stop ?? RecheckStop.System) is { } reason)
            parts.Add(Loc.Format(Strings.Recheck_StoppedBecause, reason));
        if (run.Bytes > 0)
            parts.Add(Loc.Format(Strings.Recheck_Traffic, TextFormat.Size(run.Bytes)));
        return string.Join(" · ", parts);
    }

    private static string? Stopped(RecheckStop stop) => stop switch
    {
        RecheckStop.Done => null,
        RecheckStop.Limit => Strings.Recheck_StopLimit,
        RecheckStop.Music => Strings.Recheck_StopMusic,
        RecheckStop.Network => Strings.Recheck_StopNetwork,
        RecheckStop.Charging => Strings.Recheck_StopCharging,
        RecheckStop.Window => Strings.Recheck_StopWindow,
        RecheckStop.Consent => Strings.Recheck_StopConsent,
        RecheckStop.Sources => Strings.Recheck_StopSources,
        _ => Strings.Recheck_StopSystem,
    };
}
