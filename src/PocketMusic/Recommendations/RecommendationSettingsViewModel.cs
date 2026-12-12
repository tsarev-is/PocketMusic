using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.DesignSystem;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Recommendations;

/// <summary>
/// Opens the list «Не играть никогда».
/// </summary>
public sealed record NeverListRef : NavRef;

/// <summary>
/// The settings section «Рекомендации» and its list «Не играть никогда».
/// </summary>
/// <param name="actions">
/// The reactions and the settings.
/// </param>
/// <param name="reset">
/// Forgets the taste.
/// </param>
/// <param name="navigator">
/// Opens the list.
/// </param>
/// <param name="messages">
/// The snackbar.
/// </param>
/// <param name="sound">
/// The sound analysis, for its row.
/// </param>
public sealed class RecommendationSettingsViewModel(RecommendationActions actions, TasteReset reset, INavigator navigator, SnackbarQueue messages,
    SoundAnalysisViewModel? sound = null) : ObservableObject
{
    /// <summary>
    /// The sound analysis, or <see langword="null"/> when this build does not offer it.
    /// </summary>
    internal SoundAnalysisViewModel? Sound => sound is { IsOffered: true } ? sound : null;

    internal void OpenSound() => navigator.Open(new SettingsSoundRef());

    private int _request;

    internal RecommendationActions Actions => actions;

    /// <summary>
    /// The settings of this moment.
    /// </summary>
    public RecommendationPreferences Preferences => RecommendationSettings.Read(actions.Settings);

    /// <summary>
    /// The share of the new, percent.
    /// </summary>
    public int Novelty => actions.Settings.Get(RecommendationSettings.Novelty);

    /// <summary>
    /// What is excluded, or <see langword="null"/> until it was read.
    /// </summary>
    public IReadOnlyList<NeverTarget>? Never { get; private set; }

    internal void StartObserving()
    {
        actions.Settings.Changed += OnSettingChanged;
        actions.Reactions.Changed += OnReactionsChanged;
        _ = LoadNeverAsync();
    }

    internal void StopObserving()
    {
        actions.Settings.Changed -= OnSettingChanged;
        actions.Reactions.Changed -= OnReactionsChanged;
    }

    internal void OpenNever() => navigator.Open(new NeverListRef());

    internal Task SetVersionsAsync(IEnumerable<string> excluded) => actions.RunAsync(() =>
        actions.Settings.SetAsync(RecommendationSettings.ExcludedVersions, RecommendationSettings.Join(excluded)));

    internal Task SetLanguagesAsync(IReadOnlyCollection<TrackLanguage> chosen) => actions.RunAsync(() =>
    {
        // All of them is the same as no filter, and keeps working when a language is added.
        var all = chosen.Count == RecommendationSettings.Languages.Count;
        return actions.Settings.SetAsync(RecommendationSettings.ChosenLanguages, all ? string.Empty : RecommendationSettings.Join(chosen.Select(l => l.ToString())));
    });

    internal Task SetYearsAsync(int? from, int? to) => actions.RunAsync(async () =>
    {
        await actions.Settings.SetAsync(RecommendationSettings.YearFrom, from ?? 0);
        await actions.Settings.SetAsync(RecommendationSettings.YearTo, to ?? 0);
    });

    internal Task SetVoiceAsync(VoiceFilter voice) => actions.RunAsync(() => actions.Settings.SetAsync(RecommendationSettings.Voice, voice));

    internal Task AllowAsync(NeverTarget target) => actions.RunAsync(async () =>
    {
        await actions.Reactions.AllowAsync(target);
        messages.Show(new(RecommendationTexts.Returned));
    });

    internal Task ResetAsync() => actions.RunAsync(async () =>
    {
        await Task.Run(() => reset.ResetAsync());
        messages.Show(new(RecommendationTexts.ResetDone));
    });

    internal Task LoadNeverAsync() => actions.RunAsync(async () =>
    {
        var request = ++_request;
        var list = await actions.Reactions.NeverListAsync();
        UiThread.Run(() =>
        {
            if (request == _request)
            {
                Never = list;
                OnPropertyChanged(nameof(Never));
            }
        });
    });

    private void OnSettingChanged(string key)
    {
        if (RecommendationSettings.Owns(key))
        {
            UiThread.Run(() => OnPropertyChanged(nameof(Preferences)));
        }
    }

    private void OnReactionsChanged() => UiThread.Run(() => _ = LoadNeverAsync());
}
