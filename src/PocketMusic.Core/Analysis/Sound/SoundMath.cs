using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Analysis.Sound;

/// <summary>
/// The limits of the sound analysis.
/// </summary>
public static class SoundTuning
{
    /// <summary>
    /// The part of a long track that is heard, from its start: 15 minutes. It bounds the memory of the spectrograms to about 45 MB.
    /// </summary>
    public const int LongestSeconds = 900;

    /// <summary>
    /// The styles kept for a track.
    /// </summary>
    public const int Styles = 5;

    /// <summary>
    /// The recordings a basis is found on, and the numbers a vector keeps in it.
    /// </summary>
    public const int BasisRecordings = 1000, BasisSize = 128;
}

/// <summary>
/// The arithmetic around the models: which windows of a track they hear and what their answers add up to.
/// </summary>
internal static class SoundMath
{
    /// <summary>
    /// The first rows of the windows: every step, or, when that makes too many, as many as allowed spread evenly from the first to the last.
    /// </summary>
    internal static int[] Windows(int frames, int window, int step, int most)
    {
        if (frames < window) return [];
        var count = (frames - window) / step + 1;
        if (count <= most) return [.. Enumerable.Range(0, count).Select(i => i * step)];
        return [.. Enumerable.Range(0, most).Select(i => (int)Math.Round((double)i * (count - 1) / (most - 1), MidpointRounding.ToEven) * step)];
    }

    /// <summary>
    /// The windows of one length around the middle of a track, the last one shorter at the end of a short track.
    /// </summary>
    internal static (int Start, int Length)[] Middle(int frames, int window, int most)
    {
        var wanted = Math.Min(frames, window * most);
        var first = (frames - wanted) / 2;
        return [.. Enumerable.Range(0, (wanted + window - 1) / window).Select(i => (first + i * window, Math.Min(window, wanted - i * window)))];
    }

    /// <summary>
    /// The mean of rows of equal length and their standard deviation around it, over all numbers of a row together.
    /// </summary>
    internal static (float[] Mean, double Spread) Summarize(ReadOnlySpan<float> rows, int size)
    {
        var count = rows.Length / size;
        var mean = new double[size];
        for (var row = 0; row < count; row++)
            for (var i = 0; i < size; i++) mean[i] += rows[row * size + i];
        for (var i = 0; i < size; i++) mean[i] /= count;
        double sum = 0;
        for (var row = 0; row < count; row++)
            for (var i = 0; i < size; i++)
            {
                var difference = rows[row * size + i] - mean[i];
                sum += difference * difference;
            }
        return ([.. mean.Select(v => (float)v)], Math.Sqrt(sum / count));
    }

    /// <summary>
    /// Repeats a spectrogram that is shorter than a window until it fills one, as Essentia does with the last patch of a track.
    /// </summary>
    /// <param name="sound">
    /// At least one row.
    /// </param>
    /// <param name="frames">
    /// The rows of the window.
    /// </param>
    /// <returns>
    /// The spectrogram itself when it is long enough.
    /// </returns>
    internal static Spectrogram Fill(Spectrogram sound, int frames)
    {
        if (sound.Frames >= frames) return sound;
        var data = new float[frames * sound.Bands];
        for (var i = 0; i < data.Length; i++) data[i] = sound.Data[i % (sound.Frames * sound.Bands)];
        return sound with { Data = data };
    }

