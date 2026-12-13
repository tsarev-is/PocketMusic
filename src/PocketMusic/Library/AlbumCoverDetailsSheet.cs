using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Shell;

namespace PocketMusic.Library;

internal sealed partial class AlbumCoverDetailsViewModel(long albumId, CoverPolicy covers) : ObservableObject
{
    [ObservableProperty]
    private AlbumCoverDetails _details = new(false, false, false);

    internal async Task LoadAsync() => Details = await covers.DetailsAsync(albumId);

    internal async Task<AlbumCoverActionResult> UseOtherEditionAsync()
    {
        var result = await covers.UseOtherEditionAsync(albumId);
        await LoadAsync();
        return result;
    }

    internal async Task<AlbumCoverActionResult> ReplaceWithLargerAsync()
    {
        var result = await covers.ReplaceWithLargerAsync(albumId);
        await LoadAsync();
        return result;
    }
}

internal static class AlbumCoverDetailsSheet
{
    internal static BottomSheet Create(string title, string artist, AlbumCoverDetailsViewModel model, Action<Func<Task>> run)
    {
        var edition = Ui.Text(Strings.CoverOtherEdition, "Body", 2);
        edition.Name = "CoverOtherEdition";
        var use = Ui.Button(Strings.CoverUseOtherEdition, () => { }, "secondary");
        use.Name = "UseOtherEditionCover";
        var replace = Ui.Button(Strings.CoverReplaceLarger, () => { }, "secondary");
        replace.Name = "ReplaceWithLargerCover";
        var feedback = Ui.Text(string.Empty, "Body", 3);
        feedback.Name = "CoverActionFeedback";
        feedback.IsVisible = false;
        bool busy = false;
        async Task ApplyAsync(Func<Task<AlbumCoverActionResult>> action)
        {
            if (busy)
                return;
            feedback.IsVisible = false;
            busy = true;
            Refresh();
            try
            {
                var message = await action() switch
                {
                    AlbumCoverActionResult.Disabled => Strings.CoverArchiveDisabled,
                    AlbumCoverActionResult.NotFound => Strings.CoverActionNotFound,
                    AlbumCoverActionResult.Unavailable => Strings.CoverActionUnavailable,
                    _ => null,
                };
                feedback.Text = message;
                feedback.IsVisible = message is not null;
            }
            finally
            {
                busy = false;
                Refresh();
            }
        }

        use.Command = new RelayCommand(() => run(() => ApplyAsync(model.UseOtherEditionAsync)));
        replace.Command = new RelayCommand(() => run(() => ApplyAsync(model.ReplaceWithLargerAsync)));
        var body = new StackPanel
        {
            Spacing = 8,
            Children = { Ui.Text(title, "Title2", 2), Ui.Text(artist, "Subhead", 2), edition, use, replace, feedback },
        };
        var sheet = new BottomSheet(PlayerSheets.Header(Strings.CoverAlbumDetails), body);
        ViewLifetime.Observe(sheet, model, _ => Refresh());
        Refresh();
        return sheet;

        void Refresh()
        {
            edition.IsVisible = model.Details.OtherEdition;
            use.IsVisible = model.Details.CanUseOtherEdition;
            replace.IsVisible = model.Details.CanReplaceWithLarger;
            use.IsEnabled = replace.IsEnabled = !busy;
        }
    }
}
