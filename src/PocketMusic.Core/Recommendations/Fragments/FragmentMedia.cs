namespace PocketMusic.Core.Recommendations.Fragments;

/// <summary>
/// The limits of a fragment of a candidate.
/// </summary>
public static class FragmentTuning
{
    /// <summary>
    /// The longest part of a track that is heard.
    /// </summary>
    public const int Seconds = 45;

    /// <summary>
    /// The shortest part of a longer track that tells how it sounds.
    /// </summary>
    public const int LeastSeconds = 30;

    /// <summary>
    /// How far from the middle of the track a stream may put the decoder: its index has a place every few seconds.
    /// </summary>
    public const int SeekSeconds = 10;

    /// <summary>
    /// The most bytes one fragment may load, its headers included.
    /// </summary>
    internal const long MostBytes = 8 * 1024 * 1024;

    // The headers, the index, and the blocks both ends of the fragment lie in.
    private const long Overhead = 1024 * 1024;

    /// <summary>
    /// The most bytes a fragment may load of a file: its share of the track, with room for an uneven bit rate. A stream that can only be read from its
    /// start does not fit in.
    /// </summary>
    /// <param name="length">
    /// The length of the file.
    /// </param>
    /// <param name="durationMs">
    /// The length of the track, 0 when unknown.
    /// </param>
    /// <returns>
    /// The limit.
    /// </returns>
    internal static long MostBytesOf(long length, long durationMs) => Math.Min(MostBytes, durationMs switch
    {
        <= 0 => 3 * Overhead,
        <= Seconds * 1000 => length,
        _ => (long)(1.5 * length * Seconds * 1000 / durationMs) + Overhead,
    });

    /// <summary>
    /// Where the fragment begins: it lies in the middle of the track.
    /// </summary>
    /// <param name="durationMs">
    /// The length of the track, 0 when unknown.
    /// </param>
    /// <returns>
    /// The beginning in milliseconds, 0 for a track that is no longer than a fragment.
    /// </returns>
    public static long StartMs(long durationMs) => Math.Max(0, (durationMs - Seconds * 1000) / 2);
}

/// <summary>
/// The encoded audio a fragment is decoded from. Its bytes lie only in the cache of the app and go when it is disposed.
/// </summary>
public abstract class FragmentMedia : IDisposable
{
    /// <summary>
    /// The length in bytes.
    /// </summary>
    public abstract long Length { get; }

    /// <summary>
    /// The audio is the fragment itself; otherwise it is the whole track, and the decoder goes to its middle.
    /// </summary>
    public bool IsCut { get; protected init; }

    /// <summary>
    /// The length of the track as its source gives it, 0 when unknown.
    /// </summary>
    public long DurationMs { get; init; }

    /// <summary>
    /// Where the decoder begins.
    /// </summary>
    /// <param name="containerMs">
    /// The length of the track as the audio itself gives it, 0 when unknown.
    /// </param>
    /// <returns>
    /// The beginning in milliseconds.
    /// </returns>
    /// <exception cref="NotSupportedException">
    /// Nobody knows the length: the middle cannot be found.
    /// </exception>
    public long StartMs(long containerMs)
    {
        if (IsCut)
        {
            return 0;
        }

        var duration = containerMs > 0 ? containerMs : DurationMs;
        return duration > 0 ? FragmentTuning.StartMs(duration) : throw new NotSupportedException("The length of the track is unknown.");
    }

    /// <summary>
    /// Checks that a pass has heard a fragment: no more than one, and no less, unless the whole track is shorter.
    /// </summary>
    /// <param name="decodedMs">
    /// The decoded length.
    /// </param>
    /// <exception cref="InvalidDataException">
    /// It has not.
    /// </exception>
    internal void CheckDecoded(long decodedMs)
    {
        if (decodedMs > FragmentTuning.Seconds * 1000 || decodedMs < FragmentTuning.LeastSeconds * 1000 && DurationMs is <= 0 or > (FragmentTuning.Seconds * 1000))
        {
            throw new InvalidDataException("The decoded part of the track is no fragment.");
        }
    }

    /// <summary>
    /// Why bytes could not be had: a decoder reports only that the stream ended.
    /// </summary>
    public Exception? Failure { get; private set; }

    /// <summary>
    /// Reads bytes, loading them first when they are not here. Called on a thread of the decoder.
    /// </summary>
    /// <param name="position">
    /// The place in the audio.
    /// </param>
    /// <param name="buffer">
    /// Receives the bytes.
    /// </param>
    /// <returns>
    /// How many were read, 0 at the end and after a <see cref="Failure"/>.
    /// </returns>
    public int Read(long position, Span<byte> buffer)
    {
        if (Failure is not null || position < 0 || position >= Length || buffer.Length == 0)
        {
            return 0;
        }

        try
        {
            return ReadCore(position, buffer);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Failure = exception;
            return 0;
        }
    }

    /// <summary>
    /// Reads bytes inside the audio.
    /// </summary>
    /// <param name="position">
    /// The place in the audio.
    /// </param>
    /// <param name="buffer">
    /// Receives the bytes.
    /// </param>
    /// <returns>
    /// How many were read.
    /// </returns>
    protected abstract int ReadCore(long position, Span<byte> buffer);

    /// <summary>
    /// Removes the bytes from the cache.
    /// </summary>
    public abstract void Dispose();
}

/// <summary>
/// Decodes the fragment of a candidate for the sound models.
/// </summary>
public interface IFragmentDecoder
{
    /// <summary>
    /// Decodes at most <see cref="FragmentTuning.Seconds"/> from the middle of the track. It measures nothing and keeps nothing.
    /// </summary>
    /// <param name="media">
    /// The encoded audio.
    /// </param>
    /// <param name="inputs">
    /// The spectrograms to make.
    /// </param>
    /// <param name="token">
    /// Stops the pass.
    /// </param>
    /// <returns>
    /// The spectrograms with the decoded length.
    /// </returns>
    Analysis.Sound.SoundPass Decode(FragmentMedia media, IReadOnlyList<Analysis.Sound.SpectrogramRecipe> inputs, CancellationToken token);
}

/// <summary>
/// The address of a stream is no longer valid: it has to be resolved again.
/// </summary>
internal sealed class FragmentExpiredException() : IOException("The address of the fragment has expired.");
