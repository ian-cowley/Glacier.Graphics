namespace Glacier.Graphics.Codecs.Png;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Glacier.Graphics.Raster;

/// <summary>
/// Hardware-accelerated RFC 2083 PNG decoder with vectorized filter reconstruction.
/// Supports color types 0 (Grayscale), 2 (RGB), 3 (Indexed/PLTE), 4 (Grayscale+Alpha), and 6 (RGBA),
/// bit depths 1, 2, 4, 8, and 16, tRNS transparency, and Adam7 interlacing.
/// </summary>
public static class PngDecoder
{
    private static readonly byte[] PngHeader = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    private const long MaxImagePixels = 128_000_000L;
    private const long MaxDecompressedBytes = 512L * 1024L * 1024L;

    private static readonly int[] Adam7StartX = [0, 4, 0, 2, 0, 1, 0];
    private static readonly int[] Adam7StepX = [8, 8, 4, 4, 2, 2, 1];
    private static readonly int[] Adam7StartY = [0, 0, 4, 0, 2, 0, 1];
    private static readonly int[] Adam7StepY = [8, 8, 8, 4, 4, 2, 2];

    public static LinearFramebuffer Decode(byte[] pngData)
    {
        if (pngData == null) throw new ArgumentNullException(nameof(pngData));
        return Decode(pngData.AsSpan());
    }

    public static LinearFramebuffer Decode(ReadOnlyMemory<byte> pngData)
        => Decode(pngData.Span);

    public static LinearFramebuffer Decode(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (stream is MemoryStream ms && ms.TryGetBuffer(out ArraySegment<byte> seg))
        {
            int pos = (int)ms.Position;
            return Decode(seg.AsSpan(pos, seg.Count - pos));
        }

        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        if (copy.TryGetBuffer(out ArraySegment<byte> copiedSeg))
        {
            return Decode(copiedSeg.AsSpan(0, (int)copy.Length));
        }
        return Decode(copy.ToArray().AsSpan());
    }

