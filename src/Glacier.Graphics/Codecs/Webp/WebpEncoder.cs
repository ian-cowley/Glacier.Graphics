namespace Glacier.Graphics.Codecs.Webp;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using Glacier.Graphics.Pdf;
using Glacier.Graphics.Raster;

/// <summary>
/// Configuration options for lossless <see cref="WebpEncoder"/>.
/// </summary>
public readonly record struct WebpEncodeOptions(
    bool UsePalette = true,
    bool UseSubtractGreen = true,
    bool UsePredictor = true,
    bool UseLz77 = true,
    bool UseColorCache = true,
    int ColorCacheBits = 6)
{
    public WebpEncodeOptions()
        : this(true, true, true, true, true, 6)
    {
    }

    public static readonly WebpEncodeOptions Default = new(true, true, true, true, true, 6);
    public static readonly WebpEncodeOptions Fast = new(
        UsePalette: true,
        UseSubtractGreen: true,
        UsePredictor: false,
        UseLz77: false,
        UseColorCache: false,
        ColorCacheBits: 0);
}

/// <summary>
/// Pure managed lossless WebP (VP8L) encoder writing compliant RIFF/WEBP containers
/// with Color-Indexing, Subtract-Green, Predictor, LZ77, Color-Cache, and canonical prefix codes.
/// Zero external dependencies.
/// </summary>
public static class WebpEncoder
{
    private const int NumLiteralCodes = 256;
    private const int NumLengthCodes = 24;
    private const int NumDistanceCodes = 40;
    private const int NumCodeLengthCodes = 19;

    public static byte[] EncodeLossless(LinearFramebuffer framebuffer, WebpEncodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(framebuffer);
        using var ms = new MemoryStream();
        EncodeLossless(framebuffer.AsReadOnlySpan2D(), ms, options);
        return ms.ToArray();
    }

    public static void EncodeLossless(LinearFramebuffer framebuffer, Stream output, WebpEncodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(framebuffer);
        ArgumentNullException.ThrowIfNull(output);
        EncodeLossless(framebuffer.AsReadOnlySpan2D(), output, options);
    }

    public static byte[] EncodeLossless(in ReadOnlySpan2D<Rgba32> image, WebpEncodeOptions? options = null)
    {
        using var ms = new MemoryStream();
        EncodeLossless(in image, ms, options);
        return ms.ToArray();
    }

    public static void EncodeLossless(in ReadOnlySpan2D<Rgba32> image, Stream output, WebpEncodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (image.Width <= 0 || image.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(image), "Image dimensions must be positive.");
        if (image.Width > 16384 || image.Height > 16384)
            throw new ArgumentOutOfRangeException(nameof(image), "VP8L dimensions cannot exceed 16384x16384.");

        WebpEncodeOptions opts = options ?? WebpEncodeOptions.Default;
        int width = image.Width;
        int height = image.Height;
        int totalPixels = checked(width * height);

        uint[] pixels = new uint[totalPixels];
        bool hasAlpha = false;
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<Rgba32> row = image.GetRowSpan(y);
            int rowBase = y * width;
            for (int x = 0; x < width; x++)
            {
                Rgba32 px = row[x];
                if (px.A != 255) hasAlpha = true;
                pixels[rowBase + x] = ((uint)px.A << 24) | ((uint)px.R << 16) | ((uint)px.G << 8) | px.B;
            }
        }

        using var payloadWriter = new PooledBufferWriter();
        payloadWriter.WriteByte(0x2F); // VP8L signature

        uint vp8lHeader = (uint)(width - 1)
                        | ((uint)(height - 1) << 14)
                        | (hasAlpha ? (1u << 28) : 0u);
        Span<byte> hdrBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(hdrBytes, vp8lHeader);
        payloadWriter.Write(hdrBytes);

        var bitWriter = new Vp8lBitWriter(payloadWriter);

        int activeWidth = width;
        bool encodedAsPalette = false;

