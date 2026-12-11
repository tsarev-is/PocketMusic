using System.Buffers.Text;
using System.Numerics;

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

            long differing = 0;
            for (var i = 0; i < length; i++)
            {
                differing += BitOperations.PopCount(a[startA + i] ^ b[startB + i]);
            }

            best = Math.Max(best, 1 - differing / (32d * length));
        }

        return best;
    }

    private static uint[]? Decompress(byte[] input)
    {
        if (input.Length < 4)
        {
            return null;
        }

        var count = (input[1] << 16) | (input[2] << 8) | input[3];
        var reader = new BitReader(input, 4);
        var bits = new List<int>();
        var found = 0;
        var exceptionalCount = 0;
        while (found < count)
        {
            if (!reader.TryRead(3, out var value))
            {
                return null;
            }

            bits.Add(value);
            if (value == 0)
            {
                found++;
            }
            else if (value == MaxNormalValue)
            {
                exceptionalCount++;
            }
        }

        var exceptional = new BitReader(input, 4 + ((bits.Count * 3) + 7) / 8);
        for (var i = 0; i < bits.Count; i++)
        {
            if (bits[i] == MaxNormalValue)
            {
                if (!exceptional.TryRead(5, out var extra))
                {
                    return null;
                }

                bits[i] += extra;
            }
        }

        var output = new uint[count];
        int index = 0, lastBit = 0;
        uint current = 0;
        foreach (var bit in bits)
        {
            if (bit == 0)
            {
                output[index] = index > 0 ? current ^ output[index - 1] : current;
                current = 0;
                lastBit = 0;
                index++;
                continue;
            }

            var position = bit + lastBit;
            lastBit = position;
            if (position > 32)
            {
                return null;
            }

            current |= 1u << (position - 1);
        }

        return output;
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

    private struct BitReader(byte[] data, int offset)
    {
        private long _bit = (long)offset * 8;

        public bool TryRead(int width, out int value)
        {
            value = 0;
            if (_bit + width > (long)data.Length * 8)
            {
                return false;
            }

            for (var i = 0; i < width; i++, _bit++)
            {
                if (((data[_bit / 8] >> (int)(_bit % 8)) & 1) != 0)
                {
                    value |= 1 << i;
                }
            }

            return true;
        }
    }
}
