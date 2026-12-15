namespace Glacier.Graphics.Codecs.Webp;

using System;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;

internal static class Vp8lCodecHelpers
{
    public const uint ColorCacheHashMultiplier = 0x1E35A7BDu;

    public static readonly byte[] CodeLengthCodeOrder =
    [
        17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15
    ];

    // WebP VP8L 2D distance map (dx, dy) for distance codes 1..120
    public static readonly (sbyte Dx, sbyte Dy)[] DistanceMap =
    [
        (0, 1),  (1, 0),  (1, 1),  (-1, 1), (0, 2),  (2, 0),  (1, 2),  (-1, 2),
        (2, 1),  (-2, 1), (2, 2),  (-2, 2), (0, 3),  (3, 0),  (1, 3),  (-1, 3),
        (3, 1),  (-3, 1), (2, 3),  (-2, 3), (3, 2),  (-3, 2), (0, 4),  (4, 0),
        (1, 4),  (-1, 4), (4, 1),  (-4, 1), (3, 3),  (-3, 3), (2, 4),  (-2, 4),
        (4, 2),  (-4, 2), (0, 5),  (3, 4),  (-3, 4), (4, 3),  (-4, 3), (5, 0),
        (1, 5),  (-1, 5), (5, 1),  (-5, 1), (2, 5),  (-2, 5), (5, 2),  (-5, 2),
        (4, 4),  (-4, 4), (3, 5),  (-3, 5), (5, 3),  (-5, 3), (0, 6),  (6, 0),
        (1, 6),  (-1, 6), (6, 1),  (-6, 1), (2, 6),  (-2, 6), (6, 2),  (-6, 2),
        (4, 5),  (-4, 5), (5, 4),  (-5, 4), (3, 6),  (-3, 6), (6, 3),  (-6, 3),
        (0, 7),  (7, 0),  (1, 7),  (-1, 7), (5, 5),  (-5, 5), (7, 1),  (-7, 1),
        (4, 6),  (-4, 6), (6, 4),  (-6, 4), (2, 7),  (-2, 7), (7, 2),  (-7, 2),
        (3, 7),  (-3, 7), (7, 3),  (-7, 3), (5, 6),  (-5, 6), (6, 5),  (-6, 5),
        (8, 0),  (4, 7),  (-4, 7), (7, 4),  (-7, 4), (8, 1),  (8, 2),  (6, 6),
        (-6, 6), (8, 3),  (5, 7),  (-5, 7), (7, 5),  (-7, 5), (8, 4),  (6, 7),
        (-6, 7), (7, 6),  (-7, 6), (8, 5),  (7, 7),  (-7, 7), (8, 6),  (8, 7)
    ];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SubSampleSize(int size, int samplingBits)
        => (size + (1 << samplingBits) - 1) >> samplingBits;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint AddArgbMod256(uint a, uint b)
    {
        uint lo = (a & 0x00FF00FFu) + (b & 0x00FF00FFu);
        uint hi = ((a >> 8) & 0x00FF00FFu) + ((b >> 8) & 0x00FF00FFu);
        return (lo & 0x00FF00FFu) | ((hi & 0x00FF00FFu) << 8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint SubArgbMod256(uint a, uint b)
    {
        uint lo = (0x01000100u + (a & 0x00FF00FFu)) - (b & 0x00FF00FFu);
        uint hi = (0x01000100u + ((a >> 8) & 0x00FF00FFu)) - ((b >> 8) & 0x00FF00FFu);
        return (lo & 0x00FF00FFu) | ((hi & 0x00FF00FFu) << 8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Average2(uint a, uint b)
        => (((a ^ b) & 0xFEFEFEFEu) >> 1) + (a & b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint SelectPredictor(uint left, uint top, uint topLeft)
    {
        int pA = (int)((left >> 24) & 0xFF) + (int)((top >> 24) & 0xFF) - (int)((topLeft >> 24) & 0xFF);
        int pR = (int)((left >> 16) & 0xFF) + (int)((top >> 16) & 0xFF) - (int)((topLeft >> 16) & 0xFF);
        int pG = (int)((left >> 8) & 0xFF) + (int)((top >> 8) & 0xFF) - (int)((topLeft >> 8) & 0xFF);
        int pB = (int)(left & 0xFF) + (int)(top & 0xFF) - (int)(topLeft & 0xFF);

        int pa = Math.Abs(pA - (int)((left >> 24) & 0xFF))
               + Math.Abs(pR - (int)((left >> 16) & 0xFF))
               + Math.Abs(pG - (int)((left >> 8) & 0xFF))
               + Math.Abs(pB - (int)(left & 0xFF));

        int pb = Math.Abs(pA - (int)((top >> 24) & 0xFF))
               + Math.Abs(pR - (int)((top >> 16) & 0xFF))
               + Math.Abs(pG - (int)((top >> 8) & 0xFF))
               + Math.Abs(pB - (int)(top & 0xFF));

        return pa <= pb ? left : top;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ClampedAddSubtractFull(uint a, uint b, uint c)
    {
        byte ca = ClampByte((int)((a >> 24) & 0xFF) + (int)((b >> 24) & 0xFF) - (int)((c >> 24) & 0xFF));
        byte cr = ClampByte((int)((a >> 16) & 0xFF) + (int)((b >> 16) & 0xFF) - (int)((c >> 16) & 0xFF));
        byte cg = ClampByte((int)((a >> 8) & 0xFF) + (int)((b >> 8) & 0xFF) - (int)((c >> 8) & 0xFF));
        byte cb = ClampByte((int)(a & 0xFF) + (int)(b & 0xFF) - (int)(c & 0xFF));
        return ((uint)ca << 24) | ((uint)cr << 16) | ((uint)cg << 8) | cb;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ClampedAddSubtractHalf(uint avg, uint c)
    {
        byte ca = ClampAddSubHalf((int)((avg >> 24) & 0xFF), (int)((c >> 24) & 0xFF));
        byte cr = ClampAddSubHalf((int)((avg >> 16) & 0xFF), (int)((c >> 16) & 0xFF));
        byte cg = ClampAddSubHalf((int)((avg >> 8) & 0xFF), (int)((c >> 8) & 0xFF));
        byte cb = ClampAddSubHalf((int)(avg & 0xFF), (int)(c & 0xFF));
        return ((uint)ca << 24) | ((uint)cr << 16) | ((uint)cg << 8) | cb;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ClampAddSubHalf(int a, int b)
    {
        int v = a + ((a - b) / 2);
        return ClampByte(v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ClampByte(int v) => (byte)(v < 0 ? 0 : (v > 255 ? 255 : v));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint PredictPixel(int mode, uint left, uint top, uint topLeft, uint topRight)
    {
        return mode switch
        {
            0 => 0xFF000000u,
            1 => left,
            2 => top,
            3 => topRight,
            4 => topLeft,
            5 => Average2(Average2(left, topRight), top),
            6 => Average2(left, topLeft),
            7 => Average2(left, top),
            8 => Average2(topLeft, top),
            9 => Average2(top, topRight),
            10 => Average2(Average2(left, topLeft), Average2(top, topRight)),
            11 => SelectPredictor(left, top, topLeft),
            12 => ClampedAddSubtractFull(left, top, topLeft),
            13 => ClampedAddSubtractHalf(Average2(left, top), topLeft),
            _ => throw new InvalidDataException($"Invalid VP8L predictor mode {mode}.")
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ColorTransformDelta(sbyte t, sbyte c) => (t * c) >> 5;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ReverseBits(uint code, int length)
    {
        uint rev = 0;
        for (int i = 0; i < length; i++)
        {
            rev = (rev << 1) | (code & 1u);
            code >>= 1;
        }
        return rev;
    }

    /// <summary>
    /// Computes canonical prefix codes and bit lengths (max 15 bits) from symbol frequencies
    /// using package-merge / bounded-depth Huffman length limiting.
    /// </summary>
    public static void BuildLengthLimitedHuffmanLengths(ReadOnlySpan<int> freqs, Span<byte> codeLengths, int maxBits = 15)
    {
        codeLengths.Clear();
        int n = freqs.Length;

        int nonZeroCount = 0;
        int singleSym = -1;
        for (int i = 0; i < n; i++)
        {
            if (freqs[i] > 0)
            {
                nonZeroCount++;
                singleSym = i;
            }
        }

        if (nonZeroCount == 0)
        {
            return;
        }

        if (nonZeroCount == 1)
        {
            codeLengths[singleSym] = 1;
            return;
        }

        if (nonZeroCount == 2)
        {
            for (int i = 0; i < n; i++)
            {
                if (freqs[i] > 0) codeLengths[i] = 1;
            }
            return;
        }

        // Build Huffman tree using two sorted queues or priority heap
        int[] symbols = new int[nonZeroCount];
        long[] weights = new long[nonZeroCount * 2];
        int[] left = new int[nonZeroCount * 2];
        int[] right = new int[nonZeroCount * 2];
        int[] parent = new int[nonZeroCount * 2];
        Array.Fill(parent, -1);

        int idx = 0;
        var pq = new System.Collections.Generic.PriorityQueue<int, long>(nonZeroCount);
        for (int i = 0; i < n; i++)
        {
            if (freqs[i] > 0)
            {
                symbols[idx] = i;
                weights[idx] = freqs[i];
                left[idx] = -1;
                right[idx] = -1;
                pq.Enqueue(idx, freqs[i]);
                idx++;
            }
        }

        int nextNode = nonZeroCount;
        while (pq.Count > 1)
        {
            int a = pq.Dequeue();
            int b = pq.Dequeue();
            long w = weights[a] + weights[b];
            int node = nextNode++;
            weights[node] = w;
            left[node] = a;
            right[node] = b;
            parent[a] = node;
            parent[b] = node;
            pq.Enqueue(node, w);
        }

        int[] rawDepths = new int[nonZeroCount];
        int maxDepth = 0;
        for (int i = 0; i < nonZeroCount; i++)
        {
            int d = 0;
            int cur = i;
            while (parent[cur] >= 0)
            {
                d++;
                cur = parent[cur];
            }
            rawDepths[i] = d;
            if (d > maxDepth) maxDepth = d;
        }

        if (maxDepth <= maxBits)
        {
            for (int i = 0; i < nonZeroCount; i++)
            {
                codeLengths[symbols[i]] = (byte)rawDepths[i];
            }
            return;
        }

        // Clamp depths > maxBits using Kraft-inequality rebalancing
        int[] counts = new int[maxBits + 1];
        for (int i = 0; i < nonZeroCount; i++)
        {
            int d = Math.Min(rawDepths[i], maxBits);
            counts[d]++;
        }

        // Compute current Kraft sum in units of 2^maxBits
        long kraftTarget = 1L << maxBits;
        long kraft = 0;
        for (int d = 1; d <= maxBits; d++)
        {
            kraft += (long)counts[d] << (maxBits - d);
        }

        while (kraft > kraftTarget)
        {
            int d = maxBits - 1;
            while (d >= 1 && counts[d] == 0) d--;
            if (d < 1) break;
            counts[d]--;
            counts[d + 1]++;
            kraft -= 1L << (maxBits - (d + 1));
        }

        // Fill any remaining Kraft budget so the prefix tree is tight
        for (int d = maxBits; d >= 2; d--)
        {
            long gain = 1L << (maxBits - d);
            while (counts[d] > 0 && kraft + gain <= kraftTarget)
            {
                counts[d]--;
                counts[d - 1]++;
                kraft += gain;
            }
        }

        // Assign shortest lengths to highest-frequency symbols without capturing Span in lambda
        int[] symWeights = new int[nonZeroCount];
        for (int i = 0; i < nonZeroCount; i++) symWeights[i] = freqs[symbols[i]];
        Array.Sort(symWeights, symbols);
        Array.Reverse(symbols);
        int symPos = 0;
        for (int d = 1; d <= maxBits; d++)
        {
            for (int c = 0; c < counts[d] && symPos < nonZeroCount; c++)
            {
                codeLengths[symbols[symPos++]] = (byte)d;
            }
        }
    }

    public static void BuildCanonicalReversedCodes(
        ReadOnlySpan<byte> codeLengths,
        Span<uint> reversedCodes)
    {
        reversedCodes.Clear();
        Span<int> blCount = stackalloc int[16];
        for (int i = 0; i < codeLengths.Length; i++)
        {
            byte len = codeLengths[i];
            if (len > 0) blCount[len]++;
        }

        Span<uint> nextCode = stackalloc uint[16];
        uint code = 0;
        for (int bits = 1; bits <= 15; bits++)
        {
            code = (code + (uint)blCount[bits - 1]) << 1;
            nextCode[bits] = code;
        }

        for (int i = 0; i < codeLengths.Length; i++)
        {
            byte len = codeLengths[i];
            if (len > 0)
            {
                uint c = nextCode[len]++;
                reversedCodes[i] = ReverseBits(c, len);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetLz77PrefixCode(int val, out int extraBitsCount, out int extraBitsValue)
    {
        if (val <= 4)
        {
            extraBitsCount = 0;
            extraBitsValue = 0;
            return val - 1;
        }

        int v = val - 1;
        int highestBit = 31 - BitOperations.LeadingZeroCount((uint)v);
        extraBitsCount = highestBit - 1;
        int secondBit = (v >> extraBitsCount) & 1;
        extraBitsValue = v & ((1 << extraBitsCount) - 1);
        return (highestBit * 2) + secondBit;
    }
}
