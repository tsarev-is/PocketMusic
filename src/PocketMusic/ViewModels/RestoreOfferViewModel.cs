using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.Library;
using PocketMusic.Texts;

namespace PocketMusic.ViewModels;

/// <summary>
/// The first-run step «Восстановить?»: the date and the number of tracks of the newest snapshot, «Восстановить» and
/// «Начать заново».
/// </summary>
public sealed partial class RestoreOfferViewModel : ObservableObject, IDisposable
{
    private readonly ICollectionStatus _status;
    private readonly IRestoreOffers _offers;
    private readonly RestoreViewModel _restore;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary))]
    private bool _isVisible;

    public RestoreOfferViewModel(ICollectionStatus status, IRestoreOffers offers, RestoreViewModel restore)
    {
        _status = status;
        _offers = offers;
        _restore = restore;
        _status.StatusChanged += OnStatusChanged;
        _restore.PropertyChanged += OnRestoreChanged;
        Update();
    }

    /// <summary>
    /// The heading.
    /// </summary>
    public string Title => DataSafetyTexts.RestoreQuestion;

    /// <summary>
    /// «Найдена копия от 9 декабря 2026: 1 240 треков».
    /// </summary>
    public string Summary => _offers.Offer is { } offer ? DataSafetyTexts.OfferText(offer.CreatedAt, offer.Tracks) : string.Empty;

    /// <summary>
    /// Text of «Восстановить».
    /// </summary>
    public string RestoreText => DataSafetyTexts.Restore;

    /// <summary>
    /// Text of «Начать заново».
    /// </summary>
    public string StartOverText => DataSafetyTexts.StartOver;

    /// <inheritdoc />
    public void Dispose()
    {
        _status.StatusChanged -= OnStatusChanged;
        _restore.PropertyChanged -= OnRestoreChanged;
    }

    [RelayCommand]
    private Task RestoreAsync()
    {
        return _restore.OpenAsync(_offers.Offer?.Snapshot);
    }

    [RelayCommand]
    private Task StartOverAsync()
    {
        return _offers.DeclineAsync();
    }

    private void OnStatusChanged(object? sender, EventArgs e)
    {
        UiThread.Run(Update);
    }

    private void OnRestoreChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RestoreViewModel.IsOpen))
        {
            UiThread.Run(Update);
        }
    }

    private void Update()
    {
        // The restore screen covers the offer while it is open.
        IsVisible = _status.Status == CollectionStatus.RestoreOffered && !_restore.IsOpen;
        OnPropertyChanged(nameof(Summary));
    }
}
