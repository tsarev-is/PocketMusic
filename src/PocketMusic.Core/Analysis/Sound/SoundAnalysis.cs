using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.Analysis.Sound;

/// <summary>
/// Describes how recordings sound: opens the installed models for a portion of work, feeds them and keeps what they say.
/// </summary>
public sealed class SoundAnalysis(IEmbeddingModel model, SoundModelInstaller installer, SoundStore store, ISoundDecoder decoder, ILogger<SoundAnalysis> logger)
{
    /// <summary>
    /// The version of the models this app pins.
    /// </summary>
    public string Model => model.Spec.Id;

    /// <summary>
    /// The spectrograms the models read.
    /// </summary>
    internal IReadOnlyList<SpectrogramRecipe> Inputs => model.Spec.Inputs;

    /// <summary>
    /// Whether a model is on the phone.
    /// </summary>
    internal bool IsReady => installer.IsInstalled;

    /// <summary>
    /// Starts a portion. The models are checked and loaded when the first recording needs them, once for the portion.
    /// </summary>
    internal Portion? Begin() => installer.IsInstalled ? new(this, installer.Life) : null;

    /// <summary>
    /// The models of one portion of work.
    /// </summary>
    internal sealed class Portion(SoundAnalysis owner, CancellationToken life) : IDisposable
    {
        /// <summary>
        /// The attempts in a row that may end with the process.
        /// </summary>
        internal const int AttemptLimit = 3;

        private IEmbeddingSession? _session;
        private bool _opened;

        private string Model => owner.Model;

        /// <summary>
        /// Whether the model was deleted since the portion began: nothing more is heard or written in it.
        /// </summary>
        internal bool IsOver => life.IsCancellationRequested;

        /// <summary>
        /// Checks and loads the models.
        /// </summary>
        /// <returns>
        /// Whether they can be used.
        /// </returns>
        internal async Task<bool> OpenAsync(CancellationToken token)
        {
            if (IsOver) Dispose();
            if (_opened) return _session is not null;
            _opened = true;
            if (await owner.Installer.VerifyAsync(token).ConfigureAwait(false) is not { } directory) return false;
            using var use = await owner.Installer.UseAsync(token).ConfigureAwait(false);
            if (IsOver) return false;
            try
            {
                _session = await Task.Run(() => owner.Embeddings.Open(directory), token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                owner.Logger.LogError(exception, "The sound model {Model} could not be loaded.", Model);
            }
            return _session is not null;
        }

        /// <summary>
        /// The recordings to describe together with the audio analysis of a file; none when there is no model to ask.
        /// </summary>
        internal async Task<IReadOnlyList<SoundJob>> ForFileAsync(long file, CancellationToken token)
        {
            if (IsOver)
            {
                // The files are gone; the memory of the models goes too, while the portion goes on with the measurements.
                Dispose();
                return [];
            }
            var jobs = await owner.Store.ForFileAsync(Model, file).ConfigureAwait(false);
            return jobs.Count > 0 && await OpenAsync(token).ConfigureAwait(false) ? jobs : [];
        }

        /// <summary>
        /// Decodes a file for the models. A decode for the models alone ends when the model is deleted; one that measures the file as well is
        /// needed without them, too.
        /// </summary>
        /// <param name="path">
        /// The file.
        /// </param>
        /// <param name="measure">
        /// The measurements to collect in the same pass. They need the whole file, and the models take their windows from it.
        /// </param>
        /// <param name="token">
        /// Stops the pass.
        /// </param>
        /// <param name="durationMs">
        /// The decoded length of the file, when it is known: a pass for the models alone then decodes only their windows.
        /// </param>
        /// <returns>
        /// The pass.
        /// </returns>
        internal SoundPass Decode(string path, SoundMeasurements measure, CancellationToken token, long? durationMs = null)
        {
            var windows = measure == SoundMeasurements.None ? SoundWindows.Plan(owner.Embeddings.Spec, durationMs) : null;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, measure == SoundMeasurements.None ? life : CancellationToken.None);
            var pass = owner.Decoder.Decode(path, owner.Embeddings.Spec.Inputs, measure, windows, stop.Token);
            return pass with { Inputs = [.. pass.Inputs.Select(input => SoundWindows.Align(input, pass.DurationMs))] };
        }

