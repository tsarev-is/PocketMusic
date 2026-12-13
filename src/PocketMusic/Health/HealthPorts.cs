using PocketMusic.Core.Library.Health;
using PocketMusic.Shell;

namespace PocketMusic.Health;

/// <summary>
/// The report «Здоровье библиотеки» («Настройки» · «Хранилище и место»).
/// </summary>
public sealed record HealthReportRef : NavRef;

/// <summary>
/// The list of one category of the report.
/// </summary>
/// <param name="Category">
/// The category.
/// </param>
public sealed record HealthCategoryRef(HealthCategory Category) : NavRef;

/// <summary>
/// «Изменить теги» of a track.
/// </summary>
/// <param name="TrackId">
/// The track.
/// </param>
public sealed record TrackTagsRef(long TrackId) : NavRef;

/// <summary>
/// «Изменить теги» of an album.
/// </summary>
/// <param name="ReleaseId">
/// The album.
/// </param>
public sealed record AlbumTagsRef(long ReleaseId) : NavRef;

/// <summary>
/// What the report asks of the rest of the app.
/// </summary>
public interface IHealthNavigation
{
    /// <summary>
    /// Opens a page in the current tab.
    /// </summary>
    /// <param name="target">
    /// The page.
    /// </param>
    void Open(NavRef target);

    /// <summary>
    /// «Найти копию» of an unsupported file: «Поиск» in the mode «Найти и скачать» with the query, the network search starts with it.
    /// </summary>
    /// <param name="query">
    /// The query from the tags or the file name.
    /// </param>
    void FindCopy(string query);

    /// <summary>
    /// «Найти копию лучше» of a track.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    void FindBetterCopy(long trackId);

    /// <summary>
    /// «Послушать»: plays the copy now.
    /// </summary>
    /// <param name="trackId">
    /// The track of the copy.
    /// </param>
    void Listen(long trackId);

    /// <summary>
    /// «Добавить файлы» of the empty library.
    /// </summary>
    void AddFiles();

    /// <summary>
    /// «Включить» of the covers switched off: opens the external services.
    /// </summary>
    void OpenServices();

    /// <summary>
    /// «Подробнее о треке» of a track with candidates to choose from.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    void OpenTrackDetails(long trackId);

    /// <summary>
    /// The system picker of pictures for the album cover.
    /// </summary>
    /// <returns>
    /// The bytes of the chosen picture, or <see langword="null"/> when the owner chose nothing.
    /// </returns>
    Task<byte[]?> PickImageAsync();
}

/// <summary>
/// What the report needs to tell why the analysis waits.
/// </summary>
public interface IAnalysisWait
{
    /// <summary>
    /// The reason the analysis of the library waits («ждёт зарядки»), or <see langword="null"/> while it runs.
    /// </summary>
    string? Reason { get; }

    /// <summary>
    /// Raised when <see cref="Reason"/> changes (charging, temperature, access, playback), also while no file is analysed (on any thread).
    /// </summary>
    event Action? Changed;
}