    internal static double Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        // Four sums at once: the processor does not wait for one addition before it begins the next. The slice checks the length once for all.
        b = b[..a.Length];
        ref var x = ref MemoryMarshal.GetReference(a);
        ref var y = ref MemoryMarshal.GetReference(b);
        var count = Vector<float>.Count;
        Vector<float> sum = Vector<float>.Zero, second = sum, third = sum, fourth = sum;
        var i = 0;
        for (; i <= a.Length - 4 * count; i += 4 * count)
        {
            sum += Vector.LoadUnsafe(ref x, (nuint)i) * Vector.LoadUnsafe(ref y, (nuint)i);
            second += Vector.LoadUnsafe(ref x, (nuint)(i + count)) * Vector.LoadUnsafe(ref y, (nuint)(i + count));
            third += Vector.LoadUnsafe(ref x, (nuint)(i + 2 * count)) * Vector.LoadUnsafe(ref y, (nuint)(i + 2 * count));
            fourth += Vector.LoadUnsafe(ref x, (nuint)(i + 3 * count)) * Vector.LoadUnsafe(ref y, (nuint)(i + 3 * count));
        }

        sum += second + third + fourth;
        for (; i <= a.Length - count; i += count) sum += Vector.LoadUnsafe(ref x, (nuint)i) * Vector.LoadUnsafe(ref y, (nuint)i);
        double result = Vector.Sum(sum);
        for (; i < a.Length; i++) result += a[i] * b[i];
        return result;
    }

    internal static double Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var norm = Math.Sqrt(Dot(a, a) * Dot(b, b));
        return norm > 0 ? Dot(a, b) / norm : 0;
    }

    /// <summary>
    /// The vector with the length 1; a vector without a length stays as it is.
    /// </summary>
    internal static float[] Normalize(float[] vector)
    {
        var norm = Math.Sqrt(Dot(vector, vector));
        return norm > 0 ? [.. vector.Select(v => (float)(v / norm))] : vector;
    }

    internal static byte[] Pack(ReadOnlySpan<float> values)
    {
        var bytes = new byte[values.Length * 2];
        for (var i = 0; i < values.Length; i++) BinaryPrimitives.WriteHalfLittleEndian(bytes.AsSpan(i * 2), (Half)values[i]);
        return bytes;
    }

    internal static float[] Unpack(ReadOnlySpan<byte> bytes)
    {
        var values = new float[bytes.Length / 2];
        for (var i = 0; i < values.Length; i++) values[i] = (float)BinaryPrimitives.ReadHalfLittleEndian(bytes[(i * 2)..]);
        return values;
    }
}

/// <summary>
/// The directions the vectors of a library spread along most: 1280 numbers become 128, a tenth of the space in the database and in every backup.
/// </summary>
/// <remarks>
/// The vectors are not centred first. Their products, and with them the cosines the owner judged, then stay almost the same.
/// </remarks>
internal sealed class SoundBasis
{
    private readonly float[][] _rows;

    internal SoundBasis(float[][] rows) => _rows = rows;

    internal int Dims => _rows.Length;

    /// <summary>
    /// The length of a vector before it is packed.
    /// </summary>
    internal int Size => _rows.Length == 0 ? 0 : _rows[0].Length;

    /// <summary>
    /// Finds the basis by repeated multiplication with the vectors, the same for the same input.
    /// </summary>
    internal static SoundBasis Fit(IReadOnlyList<float[]> vectors, int dims, CancellationToken token = default)
    {
        var size = vectors[0].Length;
        dims = Math.Min(dims, Math.Min(size, vectors.Count));
        var random = new Random(1280);
        var basis = new float[dims][];
        for (var k = 0; k < dims; k++) basis[k] = [.. Enumerable.Range(0, size).Select(_ => random.NextSingle() - 0.5f)];
        Orthonormalize(basis, random);
        for (var round = 0; round < 12; round++)
        {
            var next = new float[dims][];
            Parallel.For(0, dims, new ParallelOptions { MaxDegreeOfParallelism = 2, TaskScheduler = QuietThreads.Scheduler, CancellationToken = token }, k =>
            {
                var sum = new float[size];
                foreach (var vector in vectors) AddScaled(sum, vector, (float)SoundMath.Dot(vector, basis[k]));
                next[k] = sum;
            });
            Orthonormalize(next, random);
            basis = next;
        }
        return new(basis);
    }

