namespace Glacier.Graphics.Codecs.Jpeg;

using System;
using System.Buffers.Binary;
using System.IO;
using Glacier.Graphics.Pdf;
using Glacier.Graphics.Raster;

/// <summary>
/// Chroma subsampling modes supported by <see cref="JpegEncoder"/>.
/// </summary>
public enum JpegSubsampling : byte
{
    YCbCr444 = 0,
    YCbCr422 = 1,
    YCbCr420 = 2
}

/// <summary>
/// Configuration options for <see cref="JpegEncoder"/>.
/// </summary>
public readonly record struct JpegEncodeOptions(
    int Quality = 85,
    JpegSubsampling Subsampling = JpegSubsampling.YCbCr420)
{
    public JpegEncodeOptions()
        : this(85, JpegSubsampling.YCbCr420)
    {
    }

    public static readonly JpegEncodeOptions Default = new(85, JpegSubsampling.YCbCr420);
}

/// <summary>
/// Baseline DCT JPEG encoder (ITU-T T.81 / JFIF) using SIMD RGB-to-YCbCr conversion,
/// AAN 8x8 forward DCT (<see cref="JpegAanFdct"/>), Annex K quantization &amp; Huffman coding,
/// and 4:4:4 / 4:2:2 / 4:2:0 chroma subsampling. Zero external dependencies.
/// </summary>
public static class JpegEncoder
{
    private static readonly byte[] ZigZag =
    [
         0,  1,  8, 16,  9,  2,  3, 10,
        17, 24, 32, 25, 18, 11,  4,  5,
        12, 19, 26, 33, 40, 48, 41, 34,
        27, 20, 13,  6,  7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36,
        29, 22, 15, 23, 30, 37, 44, 51,
        58, 59, 52, 45, 38, 31, 39, 46,
        53, 60, 61, 54, 47, 55, 62, 63
    ];

    // ITU-T T.81 Table K.1 (Luminance Quantization)
    private static readonly byte[] StdLuminanceQuant =
    [
        16, 11, 10, 16, 24,  40,  51,  61,
        12, 12, 14, 19, 26,  58,  60,  55,
        14, 13, 16, 24, 40,  57,  69,  56,
        14, 17, 22, 29, 51,  87,  80,  62,
        18, 22, 37, 56, 68, 109, 103,  77,
        24, 35, 55, 64, 81, 104, 113,  92,
        49, 64, 78, 87, 103, 121, 120, 101,
        72, 92, 95, 98, 112, 100, 103,  99
    ];

    // ITU-T T.81 Table K.2 (Chrominance Quantization)
    private static readonly byte[] StdChrominanceQuant =
    [
        17, 18, 24, 47, 99, 99, 99, 99,
        18, 21, 26, 66, 99, 99, 99, 99,
        24, 26, 56, 99, 99, 99, 99, 99,
        47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99
    ];

