using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;

namespace PocketMusic.Podcasts;

public sealed class PodcastConsent(ExternalServices services, ILogger<PodcastConsent> logger)
{
    internal static string SearchName => Strings.Podcasts_SearchName;
    internal static string Explanation => Strings.Podcasts_Explanation;
    internal static string SearchExplanation => Strings.Podcasts_SearchExplanation;
    internal OperationGrant Main => services.Podcasts;
    internal OperationGrant Search => services.PodcastSearch;
    internal OperationGrant Night => services.PodcastNightRefresh;

    /// <summary>
    /// Whether YouTube may be asked about its channels: podcasts are allowed and YouTube is on in «Источники».
    /// </summary>
    internal bool AreVideosAllowed => services.AreVideosAllowed;

    /// <summary>
    /// A source is switched on or off.
    /// </summary>
    internal event EventHandler<ServiceToggledEventArgs>? SourceToggled
    {
        add => services.Toggled += value;
        remove => services.Toggled -= value;
    }

    internal void Ask(Control source, OperationGrant grant, Action? accepted = null)
    {
        if (grant.Enabled)
        {
            accepted?.Invoke();
            return;
        }
        if (source.FindAncestorOfType<SheetHost>() is not { } host)
            return;
        var name = grant == Search ? "PodcastSearch" : "Podcast";
        var text = SettingsLayout.Text(grant == Search ? SearchExplanation : Explanation);
        text.Name = name + "ConsentSheet";
        var enable = SettingsLayout.Button(Strings.Podcasts_Enable, () =>
        {
            host.TryCloseTop();
            _ = SetAsync(grant, true, accepted);
        }, "primary");
        enable.Name = name + "ConsentAccept";
        var later = SettingsLayout.Button(Strings.Podcasts_NotNow, () => host.TryCloseTop(), "secondary");
        later.Name = name + "ConsentLater";
        host.Show(new BottomSheet(SettingsLayout.Heading(Strings.Podcasts_WhatGoesOut), text, SettingsLayout.Answers(enable, later)));
    }

    private async Task SetAsync(OperationGrant grant, bool value, Action? accepted = null)
    {
        try
        {
            await grant.SetAsync(value);
            if (grant.Enabled)
                accepted?.Invoke();
        }
        catch (Exception ex) { logger.LogWarning("Cannot change podcast permission ({Type}).", ex.GetType().Name); }
    }

    internal Control Section()
    {
        var section = new StackPanel();
        Add(Main, Strings.Podcasts_Title, Strings.Podcasts_MainHint, "PodcastsSwitch");
        Add(Search, SearchName, Strings.Podcasts_SearchHint, "PodcastSearchSwitch");
        section.Children.Add(NightSwitch());
        return section;

        void Add(OperationGrant grant, string label, string description, string name) =>
            section.Children.Add(Switch(section, grant, label, description, name));
    }

    /// <summary>
    /// The switch of the refresh at night, the same in «Внешние сервисы» and in «Фоновые процессы».
    /// </summary>
    internal SettingsRow NightSwitch() => Switch(null, Night, Strings.Podcasts_Night, Strings.Podcasts_NightHint, "PodcastNightSwitch");

    private SettingsRow Switch(Control? section, OperationGrant grant, string label, string description, string name)
    {
        var row = new SettingsRow(label, Strings.SettingsSwitch, () =>
        {
            if (grant.Enabled || section is null)
                _ = SetAsync(grant, !grant.Enabled);
            else
                Ask(section, grant);
        }, Strings.SettingsOn, Strings.SettingsOff) { Name = name, Description = description };
        void Sync()
        {
            row.IsOn = grant.Enabled;
            row.IsEnabled = grant == Main || Main.Enabled;
        }
        void Changed(object? sender, EventArgs args) => Dispatcher.UIThread.Post(Sync);
        row.AttachedToVisualTree += (_, _) => { grant.Changed += Changed; Main.Changed += Changed; Sync(); };
        row.DetachedFromVisualTree += (_, _) => { grant.Changed -= Changed; Main.Changed -= Changed; };
        return row;
    }
}
