using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Podcasts;

internal static class PodcastStorage
{
    internal static Control Section(PodcastDownloads downloads)
    {
        var size = new SettingsRow(Strings.Podcasts_Downloads);
        var section = new StackPanel();
        SettingsRow retention = null!;
        retention = new SettingsRow(Strings.Podcasts_DeletePlayed, Strings.SettingsChoice, Choose) { PlaceValueBelowLabel = true };
        SettingsRow remove = null!;
        remove = new SettingsRow(Strings.Podcasts_DeleteDownloads, Strings.SettingsAction, Confirm) { IsAction = true };
        section.Children.AddRange([size, retention, remove]);
        section.AttachedToVisualTree += (_, _) => { downloads.Changed += Changed; _ = UpdateAsync(); };
        section.DetachedFromVisualTree += (_, _) => downloads.Changed -= Changed;
        return section;

        static string Label(int days) => days == 0 ? Strings.Podcasts_KeepPlayed : Loc.Format(Strings.Podcasts_After, Nouns.Day.Count(days));
        void Changed() => Dispatcher.UIThread.Post(() => _ = UpdateAsync());

        async Task UpdateAsync(bool delete = false)
        {
            retention.Value = Label(downloads.Retention);
            try
            {
                if (delete)
                    await downloads.ClearAsync();
                size.Value = TextFormat.Size(await downloads.SizeAsync());
            }
            catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException)
            {
                size.Value = delete ? Strings.Podcasts_DeleteFailed : Strings.Podcasts_SizeFailed;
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
            host.Show(new BottomSheet(SettingsLayout.Heading(retention.Label), options) { Kind = SheetKind.Menu }, retention.FocusTarget);
        }

        void Confirm()
        {
            if (section.FindAncestorOfType<SheetHost>() is not { } host)
                return;
            host.Show(new BottomSheet(SettingsLayout.Heading(Strings.Podcasts_DeleteDownloadsQuestion),
                SettingsLayout.Text(Strings.Podcasts_DeleteDownloadsHint), SettingsLayout.Button(Strings.Podcasts_Delete, () =>
                {
                    host.TryCloseTop();
                    _ = UpdateAsync(delete: true);
                })), remove.FocusTarget);
        }
    }
}