    public static LinearFramebuffer Decode(ReadOnlySpan<byte> pngData)
    {
        if (pngData.Length < 8 || !pngData.Slice(0, 8).SequenceEqual(PngHeader))
            throw new FormatException("Invalid PNG signature.");

        int offset = 8;
        int width = 0;
        int height = 0;
        byte bitDepth = 0;
        byte colorType = 0;
        byte interlaceMethod = 0;
        bool sawIhdr = false;
        bool sawIend = false;

        byte[]? paletteRgb = null;
        int paletteCount = 0;
        byte[]? trnsAlpha = null;
        bool hasKeyTrns = false;
        ushort trnsKeyR = 0, trnsKeyG = 0, trnsKeyB = 0;

        using var idatStream = new MemoryStream();

        while (offset + 8 <= pngData.Length)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(pngData.Slice(offset, 4));
            if (length < 0 || (long)offset + 8 + length + 4 > pngData.Length)
                throw new FormatException("Invalid PNG chunk length or premature end of PNG data.");

            ReadOnlySpan<byte> typeAndData = pngData.Slice(offset + 4, 4 + length);
            uint chunkTypeCode = BinaryPrimitives.ReadUInt32BigEndian(pngData.Slice(offset + 4, 4));
            offset += 8;

            ReadOnlySpan<byte> chunkData = pngData.Slice(offset, length);
            uint expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(pngData.Slice(offset + length, 4));
            uint actualCrc = PngEncoder.ComputeCrc(typeAndData);
            if (actualCrc != expectedCrc)
                throw new InvalidDataException($"PNG chunk '0x{chunkTypeCode:X8}' CRC-32 mismatch (expected 0x{expectedCrc:X8}, computed 0x{actualCrc:X8}).");

            offset += length + 4;

            if (chunkTypeCode == 0x49484452u) // IHDR
            {
                if (chunkData.Length < 13)
                    throw new FormatException("Invalid PNG IHDR chunk length.");

                width = BinaryPrimitives.ReadInt32BigEndian(chunkData.Slice(0, 4));
                height = BinaryPrimitives.ReadInt32BigEndian(chunkData.Slice(4, 4));
                bitDepth = chunkData[8];
                colorType = chunkData[9];
                byte compression = chunkData[10];
                byte filter = chunkData[11];
                interlaceMethod = chunkData[12];
                sawIhdr = true;

                if (width <= 0 || height <= 0)
                    throw new FormatException("Invalid PNG image dimensions.");
                if ((long)width * height > MaxImagePixels)
                    throw new InvalidDataException($"PNG dimensions {width}x{height} exceed maximum supported pixel count ({MaxImagePixels}).");
                if (compression != 0)
                    throw new NotSupportedException($"Unsupported PNG compression method {compression}.");
                if (filter != 0)
                    throw new NotSupportedException($"Unsupported PNG filter method {filter}.");
                if (interlaceMethod > 1)
                    throw new NotSupportedException($"Unsupported PNG interlace method {interlaceMethod}.");

                ValidateColorAndBitDepth(colorType, bitDepth);
            }
            else if (chunkTypeCode == 0x504C5445u) // PLTE
            {
                if (!sawIhdr)
                    throw new InvalidDataException("PNG PLTE chunk encountered before IHDR.");
                if (chunkData.Length == 0 || chunkData.Length > 768 || (chunkData.Length % 3) != 0)
                    throw new FormatException("Invalid PNG PLTE chunk length.");
                paletteRgb = chunkData.ToArray();
                paletteCount = chunkData.Length / 3;
            }
            else if (chunkTypeCode == 0x74524E53u) // tRNS
            {
                if (!sawIhdr)
                    throw new InvalidDataException("PNG tRNS chunk encountered before IHDR.");

                if (colorType == 3)
                {
                    if (chunkData.Length > 256)
                        throw new FormatException("Invalid PNG tRNS chunk length for indexed image.");
                    trnsAlpha = chunkData.ToArray();
                }
                else if (colorType == 0 && chunkData.Length >= 2)
                {
                    trnsKeyR = BinaryPrimitives.ReadUInt16BigEndian(chunkData.Slice(0, 2));
                    hasKeyTrns = true;
                }
                else if (colorType == 2 && chunkData.Length >= 6)
                {
                    trnsKeyR = BinaryPrimitives.ReadUInt16BigEndian(chunkData.Slice(0, 2));
                    trnsKeyG = BinaryPrimitives.ReadUInt16BigEndian(chunkData.Slice(2, 2));
                    trnsKeyB = BinaryPrimitives.ReadUInt16BigEndian(chunkData.Slice(4, 2));
                    hasKeyTrns = true;
                }
            }
            else if (chunkTypeCode == 0x49444154u) // IDAT
            {
                if (!sawIhdr)
                    throw new InvalidDataException("PNG IDAT chunk encountered before IHDR.");
                idatStream.Write(chunkData);
            }
            else if (chunkTypeCode == 0x49454E44u) // IEND
            {
                sawIend = true;
                break;
            }
        }

        if (!sawIhdr || width <= 0 || height <= 0 || !sawIend)
            throw new FormatException("Invalid or incomplete PNG datastream.");
        if (colorType == 3 && paletteRgb == null)
            throw new InvalidDataException("Indexed PNG image (color type 3) is missing a PLTE chunk.");

        int channels = colorType switch
        {
            0 => 1,
            2 => 3,
            3 => 1,
            4 => 2,
            6 => 4,
            _ => throw new NotSupportedException($"Unsupported PNG color type {colorType}.")
        };

        int bitsPerPixel = channels * bitDepth;
        int filterBpp = Math.Max(1, (bitsPerPixel + 7) / 8);

        long expectedRawBytes = ComputeExpectedRawBytes(width, height, bitsPerPixel, interlaceMethod);
        if (expectedRawBytes > MaxDecompressedBytes)
            throw new InvalidDataException("PNG image buffer size exceeds maximum decompression limit.");

        idatStream.Position = 0;
        using var zlib = new ZLibStream(idatStream, CompressionMode.Decompress);
        using var decompressedStream = new MemoryStream((int)Math.Min(expectedRawBytes, 64 * 1024 * 1024));
        byte[] copyBuf = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            long totalRead = 0;
            int read;
            while ((read = zlib.Read(copyBuf, 0, copyBuf.Length)) > 0)
            {
                totalRead += read;
                if (totalRead > MaxDecompressedBytes)
                    throw new InvalidDataException("PNG decompressed stream exceeds maximum allowed size.");
                decompressedStream.Write(copyBuf, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copyBuf);
        }

