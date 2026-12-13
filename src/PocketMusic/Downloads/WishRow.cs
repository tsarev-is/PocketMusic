using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.Core.Acquisition;

namespace PocketMusic.Downloads;

/// <summary>
/// A row of «Желаемое». The row of a wish stays the same object while the wish is listed: a nightly check changes its texts, and only the
/// controls that show them.
/// </summary>
public sealed partial class WishRow : ObservableObject
{
    internal WishRow(WishlistItem item)
    {
        Item = item;
        Title = item.Title;
    }

    /// <summary>
    /// The wish as it was read last.
    /// </summary>
    public WishlistItem Item { get; private set; }

    /// <summary>
    /// The title.
    /// </summary>
    [ObservableProperty]
    public partial string Title { get; private set; }

    /// <summary>
    /// The artist and where the wish came from.
    /// </summary>
    [ObservableProperty]
    public partial string Subtitle { get; private set; } = "";

    /// <summary>
    /// The mode, the state of the search and its date.
    /// </summary>
    [ObservableProperty]
    public partial string Status { get; private set; } = "";

    /// <summary>
    /// Whether the owner's search of copies runs.
    /// </summary>
    [ObservableProperty]
    public partial bool IsFinding { get; private set; }

    internal void Update(WishlistItem item, bool finding, bool ownedBelow, DateTimeOffset now)
    {
        Item = item;
        Title = item.Title;
        Subtitle = DownloadsView.WishlistSubtitle(item);
        Status = DownloadsView.WishlistStatus(item, finding, now, ownedBelow);
        IsFinding = finding;
    }
}
