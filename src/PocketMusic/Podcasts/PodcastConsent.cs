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
    internal const string SearchName = "Поиск подкастов через iTunes";
    internal const string Explanation = "Ленты, обложки и эпизоды запрашиваются с серверов авторов и счётчиков скачиваний. Они видят адрес телефона и выбранные эпизоды. История прослушиваний музыки и коллекция не отправляются. Ночное обновление включается отдельно.";
    internal const string SearchExplanation = "Текст, который вы ввели, уходит в Apple (itunes.apple.com) вместе с адресом телефона. История прослушиваний, подписки и коллекция не отправляются.";
    internal OperationGrant Main => services.Podcasts;
    internal OperationGrant Search => services.PodcastSearch;
    internal OperationGrant Night => services.PodcastNightRefresh;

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
        var enable = SettingsLayout.Button("Включить", () =>
        {
            host.TryCloseTop();
            _ = SetAsync(grant, true, accepted);
        }, "primary");
        enable.Name = name + "ConsentAccept";
        var later = SettingsLayout.Button("Не сейчас", () => host.TryCloseTop());
        later.Name = name + "ConsentLater";
        host.Show(new BottomSheet(SettingsLayout.Heading("Что уходит наружу"), text,
            new StackPanel { Children = { enable, later } }));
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
        void Add(OperationGrant grant, string label, string description, string name)
        {
            var row = new SettingsRow(label, Strings.SettingsSwitch, () =>
            {
                if (grant.Enabled || grant == Night)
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
            section.Children.Add(row);
        }
        Add(Main, "Подкасты", "Ленты, обложки и эпизоды с серверов авторов", "PodcastsSwitch");
        Add(Search, SearchName, "В Apple уходит только текст по нажатию «Найти»", "PodcastSearchSwitch");
        Add(Night, "Обновлять подкасты ночью", "С 02:00 до 05:00 по Wi-Fi без тарификации, на зарядке и без музыки", "PodcastNightSwitch");
        return section;
    }
}
