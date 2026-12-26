using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.NetworkTracks;

/// <summary>
/// «Не рекомендовать такое» and «Скачать» of a track outside the collection; a download under way shows its ring. A track that has ♥ already
/// shows it in place of the first one.
/// </summary>
internal sealed class NetworkTrackButtons : StackPanel
{
    private readonly NetworkTrackActions _actions;
    private readonly long _trackId;
    private readonly string _title;
    private readonly bool _answers;
    private readonly PmIcon _icon = new() { Text = Icons.Favorite };

    internal NetworkTrackButtons(NetworkTrackActions actions, long trackId, string title, string surface, bool answers = true)
    {
        (_actions, _trackId, _title, _answers) = (actions, trackId, title, answers);
        Name = "NetworkTrackButtons";
        Orientation = Orientation.Horizontal;
        Favorite = Ui.IconButton(Icons.Favorite, Strings.FavoriteAddAction, () => actions.ToggleFavorite(trackId, surface));
        Favorite.Name = "NetworkFavorite";
        Favorite.Content = _icon;
        Download = new DownloadButton { Name = "NetworkDownload" };
        Download.Click += (_, _) => actions.Download(trackId);
        Dislike.Disliked += track => actions.Dislike(track, surface, this.FindAncestorOfType<SheetHost>());
        Children.AddRange([Dislike, Favorite, Download]);
        Refresh();
        ViewLifetime.While(this, () =>
        {
            actions.Changed += Refresh;
            actions.Watch(trackId);
            Refresh();
        }, () =>
        {
            actions.Changed -= Refresh;
            actions.Leave(trackId);
        });
    }

    internal DislikeButton Dislike { get; } = new();

    internal Button Favorite { get; }

    internal DownloadButton Download { get; }

    /// <summary>
    /// The mark of a track outside the collection.
    /// </summary>
    internal static PmIcon Cloud(double size = 16)
    {
        var cloud = new PmIcon { Name = "NetworkMark", Text = Icons.Cloud, FontSize = size };
        cloud.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        AutomationProperties.SetName(cloud, NetworkTrackTexts.FromNetwork);
        return cloud;
    }

    /// <summary>
    /// Shows the state of a download on a button.
    /// </summary>
    internal static void Show(DownloadButton button, NetworkDownloadState state, string title) => button.Show(state.Phase switch
    {
        NetworkPhase.Waiting or NetworkPhase.Held or NetworkPhase.Blocked => DownloadButtonState.Waiting,
        NetworkPhase.Downloading => DownloadButtonState.Progress,
        NetworkPhase.Choice => DownloadButtonState.Choice,
        NetworkPhase.Done => DownloadButtonState.Done,
        _ => DownloadButtonState.Download,
    }, state.Progress, title);

    private void Refresh()
    {
        var favorite = _actions.IsFavorite(_trackId);
        _icon.IsFilled = favorite;
        _icon.ShowOn(favorite);
        AutomationProperties.SetName(Favorite, (favorite ? Strings.FavoriteRemoveAction : Strings.FavoriteAddAction) + ": " + _title);
        var heart = _actions.ShowsHeart(_trackId);
        Favorite.IsVisible = _answers && heart;
        Dislike.IsVisible = _answers && !heart;
        Dislike.Show(_trackId, _actions.IsDisliked(_trackId), _title);
        Show(Download, _actions.StateOf(_trackId), _title);
    }
}