        byte[] rawPixels = decompressedStream.GetBuffer();
        int rawLength = (int)decompressedStream.Length;

        if (rawLength < expectedRawBytes)
            throw new FormatException("Decompressed pixel data size is smaller than expected.");

        var framebuffer = new LinearFramebuffer(width, height);
        int rawPos = 0;

        if (interlaceMethod == 0)
        {
            DecodePass(
                framebuffer,
                rawPixels.AsSpan(0, rawLength),
                ref rawPos,
                width,
                height,
                0, 1, 0, 1,
                colorType,
                bitDepth,
                bitsPerPixel,
                filterBpp,
                paletteRgb,
                paletteCount,
                trnsAlpha,
                hasKeyTrns,
                trnsKeyR,
                trnsKeyG,
                trnsKeyB);
        }
        else
        {
            ReadOnlySpan<byte> rawSpan = rawPixels.AsSpan(0, rawLength);
            for (int pass = 0; pass < 7; pass++)
            {
                int x0 = Adam7StartX[pass];
                int dx = Adam7StepX[pass];
                int y0 = Adam7StartY[pass];
                int dy = Adam7StepY[pass];

                int passW = width <= x0 ? 0 : (width - x0 + dx - 1) / dx;
                int passH = height <= y0 ? 0 : (height - y0 + dy - 1) / dy;
                if (passW == 0 || passH == 0) continue;

                DecodePass(
                    framebuffer,
                    rawSpan,
                    ref rawPos,
                    passW,
                    passH,
                    x0, dx, y0, dy,
                    colorType,
                    bitDepth,
                    bitsPerPixel,
                    filterBpp,
                    paletteRgb,
                    paletteCount,
                    trnsAlpha,
                    hasKeyTrns,
                    trnsKeyR,
                    trnsKeyG,
                    trnsKeyB);
            }
        }

