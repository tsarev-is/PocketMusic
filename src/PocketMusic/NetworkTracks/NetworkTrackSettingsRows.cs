using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Settings;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.NetworkTracks;

/// <summary>
/// The settings of the tracks outside the collection, each the same wherever it stands.
/// </summary>
internal static class NetworkTrackSettingsRows
{
    /// <summary>
    /// The choice «Новое из сети»; «Внешние сервисы» show it under the name of its operation.
    /// </summary>
    /// <param name="settings">
    /// The store of the settings.
    /// </param>
    /// <param name="run">
    /// Runs the saving and tells its failure.
    /// </param>
    /// <param name="label">
    /// The name of the row.
    /// </param>
    /// <returns>
    /// The row.
    /// </returns>
    internal static SettingsRow Mode(ISettingsStore settings, Func<Func<Task>, Task> run, string label)
    {
        // «Только Wi-Fi» set before stays as it is until the owner chooses again: then «on» means every network.
        IEnumerable<NetworkTrackMode> values = HostFeatures.Current.IsPhone ? Enum.GetValues<NetworkTrackMode>() : [NetworkTrackMode.WifiAndMobile, NetworkTrackMode.Off];
        var row = Choice(settings, NetworkTrackSettings.Mode, run, label, NetworkTrackTexts.Mode, values);
        row.Name = "NetworkTracksRow";
        row.Description = NetworkTrackTexts.Hint;
        return row;
    }

    /// <summary>
    /// The choice «Запас новой музыки».
    /// </summary>
    /// <param name="settings">
    /// The store of the settings.
    /// </param>
    /// <param name="run">
    /// Runs the saving and tells its failure.
    /// </param>
    /// <param name="ready">
    /// Counts the tracks that are ready without the network, or <see langword="null"/> when nothing counts them.
    /// </param>
    /// <returns>
    /// The row.
    /// </returns>
    internal static SettingsRow Cache(ISettingsStore settings, Func<Func<Task>, Task> run, Func<Task<int>>? ready)
    {
        var row = Choice(settings, NetworkTrackSettings.CacheLimit, run, NetworkTrackTexts.Cache, NetworkTrackTexts.CacheLimit, NetworkTrackSettings.CacheLimits);
        row.Name = "NetworkCacheRow";
        row.Description = NetworkTrackTexts.CacheHint;
        if (ready is not null)
        {
            ViewLifetime.While(row, () => _ = CountAsync(), () => { });
        }

        return row;

        async Task CountAsync()
        {
            try
            {
                row.Description = NetworkTrackTexts.CacheHintWith(await ready());
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The explanation stands without the number.
            }
        }
    }

    /// <summary>
    /// «Добавлять в коллекцию, если переслушали».
    /// </summary>
    /// <param name="settings">
    /// The store of the setting.
    /// </param>
    /// <param name="run">
    /// Runs the saving and reports its failure.
    /// </param>
    /// <returns>
    /// The switch.
    /// </returns>
    internal static SettingsRow KeepReplayed(ISettingsStore settings, Func<Func<Task>, Task> run)
    {
        var row = SettingsLayout.Toggle(NetworkTrackTexts.KeepReplayed,
            async () => await run(() => settings.SetAsync(NetworkTrackSettings.KeepRelistened, !settings.Get(NetworkTrackSettings.KeepRelistened))));
        row.Name = "KeepReplayedRow";
        row.Description = NetworkTrackTexts.KeepReplayedHint;
        void Show() => row.IsOn = settings.Get(NetworkTrackSettings.KeepRelistened);
        void OnChanged(string name)
        {
            if (name == NetworkTrackSettings.KeepRelistened.Name)
            {
                UiThread.Run(Show);
            }
        }

        Show();
        ViewLifetime.While(row, () =>
        {
            settings.Changed += OnChanged;
            Show();
        }, () => settings.Changed -= OnChanged);
        return row;
    }

    private static SettingsRow Choice<T>(ISettingsStore settings, SettingKey<T> key, Func<Func<Task>, Task> run, string label, Func<T, string> text, IEnumerable<T> values)
    {
        SettingsRow row = null!;
        row = new SettingsRow(label, Strings.SettingsChoice, Open);
        void Show() => row.Value = text(settings.Get(key));
        void OnChanged(string name)
        {
            if (name == key.Name)
            {
                UiThread.Run(Show);
            }
        }

        Show();
        ViewLifetime.While(row, () =>
        {
            settings.Changed += OnChanged;
            Show();
        }, () => settings.Changed -= OnChanged);
        return row;

        void Open()
        {
            if (row.FindAncestorOfType<SheetHost>() is not { } host)
            {
                return;
            }

            var body = new StackPanel { Name = "NetworkTrackChoices", Spacing = 8 };
            var selected = settings.Get(key);
            foreach (var value in values)
            {
                var option = new RadioButton
                {
                    Content = SettingsLayout.Text(text(value)), IsChecked = Equals(selected, value) || text(selected) == text(value), GroupName = "NetworkTrackOptions", HorizontalAlignment = HorizontalAlignment.Stretch,
                };
                option.Classes.Add("choice");
                AutomationProperties.SetName(option, text(value));
                option.Click += async (_, _) =>
                {
                    host.TryCloseTop();
                    await run(() => settings.SetAsync(key, value));
                };
                body.Children.Add(option);
            }

            host.Show(new BottomSheet(SettingsLayout.Heading(label), body) { Kind = SheetKind.Menu }, row.FocusTarget);
        }
    }
}
