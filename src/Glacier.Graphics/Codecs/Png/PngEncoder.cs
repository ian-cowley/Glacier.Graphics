namespace Glacier.Graphics.Codecs.Png;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Glacier.Graphics.Raster;

/// <summary>
/// PNG color types defined by RFC 2083.
/// </summary>
public enum PngColorType : byte
{
    Grayscale = 0,
    Rgb = 2,
    Indexed = 3,
    GrayscaleAlpha = 4,
    Rgba = 6
}

/// <summary>
/// PNG scanline filter selection mode during encoding.
/// </summary>
public enum PngFilterMode : byte
{
    None = 0,
    Sub = 1,
    Up = 2,
    Average = 3,
    Paeth = 4,
    Adaptive = 255
}

/// <summary>
/// Configuration options for <see cref="PngEncoder"/>.
/// </summary>
public readonly record struct PngEncodeOptions(
    PngColorType ColorType = PngColorType.Rgba,
    byte BitDepth = 8,
    CompressionLevel CompressionLevel = CompressionLevel.Fastest,
    bool Interlaced = false,
    PngFilterMode FilterMode = PngFilterMode.Sub)
{
    public PngEncodeOptions()
        : this(PngColorType.Rgba, 8, CompressionLevel.Fastest, false, PngFilterMode.Sub)
    {
    }

    public static readonly PngEncodeOptions Default = new(
        ColorType: PngColorType.Rgba,
        BitDepth: 8,
        CompressionLevel: CompressionLevel.Fastest,
        Interlaced: false,
        FilterMode: PngFilterMode.Sub);

    public static readonly PngEncodeOptions Balanced = new(
        ColorType: PngColorType.Rgba,
        BitDepth: 8,
        CompressionLevel: CompressionLevel.Optimal,
        Interlaced: false,
        FilterMode: PngFilterMode.Adaptive);
}

/// <summary>
/// Hardware-accelerated PNG encoder for RGBA32/BGRA32 framebuffers and 2D pixel spans.
/// Produces compliant RFC 2083 PNG datastreams across Grayscale, RGB, Indexed (PLTE+tRNS),
/// Grayscale+Alpha, and RGBA formats with optional 16-bit depth, Adam7 interlacing,
/// adaptive row filtering, ZLIB compression, and CRC-32 integrity.
/// </summary>
public static class PngEncoder
{
    private static readonly byte[] PngHeader = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    private static readonly uint[] CrcTable = CreateCrcTable();

    private static readonly int[] Adam7StartX = [0, 4, 0, 2, 0, 1, 0];
    private static readonly int[] Adam7StepX = [8, 8, 4, 4, 2, 2, 1];
    private static readonly int[] Adam7StartY = [0, 0, 4, 0, 2, 0, 1];
    private static readonly int[] Adam7StepY = [8, 8, 8, 4, 4, 2, 2];

