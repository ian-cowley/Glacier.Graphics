namespace Glacier.Graphics.Codecs.Webp;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using Glacier.Graphics.Raster;

/// <summary>
/// Pure managed lossless WebP (VP8L) decoder supporting RIFF/WEBP containers,
/// Predictor, Cross-Color, Subtract-Green, and Color-Indexing transforms,
/// canonical prefix codes, LZ77 backward references, and color caches.
/// Zero external dependencies with zero-copy <see cref="ReadOnlyMemory{T}"/> input support.
/// </summary>
public static class WebpDecoder
{
    private const long MaxImagePixels = 128_000_000L;
    private const int MaxStreamBytes = 128 * 1024 * 1024;
    private const int MaxTransforms = 4;
    private const int MaxMetaHuffmanGroups = 4096;
    private const int NumLiteralCodes = 256;
    private const int NumLengthCodes = 24;
    private const int NumDistanceCodes = 40;
    private const int NumCodeLengthCodes = 19;

    public static LinearFramebuffer Decode(byte[] webpData)
    {
        ArgumentNullException.ThrowIfNull(webpData);
        return Decode(webpData.AsMemory());
    }

    public static LinearFramebuffer Decode(ReadOnlySpan<byte> webpData)
        => Decode(webpData.ToArray().AsMemory());

