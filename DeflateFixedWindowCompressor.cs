using System;
using System.IO;

namespace FicheroStudio.Services;

/// <summary>
/// Small fixed-Huffman DEFLATE encoder constrained to a 1 KiB LZ77 window.
/// The output is wrapped in a ZLIB stream with CMF/FLG 28 15 (CINFO=2).
/// </summary>
internal static class DeflateFixedWindowCompressor
{
    private const int WindowSize = 1024;
    private const int MaxMatchLength = 258;
    private const int MaxChainCandidates = 64;
    private const int HashSize = 1 << 16;

    private static readonly int[] LengthBases =
    {
        3, 4, 5, 6, 7, 8, 9, 10, 11, 13,
        15, 17, 19, 23, 27, 31, 35, 43, 51, 59,
        67, 83, 99, 115, 131, 163, 195, 227, 258
    };

    private static readonly int[] LengthExtraBits =
    {
        0, 0, 0, 0, 0, 0, 0, 0, 1, 1,
        1, 1, 2, 2, 2, 2, 3, 3, 3, 3,
        4, 4, 4, 4, 5, 5, 5, 5, 0
    };

    private static readonly int[] DistanceBases =
    {
        1, 2, 3, 4, 5, 7, 9, 13, 17, 25,
        33, 49, 65, 97, 129, 193, 257, 385, 513, 769,
        1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577
    };

    private static readonly int[] DistanceExtraBits =
    {
        0, 0, 0, 0, 1, 1, 2, 2, 3, 3,
        4, 4, 5, 5, 6, 6, 7, 7, 8, 8,
        9, 9, 10, 10, 11, 11, 12, 12, 13, 13
    };

    public static byte[] CompressZlib(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);

        using var deflateOutput = new MemoryStream();
        var bits = new BitWriter(deflateOutput);

        // One final DEFLATE block, BTYPE=01 (fixed Huffman codes).
        bits.WriteBits(1, 1);
        bits.WriteBits(1, 2);

        int[] head = new int[HashSize];
        int[] previous = new int[data.Length];
        Array.Fill(head, -1);
        Array.Fill(previous, -1);

        int position = 0;
        while (position < data.Length)
        {
            int bestLength = 0;
            int bestDistance = 0;

            if (position + 2 < data.Length)
            {
                int hash = HashAt(data, position);
                int candidate = head[hash];
                int examined = 0;
                int maximumLength = Math.Min(MaxMatchLength, data.Length - position);

                while (candidate >= 0 &&
                       position - candidate <= WindowSize &&
                       examined < MaxChainCandidates)
                {
                    if (data[candidate] == data[position] &&
                        data[candidate + 1] == data[position + 1] &&
                        data[candidate + 2] == data[position + 2])
                    {
                        int length = 3;
                        while (length < maximumLength &&
                               data[candidate + length] == data[position + length])
                        {
                            length++;
                        }

                        if (length > bestLength)
                        {
                            bestLength = length;
                            bestDistance = position - candidate;
                            if (length == maximumLength)
                                break;
                        }
                    }

                    candidate = previous[candidate];
                    examined++;
                }
            }

            if (bestLength >= 3)
            {
                WriteLengthDistance(bits, bestLength, bestDistance);

                int end = position + bestLength;
                for (int p = position; p < end; p++)
                    InsertHash(data, p, head, previous);

                position = end;
            }
            else
            {
                WriteFixedSymbol(bits, data[position]);
                InsertHash(data, position, head, previous);
                position++;
            }
        }

        WriteFixedSymbol(bits, 256); // End-of-block.
        bits.Finish();

        byte[] deflate = deflateOutput.ToArray();
        uint adler = CalculateAdler32(data);