        return framebuffer;
    }

    private static void ValidateColorAndBitDepth(byte colorType, byte bitDepth)
    {
        bool valid = colorType switch
        {
            0 => bitDepth is 1 or 2 or 4 or 8 or 16,
            2 => bitDepth is 8 or 16,
            3 => bitDepth is 1 or 2 or 4 or 8,
            4 => bitDepth is 8 or 16,
            6 => bitDepth is 8 or 16,
            _ => throw new NotSupportedException($"Unsupported PNG color type {colorType}.")
        };

        if (!valid)
            throw new NotSupportedException($"Invalid PNG bit depth {bitDepth} for color type {colorType}.");
    }

    private static long ComputeExpectedRawBytes(int width, int height, int bitsPerPixel, byte interlaceMethod)
    {
        if (interlaceMethod == 0)
        {
            long rowDataBytes = ((long)width * bitsPerPixel + 7) / 8;
            return (rowDataBytes + 1) * height;
        }

        long total = 0;
        for (int pass = 0; pass < 7; pass++)
        {
            int passW = width <= Adam7StartX[pass] ? 0 : (width - Adam7StartX[pass] + Adam7StepX[pass] - 1) / Adam7StepX[pass];
            int passH = height <= Adam7StartY[pass] ? 0 : (height - Adam7StartY[pass] + Adam7StepY[pass] - 1) / Adam7StepY[pass];
            if (passW == 0 || passH == 0) continue;

            long rowDataBytes = ((long)passW * bitsPerPixel + 7) / 8;
            total += (rowDataBytes + 1) * passH;
        }
        return total;
    }

    private static void DecodePass(
        LinearFramebuffer framebuffer,
        ReadOnlySpan<byte> rawPixels,
        ref int rawPos,
        int passW,
        int passH,
        int x0,
        int dx,
        int y0,
        int dy,
        byte colorType,
        byte bitDepth,
        int bitsPerPixel,
        int filterBpp,
        byte[]? paletteRgb,
        int paletteCount,
        byte[]? trnsAlpha,
        bool hasKeyTrns,
        ushort trnsKeyR,
        ushort trnsKeyG,
        ushort trnsKeyB)
    {
        int rowDataBytes = checked((int)(((long)passW * bitsPerPixel + 7) / 8));
        byte[] curRow = ArrayPool<byte>.Shared.Rent(rowDataBytes);
        byte[] priorRow = ArrayPool<byte>.Shared.Rent(rowDataBytes);

        try
        {
            Span<byte> curSpan = curRow.AsSpan(0, rowDataBytes);
            Span<byte> priorSpan = priorRow.AsSpan(0, rowDataBytes);
            priorSpan.Clear();

            for (int py = 0; py < passH; py++)
            {
                byte filterType = rawPixels[rawPos++];
                rawPixels.Slice(rawPos, rowDataBytes).CopyTo(curSpan);
                rawPos += rowDataBytes;

                PngFilters.ReconstructScanline(filterType, curSpan, py > 0 ? priorSpan : ReadOnlySpan<byte>.Empty, filterBpp);

                int dstY = y0 + py * dy;
                Span<Rgba32> dstRow = framebuffer.GetRowSpan(dstY);

                DecodeScanlinePixels(
                    curSpan,
                    dstRow,
                    passW,
                    x0,
                    dx,
                    colorType,
                    bitDepth,
                    paletteRgb,
                    paletteCount,
                    trnsAlpha,
                    hasKeyTrns,
                    trnsKeyR,
                    trnsKeyG,
                    trnsKeyB);

                curSpan.CopyTo(priorSpan);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(curRow);
            ArrayPool<byte>.Shared.Return(priorRow);
        }
    }

    private static void DecodeScanlinePixels(
        ReadOnlySpan<byte> srcRow,
        Span<Rgba32> dstRow,
        int passW,
        int x0,
        int dx,
        byte colorType,
        byte bitDepth,
        byte[]? paletteRgb,
        int paletteCount,
        byte[]? trnsAlpha,
        bool hasKeyTrns,
        ushort trnsKeyR,
        ushort trnsKeyG,
        ushort trnsKeyB)
    {
        // Fast path: non-interlaced 8-bit RGBA
        if (colorType == 6 && bitDepth == 8 && dx == 1 && x0 == 0)
        {
            MemoryMarshal.Cast<byte, Rgba32>(srcRow).Slice(0, passW).CopyTo(dstRow);
            return;
        }

        int dstX = x0;
        switch (colorType)
        {
            case 0: // Grayscale
                if (bitDepth < 8)
                {
                    int mask = (1 << bitDepth) - 1;
                    int scale = 255 / mask;
                    int samplesPerByte = 8 / bitDepth;
                    for (int col = 0; col < passW; col++, dstX += dx)
                    {
                        byte b = srcRow[col / samplesPerByte];
                        int shift = 8 - bitDepth * ((col % samplesPerByte) + 1);
                        int sample = (b >> shift) & mask;
                        byte g = (byte)(sample * scale);
                        byte a = (hasKeyTrns && sample == trnsKeyR) ? (byte)0 : (byte)255;
                        dstRow[dstX] = new Rgba32(g, g, g, a);
                    }
                }
                else if (bitDepth == 8)
                {
                    for (int col = 0; col < passW; col++, dstX += dx)
                    {
                        byte g = srcRow[col];
                        byte a = (hasKeyTrns && g == trnsKeyR) ? (byte)0 : (byte)255;
                        dstRow[dstX] = new Rgba32(g, g, g, a);
                    }
                }
                else // 16-bit
                {
                    for (int col = 0; col < passW; col++, dstX += dx)
                    {
                        ushort raw16 = BinaryPrimitives.ReadUInt16BigEndian(srcRow.Slice(col * 2, 2));
                        byte g = (byte)(raw16 >> 8);
                        byte a = (hasKeyTrns && raw16 == trnsKeyR) ? (byte)0 : (byte)255;
                        dstRow[dstX] = new Rgba32(g, g, g, a);
                    }
                }
                break;

            case 2: // RGB
                if (bitDepth == 8)
                {
                    for (int col = 0; col < passW; col++, dstX += dx)
                    {
                        int s = col * 3;
                        byte r = srcRow[s];
                        byte g = srcRow[s + 1];
                        byte b = srcRow[s + 2];
                        byte a = (hasKeyTrns && r == trnsKeyR && g == trnsKeyG && b == trnsKeyB) ? (byte)0 : (byte)255;
                        dstRow[dstX] = new Rgba32(r, g, b, a);
                    }
                }
                else // 16-bit
                {
                    for (int col = 0; col < passW; col++, dstX += dx)
                    {
                        int s = col * 6;
                        ushort r16 = BinaryPrimitives.ReadUInt16BigEndian(srcRow.Slice(s, 2));
                        ushort g16 = BinaryPrimitives.ReadUInt16BigEndian(srcRow.Slice(s + 2, 2));
                        ushort b16 = BinaryPrimitives.ReadUInt16BigEndian(srcRow.Slice(s + 4, 2));
                        byte a = (hasKeyTrns && r16 == trnsKeyR && g16 == trnsKeyG && b16 == trnsKeyB) ? (byte)0 : (byte)255;
                        dstRow[dstX] = new Rgba32((byte)(r16 >> 8), (byte)(g16 >> 8), (byte)(b16 >> 8), a);
                    }
                }
                break;

            case 3: // Indexed / PLTE
            {
                ReadOnlySpan<byte> pal = paletteRgb!;
                if (bitDepth == 8)
                {
                    for (int col = 0; col < passW; col++, dstX += dx)
                    {
                        int idx = srcRow[col];
                        if (idx >= paletteCount)
                            throw new InvalidDataException($"PNG palette index {idx} out of range (palette count {paletteCount}).");
                        int p = idx * 3;
                        byte a = trnsAlpha != null && idx < trnsAlpha.Length ? trnsAlpha[idx] : (byte)255;
                        dstRow[dstX] = new Rgba32(pal[p], pal[p + 1], pal[p + 2], a);
                    }
                }
                else
                {
                    int mask = (1 << bitDepth) - 1;
                    int samplesPerByte = 8 / bitDepth;
                    for (int col = 0; col < passW; col++, dstX += dx)
                    {
                        byte b = srcRow[col / samplesPerByte];
                        int shift = 8 - bitDepth * ((col % samplesPerByte) + 1);
                        int idx = (b >> shift) & mask;
                        if (idx >= paletteCount)
                            throw new InvalidDataException($"PNG palette index {idx} out of range (palette count {paletteCount}).");
                        int p = idx * 3;
                        byte a = trnsAlpha != null && idx < trnsAlpha.Length ? trnsAlpha[idx] : (byte)255;
                        dstRow[dstX] = new Rgba32(pal[p], pal[p + 1], pal[p + 2], a);
                    }
                }
                break;
            }

            case 4: // Grayscale + Alpha
                if (bitDepth == 8)
                {
                    for (int col = 0; col < passW; col++, dstX += dx)
                    {
                        int s = col * 2;
                        byte g = srcRow[s];
                        byte a = srcRow[s + 1];
                        dstRow[dstX] = new Rgba32(g, g, g, a);
                    }
                }
                else // 16-bit
                {
                    for (int col = 0; col < passW; col++, dstX += dx)
                    {
                        int s = col * 4;
                        byte g = srcRow[s];
                        byte a = srcRow[s + 2];
                        dstRow[dstX] = new Rgba32(g, g, g, a);
                    }
                }
                break;

            case 6: // RGBA
                if (bitDepth == 8)
                {
                    for (int col = 0; col < passW; col++, dstX += dx)
                    {
                        int s = col * 4;
                        dstRow[dstX] = new Rgba32(srcRow[s], srcRow[s + 1], srcRow[s + 2], srcRow[s + 3]);
                    }
                }
                else // 16-bit
                {
                    for (int col = 0; col < passW; col++, dstX += dx)
                    {
                        int s = col * 8;
                        dstRow[dstX] = new Rgba32(srcRow[s], srcRow[s + 2], srcRow[s + 4], srcRow[s + 6]);
                    }
                }
                break;
        }
    }
}
