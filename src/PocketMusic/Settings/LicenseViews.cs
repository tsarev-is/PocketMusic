using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Platform;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;

namespace PocketMusic.Settings;

/// <summary>
/// A bundled component and its license text resource.
/// </summary>
public sealed record LicenseEntry(string Name, string Version, string Spdx, string Resource);

internal static class LicenseViews
{
    internal static IReadOnlyList<LicenseEntry> Entries()
    {
        using var stream = AssetLoader.Open(Asset("licenses.json"));
        using var json = JsonDocument.Parse(stream);
        return json.RootElement.EnumerateArray().Select(entry => new LicenseEntry(
            entry.GetProperty("name").GetString()!, entry.GetProperty("version").GetString()!,
            entry.GetProperty("spdx").GetString()!, entry.GetProperty("resource").GetString()!)).ToArray();
    }

    internal static Control List(INavigator navigator)
    {
        var items = Entries().Select(entry => (Control)new SettingsRow(entry.Name, Strings.SettingsOpen,
            () => navigator.Open(new SettingsLicenseRef(entry))) { Value = $"{entry.Version} · {entry.Spdx}" });
        var list = new StackPanel();
        list.Children.AddRange(items);
        return SettingsLayout.Page(Strings.SettingsLicenses, list);
    }

    internal static Control Text(LicenseEntry entry)
    {
        using var reader = new StreamReader(AssetLoader.Open(Asset(entry.Resource)));
        return SettingsLayout.Page(entry.Name, SettingsLayout.Text($"{entry.Version} · {entry.Spdx}", "Subhead"),
            SettingsLayout.Text(reader.ReadToEnd()));
    }

    private static Uri Asset(string path) => new($"avares://PocketMusic/Assets/{path}");
}