    private static uint[] CreateCrcTable()
    {
        uint[] table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
            {
                if ((c & 1) != 0)
                    c = 0xEDB88320u ^ (c >> 1);
                else
                    c >>= 1;
            }
            table[i] = c;
        }
        return table;
    }

    public static uint ComputeCrc(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            crc = CrcTable[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        }
        return crc ^ 0xFFFFFFFFu;
    }

    public static byte[] Encode(LinearFramebuffer framebuffer)
    {
        if (framebuffer == null) throw new ArgumentNullException(nameof(framebuffer));
        using var ms = new MemoryStream();
        Encode(framebuffer, ms);
        return ms.ToArray();
    }

    public static void Encode(LinearFramebuffer framebuffer, Stream output)
    {
        if (framebuffer == null) throw new ArgumentNullException(nameof(framebuffer));
        if (output == null) throw new ArgumentNullException(nameof(output));
        Encode(framebuffer.AsReadOnlySpan2D(), output, PngEncodeOptions.Default);
    }

    public static byte[] Encode(LinearFramebuffer framebuffer, PngEncodeOptions options)
    {
        ArgumentNullException.ThrowIfNull(framebuffer);
        using var ms = new MemoryStream();
        Encode(framebuffer.AsReadOnlySpan2D(), ms, options);
        return ms.ToArray();
    }

    public static void Encode(LinearFramebuffer framebuffer, Stream output, PngEncodeOptions options)
    {
        ArgumentNullException.ThrowIfNull(framebuffer);
        ArgumentNullException.ThrowIfNull(output);
        Encode(framebuffer.AsReadOnlySpan2D(), output, options);
    }

    public static byte[] Encode(in ReadOnlySpan2D<Rgba32> image, PngEncodeOptions? options = null)
    {
        using var ms = new MemoryStream();
        Encode(in image, ms, options);
        return ms.ToArray();
    }

    public static void Encode(in ReadOnlySpan2D<Rgba32> image, Stream output, PngEncodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (image.Width <= 0 || image.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(image), "Image dimensions must be positive.");

        PngEncodeOptions opts = options ?? PngEncodeOptions.Default;
        ValidateOptions(opts);

        int width = image.Width;
        int height = image.Height;

        // 1. Signature
        output.Write(PngHeader, 0, PngHeader.Length);

        // 2. IHDR
        Span<byte> ihdrData = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdrData.Slice(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdrData.Slice(4, 4), height);
        ihdrData[8] = opts.BitDepth;
        ihdrData[9] = (byte)opts.ColorType;
        ihdrData[10] = 0; // Deflate
        ihdrData[11] = 0; // Adaptive filtering
        ihdrData[12] = opts.Interlaced ? (byte)1 : (byte)0;
        WriteChunk(output, "IHDR"u8, ihdrData);

        // Optional PLTE / tRNS for Indexed
        Dictionary<uint, byte>? paletteLookup = null;
        if (opts.ColorType == PngColorType.Indexed)
        {
            BuildPalette(in image, 1 << opts.BitDepth, out byte[] plte, out byte[]? trns, out paletteLookup);
            WriteChunk(output, "PLTE"u8, plte);
            if (trns != null)
            {
                WriteChunk(output, "tRNS"u8, trns);
            }
        }

        // Fast path for non-interlaced 8-bit RGBA with Sub filter (preserves v1.x peak throughput)
        if (!opts.Interlaced && opts.ColorType == PngColorType.Rgba && opts.BitDepth == 8 && opts.FilterMode == PngFilterMode.Sub)
        {
            EncodeFastRgba8Sub(in image, output, opts.CompressionLevel);
            WriteChunk(output, "IEND"u8, ReadOnlySpan<byte>.Empty);
            return;
        }

        int channels = opts.ColorType switch
        {
            PngColorType.Grayscale => 1,
            PngColorType.Rgb => 3,
            PngColorType.Indexed => 1,
            PngColorType.GrayscaleAlpha => 2,
            PngColorType.Rgba => 4,
            _ => 4
        };
        int bitsPerPixel = channels * opts.BitDepth;
        int filterBpp = Math.Max(1, (bitsPerPixel + 7) / 8);

        using var compressedStream = new MemoryStream();
        using (var zlib = new ZLibStream(compressedStream, opts.CompressionLevel, leaveOpen: true))
        {
            if (!opts.Interlaced)
            {
                EncodePass(in image, zlib, width, height, 0, 1, 0, 1, opts, bitsPerPixel, filterBpp, paletteLookup);
            }
            else
            {
                for (int pass = 0; pass < 7; pass++)
                {
                    int x0 = Adam7StartX[pass];
                    int dx = Adam7StepX[pass];
                    int y0 = Adam7StartY[pass];
                    int dy = Adam7StepY[pass];
                    int passW = width <= x0 ? 0 : (width - x0 + dx - 1) / dx;
                    int passH = height <= y0 ? 0 : (height - y0 + dy - 1) / dy;
                    if (passW == 0 || passH == 0) continue;

                    EncodePass(in image, zlib, passW, passH, x0, dx, y0, dy, opts, bitsPerPixel, filterBpp, paletteLookup);
                }
            }
        }

        if (compressedStream.TryGetBuffer(out ArraySegment<byte> idatSeg))
        {
            WriteChunk(output, "IDAT"u8, idatSeg.AsSpan(0, (int)compressedStream.Length));
        }
        else
        {
            WriteChunk(output, "IDAT"u8, compressedStream.ToArray());
        }

        WriteChunk(output, "IEND"u8, ReadOnlySpan<byte>.Empty);
    }

    private static void ValidateOptions(PngEncodeOptions opts)
    {
        bool valid = opts.ColorType switch
        {
            PngColorType.Grayscale => opts.BitDepth is 1 or 2 or 4 or 8 or 16,
            PngColorType.Rgb => opts.BitDepth is 8 or 16,
            PngColorType.Indexed => opts.BitDepth is 1 or 2 or 4 or 8,
            PngColorType.GrayscaleAlpha => opts.BitDepth is 8 or 16,
            PngColorType.Rgba => opts.BitDepth is 8 or 16,
            _ => false
        };

        if (!valid)
            throw new ArgumentException($"Unsupported PNG combination: ColorType={opts.ColorType}, BitDepth={opts.BitDepth}.", nameof(opts));

        if (opts.FilterMode is not (PngFilterMode.None or PngFilterMode.Sub or PngFilterMode.Up or PngFilterMode.Average or PngFilterMode.Paeth or PngFilterMode.Adaptive))
            throw new ArgumentOutOfRangeException(nameof(opts));
    }

    private static void EncodeFastRgba8Sub(in ReadOnlySpan2D<Rgba32> image, Stream output, CompressionLevel level)
    {
        int width = image.Width;
        int height = image.Height;
        int rowBytes = width * 4;
        byte[] filterBuffer = ArrayPool<byte>.Shared.Rent(rowBytes + 1);

        try
        {
            using var compressedStream = new MemoryStream();
            using (var zlib = new ZLibStream(compressedStream, level, leaveOpen: true))
            {
                ReadOnlySpan<byte> priorRow = default;
                for (int y = 0; y < height; y++)
                {
                    ReadOnlySpan<byte> curBytes = MemoryMarshal.AsBytes(image.GetRowSpan(y));
                    filterBuffer[0] = 1;
                    PngFilters.ApplyFilter(1, curBytes, priorRow, filterBuffer.AsSpan(1, rowBytes), 4);
                    zlib.Write(filterBuffer, 0, rowBytes + 1);
                    priorRow = curBytes;
                }
            }

            if (compressedStream.TryGetBuffer(out ArraySegment<byte> seg))
            {
                WriteChunk(output, "IDAT"u8, seg.AsSpan(0, (int)compressedStream.Length));
            }
            else
            {
                WriteChunk(output, "IDAT"u8, compressedStream.ToArray());
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(filterBuffer);
        }
    }

    private static void EncodePass(
        in ReadOnlySpan2D<Rgba32> image,
        Stream zlib,
        int passW,
        int passH,
        int x0,
        int dx,
        int y0,
        int dy,
        PngEncodeOptions opts,
        int bitsPerPixel,
        int filterBpp,
        Dictionary<uint, byte>? paletteLookup)
    {
        int rowBytes = checked((int)(((long)passW * bitsPerPixel + 7) / 8));
        byte[] curBuf = ArrayPool<byte>.Shared.Rent(rowBytes);
        byte[] priorBuf = ArrayPool<byte>.Shared.Rent(rowBytes);
        byte[] filterBuf = ArrayPool<byte>.Shared.Rent(rowBytes + 1);
        byte[]? candidateBuf = opts.FilterMode == PngFilterMode.Adaptive ? ArrayPool<byte>.Shared.Rent(rowBytes) : null;

        try
        {
            Span<byte> curRow = curBuf.AsSpan(0, rowBytes);
            Span<byte> priorRow = priorBuf.AsSpan(0, rowBytes);
            Span<byte> outWithFilter = filterBuf.AsSpan(0, rowBytes + 1);
            priorRow.Clear();

            for (int py = 0; py < passH; py++)
            {
                int srcY = y0 + py * dy;
                ReadOnlySpan<Rgba32> srcRow = image.GetRowSpan(srcY);
                PackScanline(srcRow, curRow, passW, x0, dx, opts.ColorType, opts.BitDepth, paletteLookup);

                ReadOnlySpan<byte> effectivePrior = py > 0 ? priorRow : ReadOnlySpan<byte>.Empty;

                if (opts.FilterMode == PngFilterMode.Adaptive)
                {
                    Span<byte> cand = candidateBuf.AsSpan(0, rowBytes);
                    byte bestFilter = 0;
                    long bestSad = long.MaxValue;

                    for (byte f = 0; f <= 4; f++)
                    {
                        PngFilters.ApplyFilter(f, curRow, effectivePrior, cand, filterBpp);
                        long sad = ComputeSad(cand);
                        if (sad < bestSad)
                        {
                            bestSad = sad;
                            bestFilter = f;
                            cand.CopyTo(outWithFilter.Slice(1));
                        }
                    }
                    outWithFilter[0] = bestFilter;
                }
                else
                {
                    byte f = (byte)opts.FilterMode;
                    outWithFilter[0] = f;
                    PngFilters.ApplyFilter(f, curRow, effectivePrior, outWithFilter.Slice(1), filterBpp);
                }

                zlib.Write(outWithFilter);
                curRow.CopyTo(priorRow);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(curBuf);
            ArrayPool<byte>.Shared.Return(priorBuf);
            ArrayPool<byte>.Shared.Return(filterBuf);
            if (candidateBuf != null) ArrayPool<byte>.Shared.Return(candidateBuf);
        }
    }

    private static long ComputeSad(ReadOnlySpan<byte> filtered)
    {
        long sum = 0;
        for (int i = 0; i < filtered.Length; i++)
        {
            int v = (sbyte)filtered[i];
            sum += v < 0 ? -v : v;
        }
        return sum;
    }

    private static void PackScanline(
        ReadOnlySpan<Rgba32> srcRow,
        Span<byte> dst,
        int passW,
        int x0,
        int dx,
        PngColorType colorType,
        byte bitDepth,
        Dictionary<uint, byte>? paletteLookup)
    {
        dst.Clear();
        int srcX = x0;

        switch (colorType)
        {
            case PngColorType.Rgba:
                if (bitDepth == 8)
                {
                    if (dx == 1 && x0 == 0)
                    {
                        MemoryMarshal.AsBytes(srcRow.Slice(0, passW)).CopyTo(dst);
                    }
                    else
                    {
                        for (int col = 0; col < passW; col++, srcX += dx)
                        {
                            Rgba32 px = srcRow[srcX];
                            int d = col * 4;
                            dst[d] = px.R;
                            dst[d + 1] = px.G;
                            dst[d + 2] = px.B;
                            dst[d + 3] = px.A;
                        }
                    }
                }
                else
                {
                    for (int col = 0; col < passW; col++, srcX += dx)
                    {
                        Rgba32 px = srcRow[srcX];
                        int d = col * 8;
                        dst[d] = px.R; dst[d + 1] = px.R;
                        dst[d + 2] = px.G; dst[d + 3] = px.G;
                        dst[d + 4] = px.B; dst[d + 5] = px.B;
                        dst[d + 6] = px.A; dst[d + 7] = px.A;
                    }
                }
                break;

            case PngColorType.Rgb:
                if (bitDepth == 8)
                {
                    for (int col = 0; col < passW; col++, srcX += dx)
                    {
                        Rgba32 px = srcRow[srcX];
                        int d = col * 3;
                        dst[d] = px.R;
                        dst[d + 1] = px.G;
                        dst[d + 2] = px.B;
                    }
                }
                else
                {
                    for (int col = 0; col < passW; col++, srcX += dx)
                    {
                        Rgba32 px = srcRow[srcX];
                        int d = col * 6;
                        dst[d] = px.R; dst[d + 1] = px.R;
                        dst[d + 2] = px.G; dst[d + 3] = px.G;
                        dst[d + 4] = px.B; dst[d + 5] = px.B;
                    }
                }
                break;

            case PngColorType.Grayscale:
                if (bitDepth < 8)
                {
                    int maxSample = (1 << bitDepth) - 1;
                    int samplesPerByte = 8 / bitDepth;
                    for (int col = 0; col < passW; col++, srcX += dx)
                    {
                        Rgba32 px = srcRow[srcX];
                        int lum = (77 * px.R + 150 * px.G + 29 * px.B) >> 8;
                        int sample = (lum * maxSample + 127) / 255;
                        int shift = 8 - bitDepth * ((col % samplesPerByte) + 1);
                        dst[col / samplesPerByte] |= (byte)(sample << shift);
                    }
                }
                else if (bitDepth == 8)
                {
                    for (int col = 0; col < passW; col++, srcX += dx)
                    {
                        Rgba32 px = srcRow[srcX];
                        dst[col] = (byte)((77 * px.R + 150 * px.G + 29 * px.B) >> 8);
                    }
                }
                else
                {
                    for (int col = 0; col < passW; col++, srcX += dx)
                    {
                        Rgba32 px = srcRow[srcX];
                        byte lum = (byte)((77 * px.R + 150 * px.G + 29 * px.B) >> 8);
                        dst[col * 2] = lum;
                        dst[col * 2 + 1] = lum;
                    }
                }
                break;

            case PngColorType.GrayscaleAlpha:
                if (bitDepth == 8)
                {
                    for (int col = 0; col < passW; col++, srcX += dx)
                    {
                        Rgba32 px = srcRow[srcX];
                        int d = col * 2;
                        dst[d] = (byte)((77 * px.R + 150 * px.G + 29 * px.B) >> 8);
                        dst[d + 1] = px.A;
                    }
                }
                else
                {
                    for (int col = 0; col < passW; col++, srcX += dx)
                    {
                        Rgba32 px = srcRow[srcX];
                        byte lum = (byte)((77 * px.R + 150 * px.G + 29 * px.B) >> 8);
                        int d = col * 4;
                        dst[d] = lum; dst[d + 1] = lum;
                        dst[d + 2] = px.A; dst[d + 3] = px.A;
                    }
                }
                break;

            case PngColorType.Indexed:
            {
                var lookup = paletteLookup!;
                if (bitDepth == 8)
                {
                    for (int col = 0; col < passW; col++, srcX += dx)
                    {
                        Rgba32 px = QuantizeForPaletteFallback(srcRow[srcX], lookup, out byte idx);
                        _ = px;
                        dst[col] = idx;
                    }
                }
                else
                {
                    int samplesPerByte = 8 / bitDepth;
                    for (int col = 0; col < passW; col++, srcX += dx)
                    {
                        QuantizeForPaletteFallback(srcRow[srcX], lookup, out byte idx);
                        int shift = 8 - bitDepth * ((col % samplesPerByte) + 1);
                        dst[col / samplesPerByte] |= (byte)(idx << shift);
                    }
                }
                break;
            }
        }
    }

    private static Rgba32 QuantizeForPaletteFallback(Rgba32 px, Dictionary<uint, byte> lookup, out byte idx)
    {
        if (lookup.TryGetValue(px.ToRgbaUint(), out idx))
            return px;

        // Quantized fallback key when image exceeded max palette entries
        byte qr = (byte)((px.R * 5 + 127) / 255 * 51);
        byte qg = (byte)((px.G * 5 + 127) / 255 * 51);
        byte qb = (byte)((px.B * 5 + 127) / 255 * 51);
        byte qa = px.A < 128 ? (byte)0 : (byte)255;
        var q = new Rgba32(qr, qg, qb, qa);
        lookup.TryGetValue(q.ToRgbaUint(), out idx);
        return q;
    }

    private static void BuildPalette(
        in ReadOnlySpan2D<Rgba32> image,
        int maxColors,
        out byte[] plte,
        out byte[]? trns,
        out Dictionary<uint, byte> lookup)
    {
        lookup = new Dictionary<uint, byte>(Math.Min(maxColors, 256));
        var colors = new List<Rgba32>(Math.Min(maxColors, 256));
        bool exceeds = false;

        for (int y = 0; y < image.Height && !exceeds; y++)
        {
            var row = image.GetRowSpan(y);
            for (int x = 0; x < image.Width; x++)
            {
                Rgba32 px = row[x];
                uint key = px.ToRgbaUint();
                if (!lookup.ContainsKey(key))
                {
                    if (colors.Count >= maxColors)
                    {
                        exceeds = true;
                        break;
                    }
                    lookup[key] = (byte)colors.Count;
                    colors.Add(px);
                }
            }
        }

        if (exceeds)
        {
            lookup.Clear();
            colors.Clear();

            // Uniform 6x6x6 RGB cube (216 colors) + transparent slot when maxColors == 256,
            // or uniform grayscale ramp for small bit-depths (1/2/4-bit)
            if (maxColors >= 256)
            {
                colors.Add(Rgba32.Transparent);
                lookup[Rgba32.Transparent.ToRgbaUint()] = 0;
                for (int r = 0; r < 6; r++)
                {
                    for (int g = 0; g < 6; g++)
                    {
                        for (int b = 0; b < 6; b++)
                        {
                            var c = new Rgba32((byte)(r * 51), (byte)(g * 51), (byte)(b * 51), 255);
                            lookup[c.ToRgbaUint()] = (byte)colors.Count;
                            colors.Add(c);
                        }
                    }
                }
            }
            else
            {
                for (int i = 0; i < maxColors; i++)
                {
                    byte v = (byte)((i * 255) / Math.Max(1, maxColors - 1));
                    var c = new Rgba32(v, v, v, 255);
                    lookup[c.ToRgbaUint()] = (byte)i;
                    colors.Add(c);
                }
            }
        }

        plte = new byte[colors.Count * 3];
        int lastNonOpaque = -1;
        for (int i = 0; i < colors.Count; i++)
        {
            Rgba32 c = colors[i];
            plte[i * 3] = c.R;
            plte[i * 3 + 1] = c.G;
            plte[i * 3 + 2] = c.B;
            if (c.A != 255) lastNonOpaque = i;
        }

        if (lastNonOpaque >= 0)
        {
            trns = new byte[lastNonOpaque + 1];
            for (int i = 0; i <= lastNonOpaque; i++)
                trns[i] = colors[i].A;
        }
        else
        {
            trns = null;
        }
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> typeBytes, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBytes, data.Length);
        output.Write(lenBytes);
        output.Write(typeBytes);

        if (!data.IsEmpty)
        {
            output.Write(data);
        }

        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < 4; i++)
            crc = CrcTable[(crc ^ typeBytes[i]) & 0xFF] ^ (crc >> 8);
        for (int i = 0; i < data.Length; i++)
            crc = CrcTable[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        crc ^= 0xFFFFFFFFu;

        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }
}