        if (opts.UsePalette && TryBuildPalette(pixels, out uint[] palette, out Dictionary<uint, int> paletteMap))
        {
            encodedAsPalette = true;
            // Transform 3: Color Indexing
            bitWriter.WriteBits(1, 1);
            bitWriter.WriteBits(3, 2);
            bitWriter.WriteBits((uint)(palette.Length - 1), 8);

            uint[] deltaPalette = new uint[palette.Length];
            deltaPalette[0] = palette[0];
            for (int i = 1; i < palette.Length; i++)
            {
                deltaPalette[i] = Vp8lCodecHelpers.SubArgbMod256(palette[i], palette[i - 1]);
            }
            EncodeImageStream(ref bitWriter, deltaPalette, isTopLevel: false, useLz77: false, colorCacheBits: 0);

            int widthBits = palette.Length <= 2 ? 3 : palette.Length <= 4 ? 2 : palette.Length <= 16 ? 1 : 0;
            int packedWidth = Vp8lCodecHelpers.SubSampleSize(width, widthBits);
            int pixelsPerPacked = 1 << widthBits;
            int bitsPerIndex = 8 >> widthBits;

            uint[] packedPixels = new uint[packedWidth * height];
            for (int y = 0; y < height; y++)
            {
                int srcRow = y * width;
                int dstRow = y * packedWidth;
                for (int px = 0; px < packedWidth; px++)
                {
                    uint greenByte = 0;
                    for (int k = 0; k < pixelsPerPacked; k++)
                    {
                        int x = px * pixelsPerPacked + k;
                        if (x >= width) break;
                        int idx = paletteMap[pixels[srcRow + x]];
                        greenByte |= (uint)(idx << (k * bitsPerIndex));
                    }
                    packedPixels[dstRow + px] = 0xFF000000u | (greenByte << 8);
                }
            }

            pixels = packedPixels;
            activeWidth = packedWidth;
        }

        if (!encodedAsPalette)
        {
            if (opts.UseSubtractGreen)
            {
                // Transform 2: Subtract Green
                bitWriter.WriteBits(1, 1);
                bitWriter.WriteBits(2, 2);
                ApplyForwardSubtractGreen(pixels);
            }

            if (opts.UsePredictor && activeWidth >= 4 && height >= 4)
            {
                // Transform 0: Predictor (16x16 blocks, bits = 4)
                const int predBits = 4;
                int predW = Vp8lCodecHelpers.SubSampleSize(activeWidth, predBits);
                int predH = Vp8lCodecHelpers.SubSampleSize(height, predBits);
                uint[] predModes = ApplyForwardPredictor(pixels, activeWidth, height, predBits, predW, predH);

                bitWriter.WriteBits(1, 1);
                bitWriter.WriteBits(0, 2);
                bitWriter.WriteBits(predBits - 2, 3);
                EncodeImageStream(ref bitWriter, predModes, isTopLevel: false, useLz77: false, colorCacheBits: 0);
            }
        }

        // End of transform chain
        bitWriter.WriteBits(0, 1);

        int cacheBits = opts.UseLz77 && opts.UseColorCache ? Math.Clamp(opts.ColorCacheBits, 1, 11) : 0;
        EncodeImageStream(ref bitWriter, pixels, isTopLevel: true, opts.UseLz77, cacheBits);
        bitWriter.Flush();

        int vp8lSize = payloadWriter.WrittenCount;
        int paddedVp8lSize = vp8lSize + (vp8lSize & 1);
        uint riffSize = (uint)(4 + 8 + paddedVp8lSize);

