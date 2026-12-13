using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PocketMusic.Core.Analysis.Sound;

/// <summary>
/// Owns the native state of one spectrogram on the decoding thread.
/// </summary>
internal sealed unsafe partial class NativeSpectrogram : SafeHandleZeroOrMinusOneIsInvalid, ISpectrogramMaker
{
    private readonly SpectrogramRecipe _recipe;
    private readonly int _channels;

    internal NativeSpectrogram(SpectrogramRecipe recipe, int rate, int channels, int seconds = SoundTuning.LongestSeconds) : base(true)
    {
        if (rate is < 8000 or > 384000 || channels is < 1 or > 8)
            throw new NotSupportedException("Unsupported PCM geometry.");
        _recipe = recipe;
        _channels = channels;
        var limit = recipe == SpectrogramRecipe.MusiCnn ? seconds * 16000L / 256 : seconds * 50L;
        SetHandle(pm_mel_new((uint)recipe, (uint)rate, (uint)channels, (nuint)limit));
        if (IsInvalid) throw new InvalidOperationException("The native spectrogram could not start.");
    }

    /// <summary>
    /// Whether the limit is reached: more samples change nothing.
    /// </summary>
    internal bool IsFull { get; private set; }

    public void Feed(ReadOnlySpan<float> pcm)
    {
        if (IsFull) return;
        if (pcm.Length % _channels != 0) throw new InvalidDataException("Incomplete PCM frame.");
        fixed (float* samples = pcm)
        {
            var result = pm_mel_feed(this, samples, (nuint)(pcm.Length / _channels));
            if (result < 0) throw new InvalidOperationException("Spectrogram feed failed.");
            IsFull = result == 1;
        }
    }

    public Spectrogram Finish()
    {
        if (pm_mel_finish(this, out var output) != 0 || output.Bands == 0 || output.Frames > 1 << 20)
            throw new InvalidOperationException("Incomplete spectrogram.");
        var length = (int)(output.Frames * output.Bands);
        return new(_recipe, (int)output.Bands, length == 0 ? [] : new ReadOnlySpan<float>(output.Data, length).ToArray());
    }

    protected override bool ReleaseHandle() => pm_mel_free(handle) == 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct Output
    {
        public float* Data;
        public nuint Frames;
        public uint Bands;
    }

    [LibraryImport("pmaudio")]
    private static partial nint pm_mel_new(uint recipe, uint rate, uint channels, nuint limit);
    [LibraryImport("pmaudio")]
    private static partial int pm_mel_feed(NativeSpectrogram handle, float* pcm, nuint frames);
    [LibraryImport("pmaudio")]
    private static partial int pm_mel_finish(NativeSpectrogram handle, out Output output);
    [LibraryImport("pmaudio")]
    private static partial int pm_mel_free(nint handle);
}
