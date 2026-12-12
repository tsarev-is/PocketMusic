using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Texts;

namespace PocketMusic.Player;

/// <summary>
/// The part «Звучание» of the sheet «О треке».
/// </summary>
/// <param name="Text">
/// How the track sounds, or why nothing is known.
/// </param>
/// <param name="NeedsModel">
/// Whether the part offers «Настройки», where the model is downloaded.
/// </param>
public sealed record TrackSoundSection(string Text, bool NeedsModel)
{
    /// <summary>
    /// Whether only the sound of the file could not be read: «Проверить снова» hears it again.
    /// </summary>
    public bool CanRetry { get; init; }
}

/// <summary>
/// Tells how a track sounds.
/// </summary>
public interface ITrackSoundSource
{
    /// <summary>
    /// Reads the part «Звучание».
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="analysisState">
    /// The outcome of the audio analysis of its file.
    /// </param>
    /// <returns>
    /// The part, or <see langword="null"/> when this build does not offer the sound analysis and knows nothing of the track.
    /// </returns>
    Task<TrackSoundSection?> GetAsync(long trackId, string? analysisState);
}

/// <summary>
/// Reads the descriptions of the library.
/// </summary>
/// <param name="store">
/// The descriptions.
/// </param>
/// <param name="installer">
/// The model on the phone.
/// </param>
/// <param name="model">
/// The models this app pins.
/// </param>
public sealed class LibraryTrackSound(SoundStore store, SoundModelInstaller installer, IEmbeddingModel model) : ITrackSoundSource
{
    /// <inheritdoc />
    public async Task<TrackSoundSection?> GetAsync(long trackId, string? analysisState)
    {
        var sound = await store.ReadAsync(trackId, model.Spec.Id).ConfigureAwait(false);
        if (sound.State is null && !installer.IsOffered) return null;
        var (text, needsModel) = SoundTexts.Line(sound, installer.IsInstalled, analysisState);
        return new(text, needsModel) { CanRetry = installer.IsInstalled && sound.State is (SoundState.Failed or SoundState.Unsupported) };
    }
}