        Span<byte> riffHeader = stackalloc byte[20];
        riffHeader[0] = (byte)'R'; riffHeader[1] = (byte)'I'; riffHeader[2] = (byte)'F'; riffHeader[3] = (byte)'F';
        BinaryPrimitives.WriteUInt32LittleEndian(riffHeader.Slice(4, 4), riffSize);
        riffHeader[8] = (byte)'W'; riffHeader[9] = (byte)'E'; riffHeader[10] = (byte)'B'; riffHeader[11] = (byte)'P';
        riffHeader[12] = (byte)'V'; riffHeader[13] = (byte)'P'; riffHeader[14] = (byte)'8'; riffHeader[15] = (byte)'L';
        BinaryPrimitives.WriteUInt32LittleEndian(riffHeader.Slice(16, 4), (uint)vp8lSize);
        output.Write(riffHeader);
        payloadWriter.CopyTo(output);
        if ((vp8lSize & 1) != 0)
        {
            output.WriteByte(0);
        }
    }

    private static bool TryBuildPalette(uint[] pixels, out uint[] palette, out Dictionary<uint, int> map)
    {
        map = new Dictionary<uint, int>(256);
        var list = new List<uint>(256);
        for (int i = 0; i < pixels.Length; i++)
        {
            uint p = pixels[i];
            if (!map.ContainsKey(p))
            {
                if (list.Count >= 256)
                {
                    palette = [];
                    return false;
                }
                map[p] = list.Count;
                list.Add(p);
            }
        }

        palette = list.ToArray();
        return true;
    }

    private static void ApplyForwardSubtractGreen(uint[] pixels)
    {
        for (int i = 0; i < pixels.Length; i++)
        {
            uint argb = pixels[i];
            uint g = (argb >> 8) & 0xFFu;
            uint r = ((argb >> 16) - g) & 0xFFu;
            uint b = (argb - g) & 0xFFu;
            pixels[i] = (argb & 0xFF00FF00u) | (r << 16) | b;
        }
    }

    private static uint[] ApplyForwardPredictor(uint[] pixels, int width, int height, int bits, int predW, int predH)
    {
        uint[] orig = (uint[])pixels.Clone();
        uint[] predImage = new uint[predW * predH];
        ReadOnlySpan<int> candidates = [1, 2, 7, 11, 12];
        int blockSize = 1 << bits;

        for (int by = 0; by < predH; by++)
        {
            int yStart = Math.Max(1, by * blockSize);
            int yEnd = Math.Min(height, (by + 1) * blockSize);
            for (int bx = 0; bx < predW; bx++)
            {
                int xStart = Math.Max(1, bx * blockSize);
                int xEnd = Math.Min(width, (bx + 1) * blockSize);

                int bestMode = 1;
                long bestScore = long.MaxValue;

                for (int c = 0; c < candidates.Length; c++)
                {
                    int mode = candidates[c];
                    long score = 0;
                    for (int y = yStart; y < yEnd; y++)
                    {
                        int rowBase = y * width;
                        int prevRow = (y - 1) * width;
                        for (int x = xStart; x < xEnd; x++)
                        {
                            uint pred = Vp8lCodecHelpers.PredictPixel(mode, orig[rowBase + x - 1], orig[prevRow + x], orig[prevRow + x - 1], orig[prevRow + x + 1]);
                            uint diff = Vp8lCodecHelpers.SubArgbMod256(orig[rowBase + x], pred);
                            score += SignedByteAbs(diff) + SignedByteAbs(diff >> 8) + SignedByteAbs(diff >> 16) + SignedByteAbs(diff >> 24);
                        }
                    }

                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestMode = mode;
                    }
                }

                predImage[by * predW + bx] = 0xFF000000u | ((uint)bestMode << 8);
            }
        }

        pixels[0] = Vp8lCodecHelpers.SubArgbMod256(orig[0], 0xFF000000u);
        for (int x = 1; x < width; x++)
        {
            pixels[x] = Vp8lCodecHelpers.SubArgbMod256(orig[x], orig[x - 1]);
        }

        for (int y = 1; y < height; y++)
        {
            int rowBase = y * width;
            int prevRow = (y - 1) * width;
            int trRow = (y >> bits) * predW;
            pixels[rowBase] = Vp8lCodecHelpers.SubArgbMod256(orig[rowBase], orig[prevRow]);

            for (int x = 1; x < width; x++)
            {
                int mode = (int)((predImage[trRow + (x >> bits)] >> 8) & 0xFFu);
                uint pred = Vp8lCodecHelpers.PredictPixel(mode, orig[rowBase + x - 1], orig[prevRow + x], orig[prevRow + x - 1], orig[prevRow + x + 1]);
                pixels[rowBase + x] = Vp8lCodecHelpers.SubArgbMod256(orig[rowBase + x], pred);
            }
        }

        return predImage;
    }

    private static int SignedByteAbs(uint v)
    {
        int s = (sbyte)(v & 0xFFu);
        return s < 0 ? -s : s;
    }

    private readonly record struct Lz77Token(byte Kind, uint Value, int Length, int DistCode);

    private static void EncodeImageStream(
        ref Vp8lBitWriter writer,
        uint[] pixels,
        bool isTopLevel,
        bool useLz77,
        int colorCacheBits)
    {
        if (colorCacheBits > 0)
        {
            writer.WriteBits(1, 1);
            writer.WriteBits((uint)colorCacheBits, 4);
        }
        else
        {
            writer.WriteBits(0, 1);
        }

        if (isTopLevel)
        {
            writer.WriteBits(0, 1); // No meta-prefix groups
        }

        int cacheSize = colorCacheBits > 0 ? (1 << colorCacheBits) : 0;
        int greenAlphabetSize = NumLiteralCodes + NumLengthCodes + cacheSize;

        int[] greenFreq = new int[greenAlphabetSize];
        int[] redFreq = new int[NumLiteralCodes];
        int[] blueFreq = new int[NumLiteralCodes];
        int[] alphaFreq = new int[NumLiteralCodes];
        int[] distFreq = new int[NumDistanceCodes];

        var tokens = new List<Lz77Token>(pixels.Length);
        TokenizePixels(pixels, useLz77, colorCacheBits, tokens, greenFreq, redFreq, blueFreq, alphaFreq, distFreq);

        byte[] greenLens = new byte[greenAlphabetSize];
        byte[] redLens = new byte[NumLiteralCodes];
        byte[] blueLens = new byte[NumLiteralCodes];
        byte[] alphaLens = new byte[NumLiteralCodes];
        byte[] distLens = new byte[NumDistanceCodes];

        uint[] greenCodes = new uint[greenAlphabetSize];
        uint[] redCodes = new uint[NumLiteralCodes];
        uint[] blueCodes = new uint[NumLiteralCodes];
        uint[] alphaCodes = new uint[NumLiteralCodes];
        uint[] distCodes = new uint[NumDistanceCodes];

        BuildAndWritePrefixCode(ref writer, greenFreq, greenLens, greenCodes);
        BuildAndWritePrefixCode(ref writer, redFreq, redLens, redCodes);
        BuildAndWritePrefixCode(ref writer, blueFreq, blueLens, blueCodes);
        BuildAndWritePrefixCode(ref writer, alphaFreq, alphaLens, alphaCodes);
        BuildAndWritePrefixCode(ref writer, distFreq, distLens, distCodes);

        for (int i = 0; i < tokens.Count; i++)
        {
            Lz77Token tok = tokens[i];
            if (tok.Kind == 0) // Literal
            {
                uint argb = tok.Value;
                int g = (int)((argb >> 8) & 0xFFu);
                int r = (int)((argb >> 16) & 0xFFu);
                int b = (int)(argb & 0xFFu);
                int a = (int)((argb >> 24) & 0xFFu);

                WriteSymbol(ref writer, g, greenCodes, greenLens);
                WriteSymbol(ref writer, r, redCodes, redLens);
                WriteSymbol(ref writer, b, blueCodes, blueLens);
                WriteSymbol(ref writer, a, alphaCodes, alphaLens);
            }
            else if (tok.Kind == 1) // LZ77 Match
            {
                int lenPrefix = Vp8lCodecHelpers.GetLz77PrefixCode(tok.Length, out int lenExtraBits, out int lenExtraVal);
                WriteSymbol(ref writer, NumLiteralCodes + lenPrefix, greenCodes, greenLens);
                if (lenExtraBits > 0)
                    writer.WriteBits((uint)lenExtraVal, lenExtraBits);

                int distPrefix = Vp8lCodecHelpers.GetLz77PrefixCode(tok.DistCode, out int distExtraBits, out int distExtraVal);
                WriteSymbol(ref writer, distPrefix, distCodes, distLens);
                if (distExtraBits > 0)
                    writer.WriteBits((uint)distExtraVal, distExtraBits);
            }
            else // Color Cache
            {
                int sym = NumLiteralCodes + NumLengthCodes + (int)tok.Value;
                WriteSymbol(ref writer, sym, greenCodes, greenLens);
            }
        }
    }

    private static void TokenizePixels(
        uint[] pixels,
        bool useLz77,
        int colorCacheBits,
        List<Lz77Token> tokens,
        int[] greenFreq,
        int[] redFreq,
        int[] blueFreq,
        int[] alphaFreq,
        int[] distFreq)
    {
        int n = pixels.Length;
        uint[]? colorCache = colorCacheBits > 0 ? new uint[1 << colorCacheBits] : null;
        bool[]? cacheValid = colorCacheBits > 0 ? new bool[1 << colorCacheBits] : null;
        int cacheShift = 32 - colorCacheBits;

        int[]? hashHead = null;
        int[]? hashPrev = null;
        const int HashBits = 15;
        const int HashSize = 1 << HashBits;
        const int HashMask = HashSize - 1;
        const int WindowSize = 32768;

        if (useLz77 && n >= 4)
        {
            hashHead = ArrayPool<int>.Shared.Rent(HashSize);
            hashPrev = ArrayPool<int>.Shared.Rent(n);
            Array.Fill(hashHead, -1, 0, HashSize);
            Array.Fill(hashPrev, -1, 0, n);
        }

        try
        {
            int pos = 0;
            while (pos < n)
            {
                int bestLen = 0;
                int bestDist = 0;

                if (hashHead != null && hashPrev != null && pos + 2 < n)
                {
                    int h = HashPair(pixels[pos], pixels[pos + 1]);
                    int cand = hashHead[h];
                    int steps = 0;
                    int maxLen = Math.Min(4096, n - pos);

                    while (cand >= 0 && pos - cand <= WindowSize && steps < 16)
                    {
                        if (pixels[cand] == pixels[pos] && pixels[cand + 1] == pixels[pos + 1])
                        {
                            int len = 2;
                            while (len < maxLen && pixels[cand + len] == pixels[pos + len])
                                len++;

                            if (len > bestLen)
                            {
                                bestLen = len;
                                bestDist = pos - cand;
                                if (len >= 64) break;
                            }
                        }
                        cand = hashPrev[cand];
                        steps++;
                    }
                }

                if (bestLen >= 3)
                {
                    int distCode = bestDist + 120;
                    tokens.Add(new Lz77Token(1, 0, bestLen, distCode));

                    int lenPrefix = Vp8lCodecHelpers.GetLz77PrefixCode(bestLen, out _, out _);
                    int distPrefix = Vp8lCodecHelpers.GetLz77PrefixCode(distCode, out _, out _);
                    greenFreq[NumLiteralCodes + lenPrefix]++;
                    distFreq[distPrefix]++;

                    for (int k = 0; k < bestLen; k++)
                    {
                        int p = pos + k;
                        if (hashHead != null && hashPrev != null && p + 1 < n)
                        {
                            int h = HashPair(pixels[p], pixels[p + 1]);
                            hashPrev[p] = hashHead[h];
                            hashHead[h] = p;
                        }
                        if (colorCache != null && cacheValid != null)
                        {
                            uint argb = pixels[p];
                            uint hash = (Vp8lCodecHelpers.ColorCacheHashMultiplier * argb) >> cacheShift;
                            colorCache[hash] = argb;
                            cacheValid[hash] = true;
                        }
                    }

                    pos += bestLen;
                    continue;
                }

                uint px = pixels[pos];
                if (hashHead != null && hashPrev != null && pos + 1 < n)
                {
                    int h = HashPair(px, pixels[pos + 1]);
                    hashPrev[pos] = hashHead[h];
                    hashHead[h] = pos;
                }

                if (colorCache != null && cacheValid != null)
                {
                    uint hash = (Vp8lCodecHelpers.ColorCacheHashMultiplier * px) >> cacheShift;
                    if (cacheValid[hash] && colorCache[hash] == px)
                    {
                        tokens.Add(new Lz77Token(2, hash, 0, 0));
                        greenFreq[NumLiteralCodes + NumLengthCodes + (int)hash]++;
                        pos++;
                        continue;
                    }
                    colorCache[hash] = px;
                    cacheValid[hash] = true;
                }

                tokens.Add(new Lz77Token(0, px, 0, 0));
                greenFreq[(int)((px >> 8) & 0xFFu)]++;
                redFreq[(int)((px >> 16) & 0xFFu)]++;
                blueFreq[(int)(px & 0xFFu)]++;
                alphaFreq[(int)((px >> 24) & 0xFFu)]++;
                pos++;
            }
        }
        finally
        {
            if (hashHead != null) ArrayPool<int>.Shared.Return(hashHead);
            if (hashPrev != null) ArrayPool<int>.Shared.Return(hashPrev);
        }

        static int HashPair(uint a, uint b)
            => (int)(((a * 0x9E3779B1u) ^ (b * 0x85EBCA77u)) >> (32 - HashBits)) & HashMask;
    }

    private static void BuildAndWritePrefixCode(
        ref Vp8lBitWriter writer,
        int[] freqs,
        byte[] codeLengths,
        uint[] reversedCodes)
    {
        int nonZero = 0;
        int sym0 = 0, sym1 = 0;
        for (int i = 0; i < freqs.Length; i++)
        {
            if (freqs[i] > 0)
            {
                if (nonZero == 0) sym0 = i;
                else if (nonZero == 1) sym1 = i;
                nonZero++;
            }
        }

        if (nonZero == 0)
        {
            writer.WriteBits(1, 1); // simple
            writer.WriteBits(0, 1); // 1 symbol
            writer.WriteBits(0, 1); // 1-bit symbol
            writer.WriteBits(0, 1); // sym 0
            Array.Clear(codeLengths);
            return;
        }

        if (nonZero == 1 && sym0 < 256)
        {
            writer.WriteBits(1, 1);
            writer.WriteBits(0, 1);
            if (sym0 <= 1)
            {
                writer.WriteBits(0, 1);
                writer.WriteBits((uint)sym0, 1);
            }
            else
            {
                writer.WriteBits(1, 1);
                writer.WriteBits((uint)sym0, 8);
            }
            Array.Clear(codeLengths);
            return;
        }

        if (nonZero == 2 && sym0 < 256 && sym1 < 256)
        {
            writer.WriteBits(1, 1);
            writer.WriteBits(1, 1);
            if (sym0 <= 1)
            {
                writer.WriteBits(0, 1);
                writer.WriteBits((uint)sym0, 1);
            }
            else
            {
                writer.WriteBits(1, 1);
                writer.WriteBits((uint)sym0, 8);
            }
            writer.WriteBits((uint)sym1, 8);
            Array.Clear(codeLengths);
            codeLengths[sym0] = 1;
            codeLengths[sym1] = 1;
            reversedCodes[sym0] = 0;
            reversedCodes[sym1] = 1;
            return;
        }

        Vp8lCodecHelpers.BuildLengthLimitedHuffmanLengths(freqs, codeLengths, maxBits: 15);
        // Handle degenerate 1-symbol >= 256 case by setting codeLength to 1 & adding dummy 0-symbol
        if (nonZero == 1)
        {
            codeLengths[0] = 1;
            codeLengths[sym0] = 1;
        }
        Vp8lCodecHelpers.BuildCanonicalReversedCodes(codeLengths, reversedCodes);

        // Normal code-length-code encoding
        writer.WriteBits(0, 1); // normal code

        int[] clFreq = new int[NumCodeLengthCodes];
        for (int i = 0; i < codeLengths.Length; i++)
        {
            clFreq[codeLengths[i]]++;
        }

        Span<byte> clLens = stackalloc byte[NumCodeLengthCodes];
        Span<uint> clCodes = stackalloc uint[NumCodeLengthCodes];
        Vp8lCodecHelpers.BuildLengthLimitedHuffmanLengths(clFreq, clLens, maxBits: 7);
        Vp8lCodecHelpers.BuildCanonicalReversedCodes(clLens, clCodes);

        int numCl = 4;
        for (int i = NumCodeLengthCodes - 1; i >= 4; i--)
        {
            if (clLens[Vp8lCodecHelpers.CodeLengthCodeOrder[i]] != 0)
            {
                numCl = i + 1;
                break;
            }
        }

        writer.WriteBits((uint)(numCl - 4), 4);
        for (int i = 0; i < numCl; i++)
        {
            writer.WriteBits(clLens[Vp8lCodecHelpers.CodeLengthCodeOrder[i]], 3);
        }

        writer.WriteBits(0, 1); // use_max_symbol = 0 (all alphabet symbols)

        bool singleCl = false;
        int usedCl = 0;
        for (int i = 0; i < NumCodeLengthCodes; i++)
            if (clLens[i] > 0) usedCl++;
        if (usedCl <= 1) singleCl = true;

        for (int i = 0; i < codeLengths.Length; i++)
        {
            int clSym = codeLengths[i];
            if (!singleCl)
            {
                writer.WriteBits(clCodes[clSym], clLens[clSym]);
            }
        }
    }

    private static void WriteSymbol(ref Vp8lBitWriter writer, int symbol, uint[] reversedCodes, byte[] codeLengths)
    {
        byte len = codeLengths[symbol];
        if (len > 0)
        {
            writer.WriteBits(reversedCodes[symbol], len);
        }
    }

    private struct Vp8lBitWriter
    {
        private readonly PooledBufferWriter _writer;
        private ulong _bitBuffer;
        private int _bitCount;

        public Vp8lBitWriter(PooledBufferWriter writer)
        {
            _writer = writer;
            _bitBuffer = 0;
            _bitCount = 0;
        }

        public void WriteBits(uint bits, int count)
        {
            if (count == 0) return;
            _bitBuffer |= (ulong)(bits & ((1u << count) - 1u)) << _bitCount;
            _bitCount += count;

            while (_bitCount >= 8)
            {
                _writer.WriteByte((byte)(_bitBuffer & 0xFFu));
                _bitBuffer >>= 8;
                _bitCount -= 8;
            }
        }

        public void Flush()
        {
            if (_bitCount > 0)
            {
                _writer.WriteByte((byte)(_bitBuffer & 0xFFu));
                _bitBuffer = 0;
                _bitCount = 0;
            }
        }
    }
}
