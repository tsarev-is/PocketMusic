using System.Buffers;
using System.Buffers.Text;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// Reads and writes the compressed Chromaprint fingerprint the analyzer stores in <c>file_analysis.fingerprint</c> (Base64Url of the
/// format AcoustID takes: an algorithm byte, a 24-bit count, then 3-bit and 5-bit packed bit deltas), and compares two of them.
/// </summary>
public static class ChromaprintCodec
{
    private const int MaxNormalValue = 7;

    /// <summary>
    /// Decodes a stored fingerprint.
    /// </summary>
    /// <param name="encoded">
    /// Base64Url text as stored.
    /// </param>
    /// <returns>
    /// The 32-bit sub-fingerprints, or <see langword="null"/> when the text is not a fingerprint.
    /// </returns>
    public static uint[]? Decode(string? encoded)
    {
        if (string.IsNullOrEmpty(encoded))
        {
            return null;
        }

        byte[] bytes;
        try
        {
            bytes = Base64Url.DecodeFromChars(encoded);
        }
        catch (FormatException)
        {
            return null;
        }

        return Decompress(bytes);
    }

    /// <summary>
    /// Encodes sub-fingerprints the way the analyzer stores them.
    /// </summary>
    /// <param name="fingerprint">
    /// The sub-fingerprints.
    /// </param>
    /// <param name="algorithm">
    /// The algorithm byte.
    /// </param>
    /// <returns>
    /// Base64Url text.
    /// </returns>
    public static string Encode(IReadOnlyList<uint> fingerprint, byte algorithm = 1)
    {
        var normal = new List<int>();
        var exceptional = new List<int>();
        uint previous = 0;
        foreach (var item in fingerprint)
        {
            var x = item ^ previous;
            previous = item;
            int bit = 1, lastBit = 0;
            while (x != 0)
            {
                if ((x & 1) != 0)
                {
                    var value = bit - lastBit;
                    if (value >= MaxNormalValue)
                    {
                        normal.Add(MaxNormalValue);
                        exceptional.Add(value - MaxNormalValue);
                    }
                    else
                    {
                        normal.Add(value);
                    }

                    lastBit = bit;
                }

                x >>= 1;
                bit++;
            }

            normal.Add(0);
        }

        var output = new List<byte>
        {
            algorithm,
            (byte)((fingerprint.Count >> 16) & 0xFF),
            (byte)((fingerprint.Count >> 8) & 0xFF),
            (byte)(fingerprint.Count & 0xFF),
        };
        output.AddRange(Pack(normal, 3));
        output.AddRange(Pack(exceptional, 5));
        return Base64Url.EncodeToString(output.ToArray());
    }

    /// <summary>
    /// The best share of equal bits between two fingerprints over the shifts within <paramref name="maxShift"/> items, counted on the
    /// overlapping part (at least <paramref name="minOverlap"/> items).
    /// </summary>
    /// <param name="a">
    /// One fingerprint.
    /// </param>
    /// <param name="b">
    /// The other.
    /// </param>
    /// <param name="maxShift">
    /// The largest shift tried, in items (about 0.124 s each).
    /// </param>
    /// <param name="minOverlap">
    /// The smallest overlap that counts.
    /// </param>
    /// <returns>
    /// A value from 0 to 1; 0 when the overlap is too short.
    /// </returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static double Similarity(uint[] a, uint[] b, int maxShift = 16, int minOverlap = 32)
    {
        var best = 0d;
        for (var shift = -maxShift; shift <= maxShift; shift++)
        {
            var startA = Math.Max(0, shift);
            var startB = Math.Max(0, -shift);
            var length = Math.Min(a.Length - startA, b.Length - startB);
            if (length < minOverlap)
            {
                continue;
            }

            var left = a.AsSpan(startA, length);
            var right = b.AsSpan(startB, length);
            long differing = 0;
            for (var i = 0; i < left.Length; i++)
            {
                differing += BitOperations.PopCount(left[i] ^ right[i]);
            }

            best = Math.Max(best, 1 - differing / (32d * length));
        }

        return best;
    }

    /// <summary>
    /// The similarity of two fingerprints when one of the files plays a little faster: a copy somebody uploaded with another speed is the same recording.
    /// </summary>
    /// <param name="a">
    /// One fingerprint.
    /// </param>
    /// <param name="b">
    /// The other.
    /// </param>
    /// <returns>
    /// The best similarity over the speeds from 4 % slower to 4 % faster.
    /// </returns>
    public static double SimilarityAtAnySpeed(uint[] a, uint[] b)
    {
        var best = Similarity(a, b);
        for (var step = -8; step <= 8 && best < 1; step++)
        {
            var speed = 1 + step * 0.005;
            var stretched = new uint[(int)(b.Length / speed)];
            for (var i = 0; i < stretched.Length; i++)
            {
                stretched[i] = b[Math.Min(b.Length - 1, (int)(i * speed))];
            }

            best = Math.Max(best, Similarity(a, stretched));
        }

        return best;
    }