    internal float[] Project(ReadOnlySpan<float> vector)
    {
        var result = new float[_rows.Length];
        for (var k = 0; k < result.Length; k++) result[k] = (float)SoundMath.Dot(vector, _rows[k]);
        return result;
    }

    internal byte[] Pack() => SoundMath.Pack([.. _rows.SelectMany(r => r)]);

    internal static SoundBasis Unpack(byte[] bytes, int dims)
    {
        var values = SoundMath.Unpack(bytes);
        var size = values.Length / dims;
        return new([.. Enumerable.Range(0, dims).Select(k => values[(k * size)..((k + 1) * size)])]);
    }

    private static void Orthonormalize(float[][] rows, Random random)
    {
        for (var k = 0; k < rows.Length; k++)
        {
            // Twice: the first pass leaves a rounding error when a row is almost a mix of the previous ones.
            for (var pass = 0; pass < 2; pass++)
                for (var j = 0; j < k; j++) AddScaled(rows[k], rows[j], -(float)SoundMath.Dot(rows[k], rows[j]));
            var norm = Math.Sqrt(SoundMath.Dot(rows[k], rows[k]));
            if (norm < 1e-12)
            {
                // Fewer directions than asked for: any other one will do, nothing lies along it.
                for (var i = 0; i < rows[k].Length; i++) rows[k][i] = random.NextSingle() - 0.5f;
                k--;
                continue;
            }
            var scale = (float)(1 / norm);
            for (var i = 0; i < rows[k].Length; i++) rows[k][i] *= scale;
        }
    }

    private static void AddScaled(float[] target, ReadOnlySpan<float> source, float scale)
    {
        var factor = new Vector<float>(scale);
        var i = 0;
        for (; i <= target.Length - Vector<float>.Count; i += Vector<float>.Count)
            (new Vector<float>(target, i) + factor * new Vector<float>(source[i..])).CopyTo(target, i);
        for (; i < target.Length; i++) target[i] += scale * source[i];
    }
}

/// <summary>
/// The tempo of a track from the beats a model marks in its spectrogram.
/// </summary>
internal static class BeatTempo
{
    private const double FramesPerSecond = 50;

    /// <summary>
    /// The rows a beat stands at: the highest answer within 70 ms on both sides, more likely a beat than not. This is the simple reading of
    /// Beat This!.
    /// </summary>
    internal static List<int> Beats(ReadOnlySpan<float> logits)
    {
        const int reach = 3;
        var beats = new List<int>();
        for (var i = 0; i < logits.Length; i++)
        {
            if (!(logits[i] > 0)) continue;
            var highest = true;
            for (var j = Math.Max(0, i - reach); j <= Math.Min(logits.Length - 1, i + reach); j++) highest &= logits[j] <= logits[i];
            // Equal answers side by side are one beat.
            if (highest && (beats.Count == 0 || i - beats[^1] > 1)) beats.Add(i);
        }
        return beats;
    }

    /// <summary>
    /// The tempo of a steady beat.
    /// </summary>
    /// <param name="windows">
    /// The beats of each window, in rows.
    /// </param>
    /// <returns>
    /// Beats a minute, or <see langword="null"/> for a few beats or beats without a common step.
    /// </returns>
    internal static double? Bpm(IEnumerable<IReadOnlyList<int>> windows)
    {
        var steps = windows.SelectMany(beats => beats.Zip(beats.Skip(1), (a, b) => (double)(b - a))).Order().ToArray();
        if (steps.Length < 7) return null;
        // The median step is right to a row (20 ms); the mean of the steps near it is right to a fraction of a beat a minute.
        var median = steps[steps.Length / 2];
        var near = steps.Where(step => Math.Abs(step - median) <= Math.Max(1.01, median * 0.12)).ToArray();
        if (near.Length < steps.Length * 0.6) return null;
        var bpm = 60 * FramesPerSecond / near.Average();
        return bpm is >= 30 and <= 300 ? Math.Round(bpm, 1) : null;
    }
}
