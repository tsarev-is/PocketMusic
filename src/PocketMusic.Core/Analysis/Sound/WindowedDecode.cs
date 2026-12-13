using System.Diagnostics;

namespace PocketMusic.Core.Analysis.Sound;

/// <summary>
/// Takes decoded samples.
/// </summary>
/// <param name="timeUs">
/// The time of the first one in the stream.
/// </param>
/// <param name="pcm">
/// Interleaved complete frames, valid only during the call.
/// </param>
internal delegate void PcmSink(long timeUs, ReadOnlySpan<float> pcm);

/// <summary>
/// A decoder that can be sent to a part of its stream.
/// </summary>
internal interface IPcmSource
{
    /// <summary>
    /// The sample rate; known once samples came.
    /// </summary>
    int Rate { get; }

    /// <summary>
    /// The channels; known once samples came.
    /// </summary>
    int Channels { get; }

    /// <summary>
    /// Goes to a part after the current one. The samples may begin earlier than it does.
    /// </summary>
    /// <param name="interval">
    /// The part; nothing that begins after its end has to be decoded.
    /// </param>
    void Select(SoundInterval interval);

    /// <summary>
    /// Decodes a little more.
    /// </summary>
    /// <param name="sink">
    /// Gets the samples, if some are ready.
    /// </param>
    /// <returns>
    /// Whether more may come; <see langword="false"/> at the end of the selected part or of the stream.
    /// </returns>
    bool Read(PcmSink sink);
}

/// <summary>
/// Makes the rows of a spectrogram from the samples of one part of a track.
/// </summary>
internal interface ISpectrogramMaker : IDisposable
{
    /// <summary>
    /// Takes interleaved complete frames.
    /// </summary>
    /// <param name="pcm">
    /// The samples.
    /// </param>
    void Feed(ReadOnlySpan<float> pcm);

    /// <summary>
    /// Ends the part.
    /// </summary>
    /// <returns>
    /// The rows, the first one at the beginning of the part.
    /// </returns>
    Spectrogram Finish();
}

/// <summary>
/// Makes the spectrograms of a track from its <see cref="SoundWindows"/> alone.
/// </summary>
internal sealed class WindowedDecode : IDisposable
{
    // A container may round its times to a millisecond.
    private const int LateMs = 2;

    // After a jump a stream may end this many samples before the length the analysis counted: the delay of an AAC encoder is 2112. At low rates no more
    // than a tenth of a second.
    private const int ShortSamples = 2400;

    private readonly IPcmSource _source;
    private readonly SoundWindows _windows;
    private readonly Func<SpectrogramRecipe, int, int, ISpectrogramMaker> _create;
    private readonly Dictionary<SpectrogramRecipe, (int Bands, float[] Data)> _rows = [];
    private readonly List<(SpectrogramParts Input, ISpectrogramMaker Maker)> _makers = [];
    private SoundInterval _interval;
    private long? _origin;
    private long _at, _first, _last;
    private bool _started, _late;

    private WindowedDecode(IPcmSource source, SoundWindows windows, Func<SpectrogramRecipe, int, int, ISpectrogramMaker> create)
    {
        _source = source;
        _windows = windows;
        _create = create;
        _interval = windows.Intervals[0];
    }

    /// <summary>
    /// The time the spectrograms took.
    /// </summary>
    internal TimeSpan FrontEnd { get; private set; }

    /// <summary>
    /// Decodes the windows.
    /// </summary>
    /// <param name="source">
    /// The decoder at the beginning of its stream.
    /// </param>
    /// <param name="windows">
    /// The windows.
    /// </param>
    /// <param name="token">
    /// Stops the pass.
    /// </param>
    /// <param name="create">
    /// Makes the rows of a recipe from samples of a rate and a number of channels; the native library without it.
    /// </param>
    /// <returns>
    /// The spectrograms with the length of the whole track, empty between the windows, and the time they took; <see langword="null"/> when the stream
    /// does not give the windows: it cannot be sought in exactly enough, or it is shorter than the analysis said. The caller decodes it whole then.
    /// </returns>
    internal static (IReadOnlyList<Spectrogram> Inputs, TimeSpan FrontEnd)? Run(IPcmSource source, SoundWindows windows, CancellationToken token,
        Func<SpectrogramRecipe, int, int, ISpectrogramMaker>? create = null)
    {
        using var decode = new WindowedDecode(source, windows, create ?? ((recipe, rate, channels) => new NativeSpectrogram(recipe, rate, channels)));
        foreach (var interval in windows.Intervals)
            if (!decode.Hear(interval, token)) return null;
        return ([.. windows.Inputs.Select(input => new Spectrogram(input.Recipe, decode._rows[input.Recipe].Bands, decode._rows[input.Recipe].Data))], decode.FrontEnd);
    }

