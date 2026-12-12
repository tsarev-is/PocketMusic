namespace PocketMusic.Core.Playback.Car;

/// <summary>
/// The symbol of an item that has no picture.
/// </summary>
public enum CarIcon
{
    /// <summary>
    /// No symbol.
    /// </summary>
    None,

    /// <summary>
    /// The tab «Главная».
    /// </summary>
    Home,

    /// <summary>
    /// The tab «Плейлисты».
    /// </summary>
    Playlists,

    /// <summary>
    /// The tab «Библиотека».
    /// </summary>
    Library,

    /// <summary>
    /// «Играть».
    /// </summary>
    Play,

    /// <summary>
    /// «Перемешать».
    /// </summary>
    Shuffle,

    /// <summary>
    /// «Моё радио».
    /// </summary>
    Radio,
}

/// <summary>
/// An item of the tree as Android Auto shows it.
/// </summary>
/// <param name="Id">
/// The media ID.
/// </param>
/// <param name="Title">
/// The first line.
/// </param>
/// <param name="Subtitle">
/// The second line.
/// </param>
public sealed record CarNode(CarMediaId Id, string Title, string? Subtitle = null)
{
    /// <summary>
    /// Whether the item opens a list; every other item plays.
    /// </summary>
    public bool Browsable => Id.Action == CarAction.Open;

    /// <summary>
    /// The picture.
    /// </summary>
    public CarArtwork? Artwork { get; init; }

    /// <summary>
    /// The symbol of an item without a picture.
    /// </summary>
    public CarIcon Icon { get; init; }

    /// <summary>
    /// The heading above the item in the search results.
    /// </summary>
    public string? Group { get; init; }

    /// <summary>
    /// Whether the lists inside this one are shown as a grid of covers.
    /// </summary>
    public bool OpensGrid { get; init; }

    /// <summary>
    /// Whether the playable items inside this one are shown as a grid of covers.
    /// </summary>
    public bool PlaysGrid { get; init; }
}
