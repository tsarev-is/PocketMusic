using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Recommendations.Facets;

/// <summary>
/// A mood of «Моё радио». The numbers stand in saved queues and in «Продолжить»: they never change.
/// </summary>
public enum RadioMood
{
    /// <summary>
    /// «Спокойное».
    /// </summary>
    Calm = 1,

    /// <summary>
    /// «Энергичное».
    /// </summary>
    Energetic = 2,

    /// <summary>
    /// «Грустное».
    /// </summary>
    Sad = 3,

    /// <summary>
    /// «Танцевальное».
    /// </summary>
    Dance = 4,

    /// <summary>
    /// «Для работы»: without a voice.
    /// </summary>
    Focus = 5,

    /// <summary>
    /// «Бег»: 165 to 175 steps a minute, at the whole or at the half tempo.
    /// </summary>
    Run = 6,
}

/// <summary>
/// What fits a mood. The limits are a first guess, to be tuned on the library of the owner.
/// </summary>
internal static class MoodFilter
{
    private const double Likely = 0.5;
    private const double CalmArousal = 5, EnergeticArousal = 5.5, DarkValence = 4;
    private const double DanceLevel = 0.7;
    private const double FocusFrom = 3.5, FocusTo = 5.5;

    /// <summary>
    /// The moods in the order they are shown.
    /// </summary>
    internal static IReadOnlyList<RadioMood> All { get; } = Enum.GetValues<RadioMood>();

    /// <summary>
    /// Whether a recording fits. What the models could not tell never fits.
    /// </summary>
    internal static bool Fits(SoundTraits sound, RadioMood mood) => mood switch
    {
        RadioMood.Calm => sound.Relaxed >= Likely && sound.Arousal <= CalmArousal,
        RadioMood.Energetic => sound.Arousal >= EnergeticArousal,
        RadioMood.Sad => sound.Sad >= Likely || sound.Valence <= DarkValence,
        RadioMood.Dance => sound.Dance >= DanceLevel,
        RadioMood.Focus => sound.Voice < Likely && sound.Arousal is >= FocusFrom and <= FocusTo,
        RadioMood.Run => sound.Bpm is >= 165 and <= 175 or >= 82 and <= 88,
        _ => false,
    };
}

/// <summary>
/// Which moods can be offered: those at least one analysed track fits, while a model is on the phone.
/// </summary>
public sealed class MoodCatalog : IDisposable
{
    private readonly LibraryDbWriter _writer;
    private readonly SoundModelInstaller _installer;
    private readonly LibraryEvents _events;

    /// <summary>
    /// Begins to follow the model and the library.
    /// </summary>
    /// <param name="writer">
    /// The library.
    /// </param>
    /// <param name="installer">
    /// The model on the phone.
    /// </param>
    /// <param name="events">
    /// Tells when the library or its descriptions change.
    /// </param>
    public MoodCatalog(LibraryDbWriter writer, SoundModelInstaller installer, LibraryEvents events)
    {
        (_writer, _installer, _events) = (writer, installer, events);
        installer.Changed += Raise;
        events.SoundChanged += OnSound;
        events.Changed += OnLibrary;
    }

    /// <summary>
    /// Raised on any thread when the moods may be others.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Whether a model is on the phone, also one a newer version of the app replaces.
    /// </summary>
    public bool HasModel => _installer.HasModel;

    /// <summary>
    /// Finds the moods.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The moods in the order they are shown; none without a model.
    /// </returns>
    public async Task<IReadOnlyList<RadioMood>> AvailableAsync(CancellationToken cancellationToken = default)
    {
        if (!HasModel)
        {
            return [];
        }

        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync<IReadOnlyList<RadioMood>>(c =>
        {
            var tracks = SoundSpace.ReadDescriptions(c);
            return MoodFilter.All.Where(mood => tracks.Any(t => MoodFilter.Fits(t, mood))).ToArray();
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _installer.Changed -= Raise;
        _events.SoundChanged -= OnSound;
        _events.Changed -= OnLibrary;
    }

    // Hearing a track again, or a new version of the models, can take a mood away as well as bring one.
    private void OnSound(IReadOnlyList<long> tracks) => Raise();

    private void OnLibrary(object? sender, LibraryChange change) => Raise();

    private void Raise() => Changed?.Invoke();
}