    private bool Hear(SoundInterval interval, CancellationToken token)
    {
        _interval = interval;
        _started = false;
        _source.Select(interval);
        PcmSink take = Take;
        bool more;
        do
        {
            token.ThrowIfCancellationRequested();
            more = _source.Read(take);
            if (_late) return false;
        }
        while (more && !(_started && _at >= _last));
        // Samples may be missing only at the end of the track; anywhere else the models would read silence that is not there.
        return _started && _at >= Math.Min(_last, _windows.DurationMs * _source.Rate / 1000 - Math.Min(ShortSamples, _source.Rate / 10)) && Keep();
    }

    private void Take(long timeUs, ReadOnlySpan<float> pcm)
    {
        var (rate, channels) = (_source.Rate, _source.Channels);
        if (!_started)
        {
            _started = true;
            // The analysis counts the samples from the first one, whatever time the container gives it.
            _origin ??= _interval.StartMs == 0 ? timeUs : 0;
            _at = (long)Math.Round((timeUs - _origin.Value) * (double)rate / 1_000_000);
            _first = _interval.StartMs * rate / 1000;
            _last = _interval.EndMs * rate / 1000;
            if (_at - _first > (long)LateMs * rate / 1000)
            {
                _late = true;
                return;
            }
            if (_at > _first) _at = _first;
            foreach (var input in _windows.Inputs)
                if (input.Parts.Any(part => IsIn(input.Recipe, part))) _makers.Add((input, _create(input.Recipe, rate, channels)));
        }

        // Within a part the samples follow one another; only the first time counts.
        var frames = pcm.Length / channels;
        var skip = (int)Math.Clamp(_first - _at, 0, frames);
        var end = (int)Math.Clamp(_last - _at, skip, frames);
        _at += frames;
        if (end == skip) return;
        var clock = Stopwatch.GetTimestamp();
        foreach (var (_, maker) in _makers) maker.Feed(pcm[(skip * channels)..(end * channels)]);
        FrontEnd += Stopwatch.GetElapsedTime(clock);
    }

    private bool IsIn(SpectrogramRecipe recipe, (int Start, int Length) part)
    {
        var start = (long)part.Start * SoundWindows.StepMs(recipe);
        return start >= _interval.StartMs && start <= _interval.EndMs;
    }

    private bool Keep()
    {
        var clock = Stopwatch.GetTimestamp();
        foreach (var (input, maker) in _makers)
        {
            var made = maker.Finish();
            if (!_rows.TryGetValue(input.Recipe, out var rows)) _rows[input.Recipe] = rows = (made.Bands, new float[input.Frames * made.Bands]);
            var before = (int)(_interval.StartMs / SoundWindows.StepMs(input.Recipe));
            foreach (var (start, length) in input.Parts.Where(part => IsIn(input.Recipe, part)))
            {
                // The last rows of a track may be missing with its last samples; they stay silent, as after its end.
                var count = Math.Min(length, made.Frames - (start - before));
                if (count < length && _at >= _last && _interval.EndMs < _windows.DurationMs) return false;
                if (count > 0) made.Data.AsSpan((start - before) * made.Bands, count * made.Bands).CopyTo(rows.Data.AsSpan(start * made.Bands));
            }
            maker.Dispose();
        }
        _makers.Clear();
        FrontEnd += Stopwatch.GetElapsedTime(clock);
        return true;
    }

    public void Dispose()
    {
        foreach (var (_, maker) in _makers) maker.Dispose();
        _makers.Clear();
    }
}
