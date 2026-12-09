namespace PocketMusic.ViewModels;

/// <summary>
/// The screens of the data safety change that cover the collection: the database problem, the first-run restore offer and
/// the restore screen.
/// </summary>
public sealed class SafetyOverlaysViewModel
{
    public SafetyOverlaysViewModel(DatabaseProblemViewModel databaseProblem, RestoreOfferViewModel restoreOffer, RestoreViewModel restore)
    {
        DatabaseProblem = databaseProblem;
        RestoreOffer = restoreOffer;
        Restore = restore;
    }

    /// <summary>
    /// «Не удалось обновить базу» and «База создана более новой версией PocketMusic».
    /// </summary>
    public DatabaseProblemViewModel DatabaseProblem { get; }

    /// <summary>
    /// «Восстановить?».
    /// </summary>
    public RestoreOfferViewModel RestoreOffer { get; }

    /// <summary>
    /// The restore screen.
    /// </summary>
    public RestoreViewModel Restore { get; }

    /// <summary>
    /// Whether any of the screens is shown.
    /// </summary>
    public bool IsAnyVisible => DatabaseProblem.IsVisible || RestoreOffer.IsVisible || Restore.IsOpen;

    /// <summary>
    /// Closes one layer of the restore screen; the other screens have nothing to go back to.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the key press was used.
    /// </returns>
    public bool HandleBack()
    {
        return Restore.HandleBack();
    }
}
