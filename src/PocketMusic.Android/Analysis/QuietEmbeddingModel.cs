using PocketMusic.Core.Analysis.Sound;

namespace PocketMusic.Android.Analysis;

/// <summary>
/// Runs a model at the priority of background threads, the threads of its runtime included: they are started while the models load and inherit it.
/// The player keeps the processor.
/// </summary>
internal sealed class QuietEmbeddingModel(IEmbeddingModel model) : IEmbeddingModel
{
    /// <inheritdoc />
    public SoundModelSpec Spec => model.Spec;

    /// <inheritdoc />
    public IEmbeddingSession Open(string directory) => MediaCodecDecoder.Background(() => new Session(model.Open(directory)));

    private sealed class Session(IEmbeddingSession session) : IEmbeddingSession
    {
        public SoundDescription? Describe(IReadOnlyList<Spectrogram> inputs, CancellationToken token) =>
            MediaCodecDecoder.Background(() => session.Describe(inputs, token));

        public void Dispose() => session.Dispose();
    }
}