        /// <summary>
        /// Notes an attempt, and closes a recording whose attempts keep ending the process.
        /// </summary>
        /// <returns>
        /// Whether to go on with it.
        /// </returns>
        internal async Task<bool> BeginAsync(SoundJob job)
        {
            if (await owner.Store.BeginAsync(Model, job).ConfigureAwait(false) <= AttemptLimit) return true;
            await owner.Store.CloseAsync(Model, job, SoundState.Failed, "interrupted_repeatedly").ConfigureAwait(false);
            return false;
        }

        /// <summary>
        /// Describes the recordings of a file that was just analyzed.
        /// </summary>
        internal async Task DescribeAsync(IReadOnlyList<SoundJob> jobs, SoundPass pass, CancellationToken token)
        {
            var open = new List<SoundJob>(jobs.Count);
            foreach (var job in jobs)
                if (await BeginAsync(job).ConfigureAwait(false)) open.Add(job);
            if (open.Count > 0) await FinishAsync(open, pass, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Runs the models and keeps the outcome for every recording of the file.
        /// </summary>
        internal async Task FinishAsync(IReadOnlyList<SoundJob> jobs, SoundPass pass, CancellationToken token)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, life);
            SoundDescription? sound;
            // «Удалить модель» waits for this: once it is done, no model runs and no description comes.
            using var use = await owner.Installer.UseAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                sound = await AskAsync(pass.Inputs, stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                foreach (var job in jobs) await owner.Store.RetryAsync(Model, job, countFailure: false, delay: false).ConfigureAwait(false);
                // «Удалить модель» ends only the description; the portion goes on without it.
                token.ThrowIfCancellationRequested();
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                owner.Logger.LogWarning("The sound of recording {Recording} could not be described ({ErrorType}).", jobs[0].Recording, exception.GetType().Name);
                foreach (var job in jobs) await owner.Store.RetryAsync(Model, job, countFailure: true, delay: true).ConfigureAwait(false);
                return;
            }

            foreach (var job in jobs)
            {
                if (sound is null) await owner.Store.CloseAsync(Model, job, SoundState.TooShort).ConfigureAwait(false);
                else await owner.Store.SaveAsync(Model, job, sound).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Describes audio that is no recording of the library. Nothing is written down.
        /// </summary>
        /// <param name="inputs">
        /// The spectrograms the models read.
        /// </param>
        /// <param name="token">
        /// Stops between two runs of a model.
        /// </param>
        /// <returns>
        /// The description, or <see langword="null"/> when the audio is shorter than one window.
        /// </returns>
        internal async Task<SoundDescription?> DescribeAsync(IReadOnlyList<Spectrogram> inputs, CancellationToken token)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, life);
            using var use = await owner.Installer.UseAsync(token).ConfigureAwait(false);
            return await AskAsync(inputs, stop.Token).ConfigureAwait(false);
        }

        private async Task<SoundDescription?> AskAsync(IReadOnlyList<Spectrogram> inputs, CancellationToken stop)
        {
            var sound = await Task.Run(() => _session!.Describe(inputs, stop), stop).ConfigureAwait(false);
            // The last call of the runtime does not look at the token.
            life.ThrowIfCancellationRequested();
            if (sound is not null && !IsFinite(sound)) throw new InvalidDataException("The sound model answered with numbers that are none.");
            return sound;
        }

        private static bool IsFinite(SoundDescription sound) => sound.Vector.All(float.IsFinite) && sound.Vector.Any(v => v != 0) &&
            double.IsFinite(sound.Spread + sound.Voice + sound.Dance + (sound.Arousal ?? 0) + (sound.Valence ?? 0)) &&
            double.IsFinite(sound.Moods.Aggressive + sound.Moods.Happy + sound.Moods.Party + sound.Moods.Relaxed + sound.Moods.Sad) &&
            sound.Styles.All(s => double.IsFinite(s.Score));

        public void Dispose()
        {
            _session?.Dispose();
            _session = null;
        }
    }

    private IEmbeddingModel Embeddings => model;

    private SoundModelInstaller Installer => installer;

    private SoundStore Store => store;

    private ISoundDecoder Decoder => decoder;

    private ILogger Logger => logger;
}
