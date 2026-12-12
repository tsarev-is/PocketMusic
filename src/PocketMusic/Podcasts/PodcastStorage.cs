using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;

namespace PocketMusic.Podcasts;

internal static class PodcastStorage
{
    internal static Control Section(PodcastDownloads downloads)
    {
        var size = new SettingsRow("Загрузки подкастов");
        var section = new StackPanel();
        SettingsRow retention = null!;
        retention = new SettingsRow("Удалять прослушанные эпизоды", Strings.SettingsChoice, Choose);
        var remove = new SettingsRow("Удалить загрузки подкастов", Strings.SettingsOpen, Confirm);
        section.Children.AddRange([size, retention, remove]);
        section.AttachedToVisualTree += (_, _) => { downloads.Changed += Changed; _ = UpdateAsync(); };
        section.DetachedFromVisualTree += (_, _) => downloads.Changed -= Changed;
        return section;

        static string Label(int days) => days == 0 ? "Не удалять" : "Через " + RuPlural.Day.Count(days);
        void Changed() => Dispatcher.UIThread.Post(() => _ = UpdateAsync());

        async Task UpdateAsync(bool delete = false)
        {
            retention.Value = Label(downloads.Retention);
            try
            {
                if (delete)
                    await downloads.ClearAsync();
                size.Value = RuSize.Format(await downloads.SizeAsync());
            }
            catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException)
            {
                size.Value = delete ? "Не удалось удалить загрузки" : "Не удалось узнать размер загрузок";
            }
        }

        void Choose()
        {
            if (section.FindAncestorOfType<SheetHost>() is not { } host)
                return;
            var options = new StackPanel();
            foreach (var days in new[] { 1, 7, 30, 0 })
                options.Children.Add(new SettingsRow(Label(days), Strings.SettingsChoice, () =>
                {
                    host.TryCloseTop();
                    downloads.Retention = days;
                    _ = UpdateAsync();
                }));
            host.Show(new BottomSheet(SettingsLayout.Heading(retention.Label), options));
        }

        void Confirm()
        {
            if (section.FindAncestorOfType<SheetHost>() is not { } host)
                return;
            host.Show(new BottomSheet(SettingsLayout.Heading("Удалить загрузки подкастов?"),
                SettingsLayout.Text("Подписки и прогресс останутся"), SettingsLayout.Button("Удалить", () =>
                {
                    host.TryCloseTop();
                    _ = UpdateAsync(delete: true);
                })));
        }
    }
}