    /// <summary>
    /// Whether two fingerprints reach <paramref name="minSimilarity"/> in <see cref="Similarity"/>, exactly, at a part of its cost: the
    /// differing bits of a shift only grow along the overlap, so a shift is left as soon as they exceed what the bar allows for the whole
    /// overlap. Different recordings differ in about half of the bits and are left after a few hundred items.
    /// </summary>
    /// <param name="a">
    /// One fingerprint.
    /// </param>
    /// <param name="b">
    /// The other.
    /// </param>
    /// <param name="minSimilarity">
    /// The bar of <see cref="Similarity"/>.
    /// </param>
    /// <param name="maxShift">
    /// The largest shift tried, in items.
    /// </param>
    /// <param name="minOverlap">
    /// The smallest overlap that counts.
    /// </param>
    /// <returns>
    /// <see langword="true"/> exactly when <see cref="Similarity"/> of the pair is at least <paramref name="minSimilarity"/>.
    /// </returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static bool Reaches(uint[] a, uint[] b, double minSimilarity, int maxShift = 16, int minOverlap = 32)
    {
        for (var shift = -maxShift; shift <= maxShift; shift++)
        {
            var startA = Math.Max(0, shift);
            var startB = Math.Max(0, -shift);
            var length = Math.Min(a.Length - startA, b.Length - startB);
            if (length < minOverlap)
            {
                continue;
            }

            var left = a.AsSpan(startA, length);
            var right = b.AsSpan(startB, length);

            // The most differing bits the bar allows; one bit more keeps the rounding of the score on the safe side. Two items are
            // compared at once.
            var budget = (long)Math.Floor((1 - minSimilarity) * 32d * length) + 1;
            var pairsLeft = MemoryMarshal.Cast<uint, ulong>(left);
            var pairsRight = MemoryMarshal.Cast<uint, ulong>(right);
            long differing = 0;
            var i = 0;
            for (; i < pairsLeft.Length && differing <= budget; i++)
            {
                differing += BitOperations.PopCount(pairsLeft[i] ^ pairsRight[i]);
            }

            if (i < pairsLeft.Length)
            {
                continue;
            }

            if ((length & 1) == 1)
            {
                differing += BitOperations.PopCount(left[length - 1] ^ right[length - 1]);
            }

            if (1 - differing / (32d * length) >= minSimilarity)
            {
                return true;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static uint[]? Decompress(byte[] input)
    {
        if (input.Length < 4)
        {
            return null;
        }

        var count = (input[1] << 16) | (input[2] << 8) | input[3];
        var data = input.AsSpan(4);
        var totalBits = (long)data.Length * 8;
        var values = ArrayPool<int>.Shared.Rent(Math.Max(1, (int)(totalBits / 3)));
        try
        {
            var used = 0;
            var found = 0;
            long bit = 0;
            while (found < count)
            {
                if (bit + 3 > totalBits)
                {
                    return null;
                }

                var value = ReadBits(data, bit, 3);
                bit += 3;
                values[used++] = value;
                if (value == 0)
                {
                    found++;
                }
            }

            var exceptional = (long)(((used * 3) + 7) / 8) * 8;
            for (var i = 0; i < used; i++)
            {
                if (values[i] == MaxNormalValue)
                {
                    if (exceptional + 5 > totalBits)
                    {
                        return null;
                    }

                    values[i] += ReadBits(data, exceptional, 5);
                    exceptional += 5;
                }
            }

            var output = new uint[count];
            int index = 0, lastBit = 0;
            uint current = 0;
            for (var i = 0; i < used; i++)
            {
                var step = values[i];
                if (step == 0)
                {
                    output[index] = index > 0 ? current ^ output[index - 1] : current;
                    current = 0;
                    lastBit = 0;
                    index++;
                    continue;
                }

                var position = step + lastBit;
                lastBit = position;
                if (position > 32)
                {
                    return null;
                }

                current |= 1u << (position - 1);
            }

            return output;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(values);
        }
    }

    /// <summary>
    /// Reads up to 8 bits, least significant first, starting at a bit of the data.
    /// </summary>
    private static int ReadBits(ReadOnlySpan<byte> data, long bit, int width)
    {
        var index = (int)(bit >> 3);
        int word = data[index];
        if (index + 1 < data.Length)
        {
            word |= data[index + 1] << 8;
        }

        return (word >> (int)(bit & 7)) & ((1 << width) - 1);
    }

    private static IEnumerable<byte> Pack(IReadOnlyList<int> values, int width)
    {
        var total = (values.Count * width + 7) / 8;
        var bytes = new byte[total];
        var bitPosition = 0;
        foreach (var value in values)
        {
            for (var i = 0; i < width; i++, bitPosition++)
            {
                if (((value >> i) & 1) != 0)
                {
                    bytes[bitPosition / 8] |= (byte)(1 << (bitPosition % 8));
                }
            }
        }

        return bytes;
    }
}