    public static LinearFramebuffer Decode(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (stream is MemoryStream ms && ms.TryGetBuffer(out ArraySegment<byte> seg))
        {
            long pos = ms.Position;
            if (pos < 0 || pos > seg.Count)
                throw new InvalidDataException("Invalid WebP stream position.");
            return Decode(new ReadOnlyMemory<byte>(seg.Array, seg.Offset + (int)pos, seg.Count - (int)pos));
        }

        byte[] chunk = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            using var copy = new MemoryStream();
            long total = 0;
            while (true)
            {
                int read = stream.Read(chunk, 0, chunk.Length);
                if (read == 0) break;
                total += read;
                if (total > MaxStreamBytes)
                    throw new InvalidDataException($"WebP stream exceeds maximum allowed size ({MaxStreamBytes} bytes).");
                copy.Write(chunk, 0, read);
            }
            if (copy.TryGetBuffer(out ArraySegment<byte> copiedSeg))
            {
                return Decode(new ReadOnlyMemory<byte>(copiedSeg.Array, copiedSeg.Offset, (int)copy.Length));
            }
            return Decode(copy.ToArray().AsMemory());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    public static LinearFramebuffer Decode(ReadOnlyMemory<byte> webpData)
    {
        ReadOnlySpan<byte> span = webpData.Span;
        if (span.Length < 12 ||
            span[0] != (byte)'R' || span[1] != (byte)'I' || span[2] != (byte)'F' || span[3] != (byte)'F' ||
            span[8] != (byte)'W' || span[9] != (byte)'E' || span[10] != (byte)'B' || span[11] != (byte)'P')
        {
            throw new FormatException("Invalid RIFF/WEBP container header.");
        }

        int offset = 12;
        int vp8lOffset = -1;
        int vp8lSize = 0;

        while (offset + 8 <= span.Length)
        {
            uint fourCc = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4));
            uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset + 4, 4));
            offset += 8;

            if ((long)offset + chunkSize > span.Length)
                throw new FormatException("Truncated WEBP RIFF chunk.");

            if (fourCc == 0x4C385056u) // "VP8L"
            {
                vp8lOffset = offset;
                vp8lSize = (int)chunkSize;
                break;
            }
            if (fourCc == 0x20385056u) // "VP8 " (lossy)
            {
                throw new NotSupportedException("Lossy VP8 WebP streams are not supported; only lossless VP8L is supported.");
            }

            offset += (int)chunkSize + ((int)chunkSize & 1);
        }

        if (vp8lOffset < 0 || vp8lSize < 5)
            throw new FormatException("WEBP container does not contain a valid VP8L chunk.");

        return DecodeVp8lPayload(webpData.Slice(vp8lOffset, vp8lSize));
    }

    private static LinearFramebuffer DecodeVp8lPayload(ReadOnlyMemory<byte> payload)
    {
        ReadOnlySpan<byte> span = payload.Span;
        if (span[0] != 0x2F)
            throw new FormatException("Invalid VP8L signature byte (expected 0x2F).");

        uint header = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(1, 4));
        int width = (int)(header & 0x3FFFu) + 1;
        int height = (int)((header >> 14) & 0x3FFFu) + 1;
        int version = (int)((header >> 29) & 0x7u);

        if (version != 0)
            throw new NotSupportedException($"Unsupported VP8L version {version}.");
        if ((long)width * height > MaxImagePixels)
            throw new InvalidDataException($"WebP dimensions {width}x{height} exceed maximum supported pixel count ({MaxImagePixels}).");

        var reader = new Vp8lBitReader(payload.Slice(5));

        var transforms = new List<Vp8lTransform>(4);
        int seenTransforms = 0;
        int currentWidth = width;

        while (reader.ReadBits(1) == 1)
        {
            if (transforms.Count >= MaxTransforms)
                throw new InvalidDataException($"VP8L stream exceeds maximum allowed transforms ({MaxTransforms}).");

            int transformType = reader.ReadBits(2);
            int bit = 1 << transformType;
            if ((seenTransforms & bit) != 0)
                throw new InvalidDataException($"VP8L stream contains duplicate transform type {transformType}.");
            seenTransforms |= bit;

            switch (transformType)
            {
                case 0: // Predictor
                {
                    int bits = reader.ReadBits(3) + 2;
                    int subW = Vp8lCodecHelpers.SubSampleSize(currentWidth, bits);
                    int subH = Vp8lCodecHelpers.SubSampleSize(height, bits);
                    uint[] data = DecodeImageStream(ref reader, subW, subH, isTopLevel: false);
                    transforms.Add(new Vp8lTransform(0, bits, subW, subH, currentWidth, data));
                    break;
                }
                case 1: // Cross-Color
                {
                    int bits = reader.ReadBits(3) + 2;
                    int subW = Vp8lCodecHelpers.SubSampleSize(currentWidth, bits);
                    int subH = Vp8lCodecHelpers.SubSampleSize(height, bits);
                    uint[] data = DecodeImageStream(ref reader, subW, subH, isTopLevel: false);
                    transforms.Add(new Vp8lTransform(1, bits, subW, subH, currentWidth, data));
                    break;
                }
                case 2: // Subtract Green
                {
                    transforms.Add(new Vp8lTransform(2, 0, 0, 0, currentWidth, null));
                    break;
                }
                case 3: // Color Indexing
                {
                    int colorTableSize = reader.ReadBits(8) + 1;
                    uint[] palette = DecodeImageStream(ref reader, colorTableSize, 1, isTopLevel: false);
                    for (int i = 1; i < colorTableSize; i++)
                    {
                        palette[i] = Vp8lCodecHelpers.AddArgbMod256(palette[i], palette[i - 1]);
                    }

                    int widthBits = colorTableSize <= 2 ? 3 : colorTableSize <= 4 ? 2 : colorTableSize <= 16 ? 1 : 0;
                    int origW = currentWidth;
                    currentWidth = Vp8lCodecHelpers.SubSampleSize(currentWidth, widthBits);
                    transforms.Add(new Vp8lTransform(3, widthBits, colorTableSize, 1, origW, palette));
                    break;
                }
            }
        }

        uint[] pixels = DecodeImageStream(ref reader, currentWidth, height, isTopLevel: true);

        // Apply inverse transforms in reverse order
        for (int t = transforms.Count - 1; t >= 0; t--)
        {
            var tr = transforms[t];
            switch (tr.Type)
            {
                case 0:
                    ApplyInversePredictor(pixels, tr.OrigWidth, height, tr.Bits, tr.SubWidth, tr.Data!);
                    break;
                case 1:
                    ApplyInverseCrossColor(pixels, tr.OrigWidth, height, tr.Bits, tr.SubWidth, tr.Data!);
                    break;
                case 2:
                    ApplyInverseSubtractGreen(pixels);
                    break;
                case 3:
                    pixels = ApplyInverseColorIndexing(pixels, currentWidth, tr.OrigWidth, height, tr.Bits, tr.Data!);
                    currentWidth = tr.OrigWidth;
                    break;
            }
        }

        var framebuffer = new LinearFramebuffer(width, height);
        for (int y = 0; y < height; y++)
        {
            Span<Rgba32> row = framebuffer.GetRowSpan(y);
            int rowBase = y * width;
            for (int x = 0; x < width; x++)
            {
                uint argb = pixels[rowBase + x];
                row[x] = new Rgba32(
                    (byte)(argb >> 16),
                    (byte)(argb >> 8),
                    (byte)argb,
                    (byte)(argb >> 24));
            }
        }

        return framebuffer;
    }

    private static uint[] DecodeImageStream(ref Vp8lBitReader reader, int width, int height, bool isTopLevel)
    {
        int colorCacheBits = 0;
        uint[]? colorCache = null;
        if (reader.ReadBits(1) == 1)
        {
            colorCacheBits = reader.ReadBits(4);
            if (colorCacheBits < 1 || colorCacheBits > 11)
                throw new InvalidDataException($"Invalid VP8L color cache bits: {colorCacheBits}.");
            colorCache = new uint[1 << colorCacheBits];
        }

        int huffmanBits = 0;
        int metaW = 1;
        uint[]? metaImage = null;
        int numGroups = 1;

        if (isTopLevel && reader.ReadBits(1) == 1)
        {
            huffmanBits = reader.ReadBits(3) + 2;
            metaW = Vp8lCodecHelpers.SubSampleSize(width, huffmanBits);
            int metaH = Vp8lCodecHelpers.SubSampleSize(height, huffmanBits);
            metaImage = DecodeImageStream(ref reader, metaW, metaH, isTopLevel: false);

            int maxGroup = 0;
            for (int i = 0; i < metaImage.Length; i++)
            {
                int g = (int)((metaImage[i] >> 8) & 0xFFFFu);
                if (g > maxGroup) maxGroup = g;
            }
            numGroups = maxGroup + 1;
            if (numGroups > MaxMetaHuffmanGroups)
                throw new InvalidDataException($"VP8L meta-Huffman group count {numGroups} exceeds limit ({MaxMetaHuffmanGroups}).");
        }

        int greenAlphabetSize = NumLiteralCodes + NumLengthCodes + (colorCache != null ? colorCache.Length : 0);
        var groups = new Vp8lHuffmanTree[numGroups][];
        for (int g = 0; g < numGroups; g++)
        {
            groups[g] = new Vp8lHuffmanTree[5];
            groups[g][0] = ReadPrefixCode(ref reader, greenAlphabetSize);
            groups[g][1] = ReadPrefixCode(ref reader, NumLiteralCodes);
            groups[g][2] = ReadPrefixCode(ref reader, NumLiteralCodes);
            groups[g][3] = ReadPrefixCode(ref reader, NumLiteralCodes);
            groups[g][4] = ReadPrefixCode(ref reader, NumDistanceCodes);
        }

        int totalPixels = checked(width * height);
        uint[] pixels = new uint[totalPixels];
        int pos = 0;
        int cacheShift = 32 - colorCacheBits;

        while (pos < totalPixels)
        {
            int groupIdx = 0;
            if (metaImage != null)
            {
                int x = pos % width;
                int y = pos / width;
                groupIdx = (int)((metaImage[(y >> huffmanBits) * metaW + (x >> huffmanBits)] >> 8) & 0xFFFFu);
            }

            var group = groups[groupIdx];
            int greenSym = group[0].Decode(ref reader);

            if (greenSym < NumLiteralCodes)
            {
                int red = group[1].Decode(ref reader);
                int blue = group[2].Decode(ref reader);
                int alpha = group[3].Decode(ref reader);
                uint argb = ((uint)alpha << 24) | ((uint)red << 16) | ((uint)greenSym << 8) | (uint)blue;
                pixels[pos++] = argb;

                if (colorCache != null)
                {
                    uint hash = (Vp8lCodecHelpers.ColorCacheHashMultiplier * argb) >> cacheShift;
                    colorCache[hash] = argb;
                }
            }
            else if (greenSym < NumLiteralCodes + NumLengthCodes)
            {
                int length = DecodeLz77Value(ref reader, greenSym - NumLiteralCodes);
                int distSym = group[4].Decode(ref reader);
                int distCode = DecodeLz77Value(ref reader, distSym);

                int dist;
                if (distCode < 1)
                {
                    throw new InvalidDataException($"VP8L invalid LZ77 distance code {distCode}.");
                }
                else if (distCode <= 120)
                {
                    var (dx, dy) = Vp8lCodecHelpers.DistanceMap[distCode - 1];
                    dist = dx + dy * width;
                    if (dist < 1) dist = 1;
                }
                else
                {
                    dist = distCode - 120;
                }

                if (dist > pos || pos + length > totalPixels)
                    throw new InvalidDataException("VP8L LZ77 back-reference out of image bounds.");

                for (int i = 0; i < length; i++)
                {
                    uint argb = pixels[pos - dist];
                    pixels[pos++] = argb;
                    if (colorCache != null)
                    {
                        uint hash = (Vp8lCodecHelpers.ColorCacheHashMultiplier * argb) >> cacheShift;
                        colorCache[hash] = argb;
                    }
                }
            }
            else
            {
                if (colorCache == null)
                    throw new InvalidDataException("VP8L color cache symbol encountered without active color cache.");
                int cacheIdx = greenSym - (NumLiteralCodes + NumLengthCodes);
                uint argb = colorCache[cacheIdx];
                pixels[pos++] = argb;
            }
        }

        return pixels;
    }

    private static int DecodeLz77Value(ref Vp8lBitReader reader, int prefixCode)
    {
        if (prefixCode < 4)
            return prefixCode + 1;

        int extraBits = (prefixCode - 2) >> 1;
        int offset = (2 + (prefixCode & 1)) << extraBits;
        return offset + reader.ReadBits(extraBits) + 1;
    }

    private static Vp8lHuffmanTree ReadPrefixCode(ref Vp8lBitReader reader, int alphabetSize)
    {
        int simple = reader.ReadBits(1);
        if (simple == 1)
        {
            int numSymbols = reader.ReadBits(1) + 1;
            int isFirst8Bits = reader.ReadBits(1);
            int sym0 = reader.ReadBits(isFirst8Bits == 1 ? 8 : 1);
            if (sym0 >= alphabetSize)
                throw new InvalidDataException("VP8L simple Huffman symbol exceeds alphabet size.");

            if (numSymbols == 1)
            {
                return Vp8lHuffmanTree.CreateSingle(sym0);
            }

            int sym1 = reader.ReadBits(8);
            if (sym1 >= alphabetSize)
                throw new InvalidDataException("VP8L simple Huffman symbol exceeds alphabet size.");

            return Vp8lHuffmanTree.CreateTwo(sym0, sym1);
        }

        int numCodeLengths = reader.ReadBits(4) + 4;
        Span<byte> clCodeLengths = stackalloc byte[NumCodeLengthCodes];
        for (int i = 0; i < numCodeLengths; i++)
        {
            clCodeLengths[Vp8lCodecHelpers.CodeLengthCodeOrder[i]] = (byte)reader.ReadBits(3);
        }

        var clTree = Vp8lHuffmanTree.Build(clCodeLengths);

        int maxSymbol = alphabetSize;
        if (reader.ReadBits(1) == 1)
        {
            int lengthNbits = 2 + 2 * reader.ReadBits(3);
            int decodedMax = 2 + reader.ReadBits(lengthNbits);
            if (decodedMax > alphabetSize)
                throw new InvalidDataException("VP8L max_symbol exceeds alphabet size.");
            maxSymbol = decodedMax;
        }

        byte[] codeLengths = new byte[alphabetSize];
        int sym = 0;
        byte prevCodeLen = 8;
        int remaining = maxSymbol;

        while (sym < alphabetSize && remaining > 0)
        {
            int codeLen = clTree.Decode(ref reader);
            remaining--;

            if (codeLen < 16)
            {
                codeLengths[sym++] = (byte)codeLen;
                if (codeLen != 0) prevCodeLen = (byte)codeLen;
            }
            else
            {
                byte repeatVal;
                int repeatCount;
                if (codeLen == 16)
                {
                    repeatVal = prevCodeLen;
                    repeatCount = reader.ReadBits(2) + 3;
                }
                else if (codeLen == 17)
                {
                    repeatVal = 0;
                    repeatCount = reader.ReadBits(3) + 3;
                }
                else
                {
                    repeatVal = 0;
                    repeatCount = reader.ReadBits(7) + 11;
                }

                if (sym + repeatCount > alphabetSize)
                    throw new InvalidDataException("VP8L code length repeat exceeds alphabet size.");

                for (int r = 0; r < repeatCount; r++)
                {
                    codeLengths[sym++] = repeatVal;
                }
            }
        }

        return Vp8lHuffmanTree.Build(codeLengths);
    }

    private static void ApplyInverseSubtractGreen(uint[] pixels)
    {
        for (int i = 0; i < pixels.Length; i++)
        {
            uint argb = pixels[i];
            uint g = (argb >> 8) & 0xFFu;
            uint r = ((argb >> 16) + g) & 0xFFu;
            uint b = (argb + g) & 0xFFu;
            pixels[i] = (argb & 0xFF00FF00u) | (r << 16) | b;
        }
    }

    private static void ApplyInverseCrossColor(uint[] pixels, int width, int height, int bits, int subW, uint[] colorData)
    {
        for (int y = 0; y < height; y++)
        {
            int rowBase = y * width;
            int trRow = (y >> bits) * subW;
            for (int x = 0; x < width; x++)
            {
                uint tr = colorData[trRow + (x >> bits)];
                sbyte greenToRed = (sbyte)(tr & 0xFFu);
                sbyte greenToBlue = (sbyte)((tr >> 8) & 0xFFu);
                sbyte redToBlue = (sbyte)((tr >> 16) & 0xFFu);

                uint argb = pixels[rowBase + x];
                sbyte g = (sbyte)((argb >> 8) & 0xFFu);
                int r = (int)((argb >> 16) & 0xFFu) + Vp8lCodecHelpers.ColorTransformDelta(greenToRed, g);
                r &= 0xFF;

                int b = (int)(argb & 0xFFu)
                      + Vp8lCodecHelpers.ColorTransformDelta(greenToBlue, g)
                      + Vp8lCodecHelpers.ColorTransformDelta(redToBlue, (sbyte)r);
                b &= 0xFF;

                pixels[rowBase + x] = (argb & 0xFF00FF00u) | ((uint)r << 16) | (uint)b;
            }
        }
    }

    private static void ApplyInversePredictor(uint[] pixels, int width, int height, int bits, int subW, uint[] predData)
    {
        if (width == 0 || height == 0) return;

        // Pixel (0, 0)
        pixels[0] = Vp8lCodecHelpers.AddArgbMod256(pixels[0], 0xFF000000u);

        // First row: left predictor
        for (int x = 1; x < width; x++)
        {
            pixels[x] = Vp8lCodecHelpers.AddArgbMod256(pixels[x], pixels[x - 1]);
        }

        for (int y = 1; y < height; y++)
        {
            int rowBase = y * width;
            int prevRowBase = (y - 1) * width;
            int trRow = (y >> bits) * subW;

            // x = 0: top predictor
            pixels[rowBase] = Vp8lCodecHelpers.AddArgbMod256(pixels[rowBase], pixels[prevRowBase]);

            for (int x = 1; x < width; x++)
            {
                int mode = (int)((predData[trRow + (x >> bits)] >> 8) & 0xFFu);
                uint left = pixels[rowBase + x - 1];
                uint top = pixels[prevRowBase + x];
                uint topLeft = pixels[prevRowBase + x - 1];
                uint topRight = pixels[prevRowBase + x + 1];

                uint pred = Vp8lCodecHelpers.PredictPixel(mode, left, top, topLeft, topRight);
                pixels[rowBase + x] = Vp8lCodecHelpers.AddArgbMod256(pixels[rowBase + x], pred);
            }
        }
    }

    private static uint[] ApplyInverseColorIndexing(
        uint[] packedPixels,
        int packedWidth,
        int origWidth,
        int height,
        int widthBits,
        uint[] palette)
    {
        uint[] output = new uint[checked(origWidth * height)];
        if (widthBits == 0)
        {
            for (int i = 0; i < output.Length; i++)
            {
                uint idx = (packedPixels[i] >> 8) & 0xFFu;
                output[i] = idx < (uint)palette.Length ? palette[idx] : 0u;
            }
            return output;
        }

        int bitsPerPixel = 8 >> widthBits;
        int pixelsPerPacked = 1 << widthBits;
        uint mask = (1u << bitsPerPixel) - 1u;

        for (int y = 0; y < height; y++)
        {
            int dstRow = y * origWidth;
            int srcRow = y * packedWidth;
            for (int x = 0; x < origWidth; x++)
            {
                uint packedGreen = (packedPixels[srcRow + (x >> widthBits)] >> 8) & 0xFFu;
                int shift = (x & (pixelsPerPacked - 1)) * bitsPerPixel;
                uint idx = (packedGreen >> shift) & mask;
                output[dstRow + x] = idx < (uint)palette.Length ? palette[idx] : 0u;
            }
        }

        return output;
    }

    private readonly record struct Vp8lTransform(
        int Type,
        int Bits,
        int SubWidth,
        int SubHeight,
        int OrigWidth,
        uint[]? Data);

    private struct Vp8lBitReader
    {
        private readonly ReadOnlyMemory<byte> _data;
        private int _byteOffset;
        private ulong _bitBuffer;
        private int _bitCount;

        public Vp8lBitReader(ReadOnlyMemory<byte> data)
        {
            _data = data;
            _byteOffset = 0;
            _bitBuffer = 0;
            _bitCount = 0;
        }

        public int ReadBits(int count)
        {
            if (count == 0) return 0;
            EnsureBits(count);
            int val = (int)(_bitBuffer & ((1UL << count) - 1UL));
            _bitBuffer >>= count;
            _bitCount -= count;
            return val;
        }

        public int PeekBits(int count)
        {
            EnsureBits(count);
            return (int)(_bitBuffer & ((1UL << count) - 1UL));
        }

        public void ConsumeBits(int count)
        {
            _bitBuffer >>= count;
            _bitCount -= count;
        }

        private void EnsureBits(int count)
        {
            ReadOnlySpan<byte> span = _data.Span;
            while (_bitCount < count)
            {
                byte b = _byteOffset < span.Length ? span[_byteOffset++] : (byte)0;
                _bitBuffer |= (ulong)b << _bitCount;
                _bitCount += 8;
            }
        }
    }

    private sealed class Vp8lHuffmanTree
    {
        private readonly bool _isSingle;
        private readonly int _singleSymbol;
        private readonly int[] _fastLookup; // (symbol << 4) | len, or -1
        private readonly int[] _maxCode;
        private readonly int[] _valOffset;
        private readonly int[] _symbols;

        private Vp8lHuffmanTree(int singleSymbol)
        {
            _isSingle = true;
            _singleSymbol = singleSymbol;
            _fastLookup = [];
            _maxCode = [];
            _valOffset = [];
            _symbols = [];
        }

        private Vp8lHuffmanTree(int[] fastLookup, int[] maxCode, int[] valOffset, int[] symbols)
        {
            _isSingle = false;
            _fastLookup = fastLookup;
            _maxCode = maxCode;
            _valOffset = valOffset;
            _symbols = symbols;
        }

        public static Vp8lHuffmanTree CreateSingle(int symbol) => new(symbol);

        public static Vp8lHuffmanTree CreateTwo(int sym0, int sym1)
        {
            Span<byte> lengths = stackalloc byte[Math.Max(sym0, sym1) + 1];
            lengths[sym0] = 1;
            lengths[sym1] = 1;
            return Build(lengths);
        }

        public static Vp8lHuffmanTree Build(ReadOnlySpan<byte> codeLengths)
        {
            int usedCount = 0;
            int singleSym = 0;
            Span<int> blCount = stackalloc int[16];

            for (int i = 0; i < codeLengths.Length; i++)
            {
                byte len = codeLengths[i];
                if (len > 15)
                    throw new InvalidDataException($"VP8L Huffman code length {len} exceeds 15 bits.");
                if (len > 0)
                {
                    blCount[len]++;
                    usedCount++;
                    singleSym = i;
                }
            }

            if (usedCount <= 1)
            {
                return CreateSingle(singleSym);
            }

            Span<int> offsets = stackalloc int[16];
            int total = 0;
            for (int len = 1; len <= 15; len++)
            {
                offsets[len] = total;
                total += blCount[len];
            }

            int[] sortedSymbols = new int[total];
            Span<int> writeOffsets = stackalloc int[16];
            offsets.CopyTo(writeOffsets);
            for (int i = 0; i < codeLengths.Length; i++)
            {
                byte len = codeLengths[i];
                if (len > 0)
                {
                    sortedSymbols[writeOffsets[len]++] = i;
                }
            }

            int[] fastLookup = new int[256];
            Array.Fill(fastLookup, -1);
            int[] maxCode = new int[16];
            int[] valOffset = new int[16];

            int code = 0;
            for (int len = 1; len <= 15; len++)
            {
                int count = blCount[len];
                if (count > 0)
                {
                    valOffset[len] = offsets[len] - code;
                    if (len <= 8)
                    {
                        int padCount = 1 << (8 - len);
                        for (int i = 0; i < count; i++)
                        {
                            int sym = sortedSymbols[offsets[len] + i];
                            uint rev = Vp8lCodecHelpers.ReverseBits((uint)(code + i), len);
                            int entry = (sym << 4) | len;
                            for (int p = 0; p < padCount; p++)
                            {
                                fastLookup[(p << len) | (int)rev] = entry;
                            }
                        }
                    }
                    code += count;
                    if (code > (1 << len))
                        throw new InvalidDataException("VP8L Huffman table is oversubscribed.");
                    maxCode[len] = code - 1;
                }
                else
                {
                    maxCode[len] = -1;
                }
                code <<= 1;
            }

            return new Vp8lHuffmanTree(fastLookup, maxCode, valOffset, sortedSymbols);
        }

        public int Decode(ref Vp8lBitReader reader)
        {
            if (_isSingle) return _singleSymbol;

            int peek = reader.PeekBits(8);
            int fast = _fastLookup[peek];
            if (fast >= 0)
            {
                int len = fast & 0xF;
                reader.ConsumeBits(len);
                return fast >> 4;
            }

            int code = 0;
            for (int len = 1; len <= 15; len++)
            {
                code = (code << 1) | reader.ReadBits(1);
                if (maxCodeCheck(len, code))
                {
                    return _symbols[code + _valOffset[len]];
                }
            }

            throw new InvalidDataException("Invalid VP8L Huffman code encountered.");
        }

        private bool maxCodeCheck(int len, int code) => _maxCode[len] >= 0 && code <= _maxCode[len];
    }
}
