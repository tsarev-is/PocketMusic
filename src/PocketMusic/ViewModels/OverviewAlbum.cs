using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PocketMusic.ViewModels;

/// <summary>
/// One album of the interim library overview: its title and, once the thumbnail is ready, its cover.
/// </summary>
public sealed partial class OverviewAlbum : ObservableObject
{
    [ObservableProperty]
    private IImage? _cover;

    public OverviewAlbum(long id, string title, long? artworkId)
    {
        Id = id;
        Title = title;
        ArtworkId = artworkId;
    }

    /// <summary>
    /// ID of the release.
    /// </summary>
    public long Id { get; }

    /// <summary>
    /// Album title.
    /// </summary>
    public string Title { get; }

    /// <summary>
    /// The album's cover, or <see langword="null"/> when it has none (the placeholder is shown).
    /// </summary>
    public long? ArtworkId { get; }
}
