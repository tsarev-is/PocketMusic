using Avalonia.Controls;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;
using PocketMusic.Texts;

namespace PocketMusic.Health;

/// <summary>
/// The summary of an import that found better copies of tracks of the library: «Найдены копии лучше для 10 треков» with «Заменить копиями
/// лучше (10)», «Добавить как новые» and «Решить позже» (the files stay in «Нужна проверка»).
/// </summary>
internal static class ImportHoldSheet
{
    /// <summary>
    /// Builds the sheet.
    /// </summary>
    /// <param name="held">
    /// The files that wait.
    /// </param>
    /// <param name="added">
    /// The line of what was added at once, or <see langword="null"/>.
    /// </param>
    /// <param name="replace">
    /// «Заменить копиями лучше (N)».
    /// </param>
    /// <param name="addNew">
    /// «Добавить как новые».
    /// </param>
    /// <param name="later">
    /// «Решить позже».
    /// </param>
    /// <returns>
    /// The sheet.
    /// </returns>
    internal static BottomSheet Create(int held, string? added, Action replace, Action addNew, Action later)
    {
        var body = new StackPanel { Spacing = 8, Name = "ImportHoldActions" };
        if (added is not null)
        {
            body.Children.Add(SettingsLayout.Text(added));
        }

        body.Children.Add(SettingsLayout.Text(HealthTexts.HeldHint, "Subhead"));
        body.Children.Add(SettingsLayout.Button(HealthTexts.ReplaceWithBetter(held), replace, "primary"));
        body.Children.Add(SettingsLayout.Button(FileSwapTexts.AddAsNew, addNew, "secondary"));
        body.Children.Add(SettingsLayout.Button(FileSwapTexts.DecideLater, later, "text"));
        return new BottomSheet(SettingsLayout.Heading(HealthTexts.BetterCopiesFound(held), "Title2", 2), body);
    }
}
