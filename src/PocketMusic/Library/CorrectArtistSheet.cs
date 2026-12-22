using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.Library;

/// <summary>
/// The sheet with the name of an artist: the names it may be are offered under the field, and a switch says whether one track changes or all of them.
/// </summary>
internal static class CorrectArtistSheet
{
    /// <summary>
    /// Shows the sheet.
    /// </summary>
    /// <param name="sheets">
    /// The sheet host.
    /// </param>
    /// <param name="flow">
    /// What the sheet does.
    /// </param>
    /// <param name="written">
    /// The name as it is now.
    /// </param>
    /// <param name="hints">
    /// Who the artist may be.
    /// </param>
    /// <param name="artist">
    /// The artist whose tracks can change together, or null.
    /// </param>
    /// <param name="one">
    /// Corrects the one track the sheet was opened for, or null when it was opened for the artist.
    /// </param>
    /// <param name="source">
    /// The control that gets the focus back.
    /// </param>
    internal static void Show(SheetHost sheets, ArtistCorrectionFlow flow, string written, IReadOnlyList<string> hints, ArtistForm? artist, Func<string, Task>? one, Control? source)
    {
        var all = artist is not null && (one is null || artist.IsAccount);
        var name = new TextBox { Name = "CorrectArtistName", PlaceholderText = HealthTexts.FieldArtist, Text = written };
        var names = new StackPanel { Name = "CorrectArtistNames" };
        var scope = Ui.Paragraph(string.Empty, "Caption");
        scope.Name = "CorrectArtistScope";
        scope.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        SettingsRow? toggle = null;
        Button save = null!;
        TextBlock hint = null!;
        BottomSheet sheet = null!;
        save = Ui.Button(ShellTexts.Save, () => _ = SaveAsync(), "primary");
        save.Name = "CorrectArtistSave";
        save.HorizontalAlignment = HorizontalAlignment.Stretch;
        hint = name.RequiredName(save, ShellTexts.ArtistRequired);
        var form = new StackPanel { Spacing = 4, Children = { name, hint, names } };
        if (artist is not null && one is not null)
        {
            toggle = new SettingsRow(string.Format(ShellTexts.AllTracksOf, artist.Name), Strings.SettingsSwitch, () =>
            {
                all = !all;
                Check();
            }, Strings.SettingsOn, Strings.SettingsOff) { Name = "CorrectArtistAll" };
            form.Children.Add(toggle);
        }

        form.Children.Add(scope);
        name.TextChanging += (_, _) => Check();
        name.TextChanged += (_, _) => _ = OfferAsync();
        name.CaretIndex = written.Length;
        if (artist is not null)
        {
            // Another name takes the place of the whole one. Of several artists usually one is wrong.
            name.SelectAll();
        }

        name.FocusOnOpen();
        Check();
        _ = OfferAsync();
        sheet = new BottomSheet(PlayerSheets.Header(ShellTexts.CorrectArtist), form, save);
        sheets.Show(sheet, source);

        void Check()
        {
            // Another text or another scope: the answer to the one before says nothing about it.
            hint.IsVisible = false;
            hint.Text = ShellTexts.ArtistRequired;
            name.Error(null);
            save.IsEnabled = !string.IsNullOrWhiteSpace(name.Text) && name.Text.Trim() != written;
            scope.Text = all ? string.Format(ShellTexts.CorrectAllScope, Nouns.Track.Count(artist!.Tracks)) : ShellTexts.CorrectOneScope;
            if (toggle is not null)
            {
                toggle.IsOn = all;
            }
        }

        // Before anything is typed only the guesses are there; then the artists of the library come first.
        async Task OfferAsync()
        {
            var text = (name.Text ?? string.Empty).Trim();
            var typed = text != written;
            IReadOnlyList<string> known = [];
            try
            {
                known = typed ? await flow.NamesAsync(text) : [];
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The field works without them.
            }

            if ((name.Text ?? string.Empty).Trim() != text)
            {
                return;
            }

            names.Children.Clear();
            foreach (var offer in known.Concat(hints.Where(guess => !typed || guess.Contains(text, StringComparison.CurrentCultureIgnoreCase)))
                .Where(offer => offer != text && offer != written).DistinctBy(NameNormalizer.Normalize).Take(ArtistCorrectionFlow.MostNames))
            {
                names.Children.Add(Ui.SheetRow(offer, () =>
                {
                    name.Text = offer;
                    name.CaretIndex = offer.Length;
                    name.Focus();
                }));
            }
        }

        async Task SaveAsync()
        {
            var text = name.Text!.Trim();
            if (!all)
            {
                sheets.TryCloseTop();
                await one!(text);
                return;
            }

            save.IsEnabled = false;
            bool? done = null;
            await flow.RunAsync(async () => done = await flow.CorrectAsync(artist!, text));
            if (!sheet.IsAttachedToVisualTree())
            {
                return;
            }

            if (done is true)
            {
                sheets.TryCloseTop();
                return;
            }

            if (done is null)
            {
                Check();
                return;
            }

            hint.Text = ShellTexts.CorrectArtistRefused;
            hint.IsVisible = true;
            name.Error(ShellTexts.CorrectArtistRefused);
        }
    }
}