    // ITU-T T.81 Table K.3 (Luminance DC)
    private static readonly byte[] DcLumBits = [0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0];
    private static readonly byte[] DcLumVals = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];

    // ITU-T T.81 Table K.4 (Chrominance DC)
    private static readonly byte[] DcChromBits = [0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0];
    private static readonly byte[] DcChromVals = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];

    // ITU-T T.81 Table K.5 (Luminance AC)
    private static readonly byte[] AcLumBits = [0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7D];
    private static readonly byte[] AcLumVals =
    [
        0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07,
        0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xA1, 0x08, 0x23, 0x42, 0xB1, 0xC1, 0x15, 0x52, 0xD1, 0xF0,
        0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0A, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x25, 0x26, 0x27, 0x28,
        0x29, 0x2A, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49,
        0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69,
        0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
        0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7,
        0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3, 0xC4, 0xC5,
        0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xE1, 0xE2,
        0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF1, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8,
        0xF9, 0xFA
    ];

    // ITU-T T.81 Table K.6 (Chrominance AC)
    private static readonly byte[] AcChromBits = [0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 0x77];
    private static readonly byte[] AcChromVals =
    [
        0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71,
        0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91, 0xA1, 0xB1, 0xC1, 0x09, 0x23, 0x33, 0x52, 0xF0,
        0x15, 0x62, 0x72, 0xD1, 0x0A, 0x16, 0x24, 0x34, 0xE1, 0x25, 0xF1, 0x17, 0x18, 0x19, 0x1A, 0x26,
        0x27, 0x28, 0x29, 0x2A, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48,
        0x49, 0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68,
        0x69, 0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
        0x88, 0x89, 0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5,
        0xA6, 0xA7, 0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3,
        0xC4, 0xC5, 0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA,
        0xE2, 0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8,
        0xF9, 0xFA
    ];

    private static readonly (ushort Code, byte Length)[] DcLumTable = BuildEncodeTable(DcLumBits, DcLumVals, 12);
    private static readonly (ushort Code, byte Length)[] DcChromTable = BuildEncodeTable(DcChromBits, DcChromVals, 12);
    private static readonly (ushort Code, byte Length)[] AcLumTable = BuildEncodeTable(AcLumBits, AcLumVals, 256);
    private static readonly (ushort Code, byte Length)[] AcChromTable = BuildEncodeTable(AcChromBits, AcChromVals, 256);

    public static byte[] Encode(
        LinearFramebuffer framebuffer,
        int quality = 85,
        JpegSubsampling subsampling = JpegSubsampling.YCbCr420)
    {
        ArgumentNullException.ThrowIfNull(framebuffer);
        using var ms = new MemoryStream();
        Encode(framebuffer.AsReadOnlySpan2D(), ms, quality, subsampling);
        return ms.ToArray();
    }

    public static void Encode(
        LinearFramebuffer framebuffer,
        Stream output,
        int quality = 85,
        JpegSubsampling subsampling = JpegSubsampling.YCbCr420)
    {
        ArgumentNullException.ThrowIfNull(framebuffer);
        ArgumentNullException.ThrowIfNull(output);
        Encode(framebuffer.AsReadOnlySpan2D(), output, quality, subsampling);
    }

    public static byte[] Encode(LinearFramebuffer framebuffer, JpegEncodeOptions options)
        => Encode(framebuffer, options.Quality, options.Subsampling);

    public static void Encode(LinearFramebuffer framebuffer, Stream output, JpegEncodeOptions options)
        => Encode(framebuffer, output, options.Quality, options.Subsampling);

    public static byte[] Encode(
        in ReadOnlySpan2D<Rgba32> image,
        int quality = 85,
        JpegSubsampling subsampling = JpegSubsampling.YCbCr420)
    {
        using var ms = new MemoryStream();
        Encode(in image, ms, quality, subsampling);
        return ms.ToArray();
    }

    public static void Encode(
        in ReadOnlySpan2D<Rgba32> image,
        Stream output,
        int quality = 85,
        JpegSubsampling subsampling = JpegSubsampling.YCbCr420)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (image.Width <= 0 || image.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(image), "Image dimensions must be positive.");
        if (image.Width > 65535 || image.Height > 65535)
            throw new ArgumentOutOfRangeException(nameof(image), "JPEG baseline dimensions cannot exceed 65535.");

        int q = Math.Clamp(quality, 1, 100);
        int scaleFactor = q < 50 ? 5000 / q : 200 - q * 2;

        Span<byte> lumQuantBytes = stackalloc byte[64];
        Span<byte> chromQuantBytes = stackalloc byte[64];
        Span<float> lumInvQuant = stackalloc float[64];
        Span<float> chromInvQuant = stackalloc float[64];

        for (int i = 0; i < 64; i++)
        {
            int lq = Math.Clamp((StdLuminanceQuant[i] * scaleFactor + 50) / 100, 1, 255);
            int cq = Math.Clamp((StdChrominanceQuant[i] * scaleFactor + 50) / 100, 1, 255);
            lumQuantBytes[i] = (byte)lq;
            chromQuantBytes[i] = (byte)cq;
            lumInvQuant[i] = 1.0f / lq;
            chromInvQuant[i] = 1.0f / cq;
        }

        using var writer = new PooledBufferWriter();

        // SOI + JFIF APP0
        writer.Write([0xFF, 0xD8]);
        WriteApp0Jfif(writer);

        // DQT
        WriteDqt(writer, 0, lumQuantBytes);
        WriteDqt(writer, 1, chromQuantBytes);

        // SOF0
        int hFactorY = subsampling == JpegSubsampling.YCbCr444 ? 1 : 2;
        int vFactorY = subsampling == JpegSubsampling.YCbCr420 ? 2 : 1;
        WriteSof0(writer, (ushort)image.Width, (ushort)image.Height, (byte)hFactorY, (byte)vFactorY);

        // DHT
        WriteDht(writer, 0x00, DcLumBits, DcLumVals);
        WriteDht(writer, 0x01, DcChromBits, DcChromVals);
        WriteDht(writer, 0x10, AcLumBits, AcLumVals);
        WriteDht(writer, 0x11, AcChromBits, AcChromVals);

        // SOS
        WriteSos(writer);

        // Entropy stream
        var bitWriter = new JpegBitWriter(writer);
        EncodeScan(in image, ref bitWriter, hFactorY, vFactorY, lumInvQuant, chromInvQuant);
        bitWriter.Flush();

        // EOI
        writer.Write([0xFF, 0xD9]);
        writer.CopyTo(output);
    }

    private static void EncodeScan(
        in ReadOnlySpan2D<Rgba32> image,
        ref JpegBitWriter bitWriter,
        int hFactorY,
        int vFactorY,
        ReadOnlySpan<float> lumInvQuant,
        ReadOnlySpan<float> chromInvQuant)
    {
        int width = image.Width;
        int height = image.Height;
        int mcuW = hFactorY * 8;
        int mcuH = vFactorY * 8;
        int mcusX = (width + mcuW - 1) / mcuW;
        int mcusY = (height + mcuH - 1) / mcuH;

        int prevDcY = 0, prevDcCb = 0, prevDcCr = 0;

        Span<Rgba32> rgbaBlock = stackalloc Rgba32[64];
        Span<float> yAll = stackalloc float[hFactorY * vFactorY * 64];
        Span<float> cbAll = stackalloc float[hFactorY * vFactorY * 64];
        Span<float> crAll = stackalloc float[hFactorY * vFactorY * 64];
        Span<float> cbSub = stackalloc float[64];
        Span<float> crSub = stackalloc float[64];
        Span<int> quantCoeffs = stackalloc int[64];

        for (int my = 0; my < mcusY; my++)
        {
            int startY = my * mcuH;
            for (int mx = 0; mx < mcusX; mx++)
            {
                int startX = mx * mcuW;

                // Convert each 8x8 sub-block in MCU to centered Y, Cb, Cr
                for (int vy = 0; vy < vFactorY; vy++)
                {
                    for (int hx = 0; hx < hFactorY; hx++)
                    {
                        int bx0 = startX + hx * 8;
                        int by0 = startY + vy * 8;
                        ExtractRgbaBlock(in image, bx0, by0, width, height, rgbaBlock);

                        int blockOffset = (vy * hFactorY + hx) * 64;
                        JpegColorTransform.RgbToYCbCrBlockCentered(
                            rgbaBlock,
                            yAll.Slice(blockOffset, 64),
                            cbAll.Slice(blockOffset, 64),
                            crAll.Slice(blockOffset, 64));
                    }
                }

                // Encode Y blocks
                for (int b = 0; b < hFactorY * vFactorY; b++)
                {
                    Span<float> yBlock = yAll.Slice(b * 64, 64);
                    JpegAanFdct.Transform8x8(yBlock);
                    QuantizeAndZigZag(yBlock, lumInvQuant, quantCoeffs);
                    prevDcY = EncodeBlock(ref bitWriter, quantCoeffs, prevDcY, DcLumTable, AcLumTable);
                }

                // Downsample and encode Cb & Cr
                if (hFactorY == 1 && vFactorY == 1)
                {
                    JpegAanFdct.Transform8x8(cbAll.Slice(0, 64));
                    QuantizeAndZigZag(cbAll.Slice(0, 64), chromInvQuant, quantCoeffs);
                    prevDcCb = EncodeBlock(ref bitWriter, quantCoeffs, prevDcCb, DcChromTable, AcChromTable);

                    JpegAanFdct.Transform8x8(crAll.Slice(0, 64));
                    QuantizeAndZigZag(crAll.Slice(0, 64), chromInvQuant, quantCoeffs);
                    prevDcCr = EncodeBlock(ref bitWriter, quantCoeffs, prevDcCr, DcChromTable, AcChromTable);
                }
                else
                {
                    DownsampleChroma(cbAll, cbSub, hFactorY, vFactorY);
                    DownsampleChroma(crAll, crSub, hFactorY, vFactorY);

                    JpegAanFdct.Transform8x8(cbSub);
                    QuantizeAndZigZag(cbSub, chromInvQuant, quantCoeffs);
                    prevDcCb = EncodeBlock(ref bitWriter, quantCoeffs, prevDcCb, DcChromTable, AcChromTable);

                    JpegAanFdct.Transform8x8(crSub);
                    QuantizeAndZigZag(crSub, chromInvQuant, quantCoeffs);
                    prevDcCr = EncodeBlock(ref bitWriter, quantCoeffs, prevDcCr, DcChromTable, AcChromTable);
                }
            }
        }
    }

    private static void ExtractRgbaBlock(
        in ReadOnlySpan2D<Rgba32> image,
        int startX,
        int startY,
        int width,
        int height,
        Span<Rgba32> dst)
    {
        for (int by = 0; by < 8; by++)
        {
            int sy = Math.Min(startY + by, height - 1);
            var row = image.GetRowSpan(sy);
            int dstRow = by * 8;
            if (startX + 8 <= width)
            {
                row.Slice(startX, 8).CopyTo(dst.Slice(dstRow, 8));
            }
            else
            {
                for (int bx = 0; bx < 8; bx++)
                {
                    int sx = Math.Min(startX + bx, width - 1);
                    dst[dstRow + bx] = row[sx];
                }
            }
        }
    }

    private static void DownsampleChroma(
        ReadOnlySpan<float> srcBlocks,
        Span<float> dst,
        int hFactor,
        int vFactor)
    {
        if (hFactor == 2 && vFactor == 1)
        {
            for (int y = 0; y < 8; y++)
            {
                for (int x = 0; x < 8; x++)
                {
                    int sx = x * 2;
                    int blk = sx >> 3;
                    int lx = sx & 7;
                    float s0 = srcBlocks[blk * 64 + y * 8 + lx];
                    float s1 = srcBlocks[blk * 64 + y * 8 + lx + 1];
                    dst[y * 8 + x] = (s0 + s1) * 0.5f;
                }
            }
        }
        else // 4:2:0 (2x2)
        {
            for (int y = 0; y < 8; y++)
            {
                int sy = y * 2;
                int blkRow = sy >> 3;
                int ly = sy & 7;
                for (int x = 0; x < 8; x++)
                {
                    int sx = x * 2;
                    int blkCol = sx >> 3;
                    int lx = sx & 7;
                    int blkOffset = (blkRow * 2 + blkCol) * 64;
                    float sum = srcBlocks[blkOffset + ly * 8 + lx]
                              + srcBlocks[blkOffset + ly * 8 + lx + 1]
                              + srcBlocks[blkOffset + (ly + 1) * 8 + lx]
                              + srcBlocks[blkOffset + (ly + 1) * 8 + lx + 1];
                    dst[y * 8 + x] = sum * 0.25f;
                }
            }
        }
    }

    private static void QuantizeAndZigZag(
        ReadOnlySpan<float> dctBlock,
        ReadOnlySpan<float> invQuant,
        Span<int> zigZagOut)
    {
        for (int k = 0; k < 64; k++)
        {
            int idx = ZigZag[k];
            zigZagOut[k] = (int)MathF.Round(dctBlock[idx] * invQuant[idx]);
        }
    }

    private static int EncodeBlock(
        ref JpegBitWriter writer,
        ReadOnlySpan<int> zz,
        int prevDc,
        (ushort Code, byte Length)[] dcTable,
        (ushort Code, byte Length)[] acTable)
    {
        // DC
        int dc = zz[0];
        int diff = dc - prevDc;
        int cat = BitCategory(diff);
        var dcEntry = dcTable[cat];
        writer.WriteBits(dcEntry.Code, dcEntry.Length);
        if (cat > 0)
        {
            int bits = diff < 0 ? diff + ((1 << cat) - 1) : diff;
            writer.WriteBits((uint)bits, cat);
        }

        // AC
        int lastNonZero = 63;
        while (lastNonZero > 0 && zz[lastNonZero] == 0)
            lastNonZero--;

        if (lastNonZero == 0)
        {
            var eob = acTable[0x00];
            writer.WriteBits(eob.Code, eob.Length);
            return dc;
        }

        int zeroRun = 0;
        for (int k = 1; k <= lastNonZero; k++)
        {
            int val = zz[k];
            if (val == 0)
            {
                zeroRun++;
                if (zeroRun == 16)
                {
                    var zrl = acTable[0xF0];
                    writer.WriteBits(zrl.Code, zrl.Length);
                    zeroRun = 0;
                }
            }
            else
            {
                int acCat = BitCategory(val);
                int sym = (zeroRun << 4) | acCat;
                var acEntry = acTable[sym];
                writer.WriteBits(acEntry.Code, acEntry.Length);
                int bits = val < 0 ? val + ((1 << acCat) - 1) : val;
                writer.WriteBits((uint)bits, acCat);
                zeroRun = 0;
            }
        }

        if (lastNonZero < 63)
        {
            var eob = acTable[0x00];
            writer.WriteBits(eob.Code, eob.Length);
        }

        return dc;
    }

    private static int BitCategory(int v)
    {
        int abs = v < 0 ? -v : v;
        if (abs == 0) return 0;
        return 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)abs);
    }

    private static (ushort Code, byte Length)[] BuildEncodeTable(byte[] bits, byte[] vals, int tableSize)
    {
        var table = new (ushort Code, byte Length)[tableSize];
        ushort code = 0;
        int idx = 0;
        for (int len = 1; len <= 16; len++)
        {
            int count = bits[len - 1];
            for (int i = 0; i < count; i++)
            {
                byte sym = vals[idx++];
                table[sym] = (code, (byte)len);
                code++;
            }
            code <<= 1;
        }
        return table;
    }

    private static void WriteApp0Jfif(PooledBufferWriter w)
    {
        w.Write([
            0xFF, 0xE0,
            0x00, 0x10,
            (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00,
            0x01, 0x01,
            0x00,
            0x00, 0x01, 0x00, 0x01,
            0x00, 0x00
        ]);
    }

    private static void WriteDqt(PooledBufferWriter w, byte tableId, ReadOnlySpan<byte> qTable)
    {
        w.Write([0xFF, 0xDB, 0x00, 0x43, tableId]);
        Span<byte> zz = stackalloc byte[64];
        for (int k = 0; k < 64; k++)
            zz[k] = qTable[ZigZag[k]];
        w.Write(zz);
    }

    private static void WriteSof0(PooledBufferWriter w, ushort width, ushort height, byte hFactorY, byte vFactorY)
    {
        Span<byte> header = stackalloc byte[19];
        header[0] = 0xFF;
        header[1] = 0xC0;
        BinaryPrimitives.WriteUInt16BigEndian(header.Slice(2, 2), 17);
        header[4] = 8; // precision
        BinaryPrimitives.WriteUInt16BigEndian(header.Slice(5, 2), height);
        BinaryPrimitives.WriteUInt16BigEndian(header.Slice(7, 2), width);
        header[9] = 3; // 3 components
        header[10] = 1; header[11] = (byte)((hFactorY << 4) | vFactorY); header[12] = 0;
        header[13] = 2; header[14] = 0x11; header[15] = 1;
        header[16] = 3; header[17] = 0x11; header[18] = 1;
        w.Write(header);
    }

    private static void WriteDht(PooledBufferWriter w, byte tableInfo, byte[] bits, byte[] vals)
    {
        int segLen = 2 + 1 + 16 + vals.Length;
        Span<byte> hdr = stackalloc byte[5];
        hdr[0] = 0xFF;
        hdr[1] = 0xC4;
        BinaryPrimitives.WriteUInt16BigEndian(hdr.Slice(2, 2), (ushort)segLen);
        hdr[4] = tableInfo;
        w.Write(hdr);
        w.Write(bits);
        w.Write(vals);
    }

    private static void WriteSos(PooledBufferWriter w)
    {
        w.Write([
            0xFF, 0xDA,
            0x00, 0x0C,
            0x03,
            0x01, 0x00,
            0x02, 0x11,
            0x03, 0x11,
            0x00, 0x3F, 0x00
        ]);
    }

    private struct JpegBitWriter
    {
        private readonly PooledBufferWriter _writer;
        private ulong _buffer;
        private int _bitCount;

        public JpegBitWriter(PooledBufferWriter writer)
        {
            _writer = writer;
            _buffer = 0;
            _bitCount = 0;
        }

        public void WriteBits(uint bits, int count)
        {
            if (count == 0) return;
            _buffer = (_buffer << count) | (bits & ((1u << count) - 1));
            _bitCount += count;

            while (_bitCount >= 8)
            {
                _bitCount -= 8;
                byte b = (byte)(_buffer >> _bitCount);
                _writer.WriteByte(b);
                if (b == 0xFF)
                {
                    _writer.WriteByte(0x00);
                }
            }
        }

        public void Flush()
        {
            if (_bitCount > 0)
            {
                int pad = 8 - _bitCount;
                uint padBits = (1u << pad) - 1u;
                WriteBits(padBits, pad);
            }
        }
    }
}