        using var zlib = new MemoryStream(2 + deflate.Length + 4);
        zlib.WriteByte(0x28); // DEFLATE, 1 KiB window.
        zlib.WriteByte(0x15); // Valid FCHECK, no dictionary.
        zlib.Write(deflate, 0, deflate.Length);
        zlib.WriteByte((byte)(adler >> 24));
        zlib.WriteByte((byte)(adler >> 16));
        zlib.WriteByte((byte)(adler >> 8));
        zlib.WriteByte((byte)adler);
        return zlib.ToArray();
    }

    private static int HashAt(byte[] data, int position)
    {
        // A compact 16-bit rolling hash. Collisions are verified against all
        // three source bytes before a candidate is used.
        int hash = data[position];
        hash = ((hash * 251) + data[position + 1]) & 0xFFFF;
        hash = ((hash * 251) + data[position + 2]) & 0xFFFF;
        return hash;
    }

    private static void InsertHash(
        byte[] data,
        int position,
        int[] head,
        int[] previous)
    {
        if (position + 2 >= data.Length)
            return;

        int hash = HashAt(data, position);
        previous[position] = head[hash];
        head[hash] = position;
    }

    private static void WriteLengthDistance(
        BitWriter bits,
        int length,
        int distance)
    {
        int lengthCode = FindCode(length, LengthBases, LengthExtraBits);
        WriteFixedSymbol(bits, 257 + lengthCode);
        bits.WriteBits(
            (uint)(length - LengthBases[lengthCode]),
            LengthExtraBits[lengthCode]);

        int distanceCode = FindCode(distance, DistanceBases, DistanceExtraBits);
        bits.WriteBits(ReverseBits((uint)distanceCode, 5), 5);
        bits.WriteBits(
            (uint)(distance - DistanceBases[distanceCode]),
            DistanceExtraBits[distanceCode]);
    }

    private static int FindCode(int value, int[] bases, int[] extraBits)
    {
        for (int i = 0; i < bases.Length; i++)
        {
            int maximum = bases[i] + ((1 << extraBits[i]) - 1);
            if (value <= maximum)
                return i;
        }

        throw new InvalidOperationException($"No DEFLATE code for value {value}.");
    }

    private static void WriteFixedSymbol(BitWriter bits, int symbol)
    {
        uint code;
        int length;

        if (symbol <= 143)
        {
            code = (uint)(0x30 + symbol);
            length = 8;
        }
        else if (symbol <= 255)
        {
            code = (uint)(0x190 + symbol - 144);
            length = 9;
        }
        else if (symbol <= 279)
        {
            code = (uint)(symbol - 256);
            length = 7;
        }
        else if (symbol <= 287)
        {
            code = (uint)(0xC0 + symbol - 280);
            length = 8;
        }
        else
        {
            throw new ArgumentOutOfRangeException(nameof(symbol));
        }

        bits.WriteBits(ReverseBits(code, length), length);
    }

    private static uint ReverseBits(uint value, int count)
    {
        uint reversed = 0;
        for (int i = 0; i < count; i++)
        {
            reversed = (reversed << 1) | (value & 1);
            value >>= 1;
        }
        return reversed;
    }

    private static uint CalculateAdler32(byte[] data)
    {
        const uint ModAdler = 65521;
        uint a = 1;
        uint b = 0;

        foreach (byte value in data)
        {
            a = (a + value) % ModAdler;
            b = (b + a) % ModAdler;
        }

        return (b << 16) | a;
    }

    private sealed class BitWriter
    {
        private readonly Stream _output;
        private uint _buffer;
        private int _bitCount;

        public BitWriter(Stream output) => _output = output;

        public void WriteBits(uint value, int count)
        {
            if (count == 0)
                return;

            _buffer |= (value & ((1u << count) - 1u)) << _bitCount;
            _bitCount += count;

            while (_bitCount >= 8)
            {
                _output.WriteByte((byte)(_buffer & 0xFF));
                _buffer >>= 8;
                _bitCount -= 8;
            }
        }

        public void Finish()
        {
            if (_bitCount > 0)
            {
                _output.WriteByte((byte)(_buffer & 0xFF));
                _buffer = 0;
                _bitCount = 0;
            }
        }
    }
}
