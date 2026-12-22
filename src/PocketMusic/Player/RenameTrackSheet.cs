using Avalonia.Controls;
using Avalonia.Layout;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Health;
using PocketMusic.Texts;

namespace PocketMusic.Player;

/// <summary>
/// The sheet with one field: the title of a track of the collection. It is saved like a title changed in «Изменить теги»: in the library, in the
/// file, and with «Отменить».
/// </summary>
internal static class RenameTrackSheet
{
    internal static async Task ShowAsync(SheetHost sheets, SnackbarQueue messages, TagEditorViewModel editor, long trackId)
    {
        await editor.OpenTrackAsync(trackId);
        if (!editor.Loaded)
        {
            messages.Show(new(HealthTexts.Failed));
            return;
        }

        var name = new TextBox { Name = "RenameTrackTitle", PlaceholderText = HealthTexts.FieldTitle, Text = editor.Value(TagField.Title) };
        var save = Ui.Button(ShellTexts.Save, () =>
        {
            editor.SetValue(TagField.Title, name.Text);
            sheets.TryCloseTop();
            _ = editor.SaveAsync();
        }, "primary");
        save.Name = "RenameTrackSave";
        save.HorizontalAlignment = HorizontalAlignment.Stretch;
        var hint = name.RequiredName(save, HealthTexts.TitleRequired);
        void Check() => save.IsEnabled = !string.IsNullOrWhiteSpace(name.Text);
        Check();
        name.TextChanging += (_, _) => Check();
        name.CaretIndex = name.Text?.Length ?? 0;
        name.FocusOnOpen();
        sheets.Show(new BottomSheet(PlayerSheets.Header(ShellTexts.RenameTrack), new StackPanel { Spacing = 4, Children = { name, hint } }, save));
    }
}
