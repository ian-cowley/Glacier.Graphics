namespace Glacier.Graphics.Text;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

/// <summary>
/// Pure-managed font container normalizer for TTF, OTF, WOFF 1.0, WOFF 2.0, and bare CFF streams.
/// Decodes containers into standard SFNT (<c>.ttf</c> / <c>.otf</c>) bytes loadable by <see cref="TrueTypeFont"/>.
/// </summary>
public static class WoffDecoder
{
    private const uint MagicTtf1 = 0x00010000u;
    private const uint MagicTtfTrue = 0x74727565u; // 'true'
    private const uint MagicOtto = 0x4F54544Fu;    // 'OTTO'
    private const uint MagicWoff1 = 0x774F4646u;   // 'wOFF'
    private const uint MagicWoff2 = 0x774F4632u;   // 'wOF2'
    private const int MaxDecompressedFontBytes = 64 * 1024 * 1024;
    private const int MaxWoff2GlyphPoints = 65535;
    private const int MaxWoff2CompositeComponents = 4096;

    // W3C WOFF2 Table 2: Known Table Tags (indices 0..62)
    private static readonly string[] KnownWoff2Tags =
    [
        "cmap", "head", "hhea", "hmtx", "maxp", "name", "OS/2", "post",
        "cvt ", "fpgm", "glyf", "loca", "prep", "CFF ", "VORG", "EBDT",
        "EBLC", "gasp", "hdmx", "kern", "LTSH", "PCLT", "VDMX", "vhea",
        "vmtx", "BASE", "GDEF", "GPOS", "GSUB", "EBSC", "JSTF", "MATH",
        "CBDT", "CBLC", "COLR", "CPAL", "SVG ", "sbix", "acnt", "avar",
        "bdat", "bloc", "bsln", "cvar", "fdsc", "feat", "fmtx", "fvar",
        "gvar", "hsty", "just", "lcar", "mort", "morx", "opbd", "prop",
        "trak", "Zapf", "Silf", "Glat", "Gloc", "Feat", "Sill"
    ];

    /// <summary>
    /// Detects the font container format and normalizes it to raw SFNT bytes loadable by <see cref="TrueTypeFont"/>.
    /// </summary>
    public static byte[] NormalizeToSfnt(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length < 12)
        {
            throw new InvalidDataException("Font data is too small.");
        }

        uint magic = SfntBinaryHelpers.ReadUInt32(data, 0);
        return magic switch
        {
            MagicTtf1 or MagicTtfTrue or MagicOtto => data,
            MagicWoff1 => DecodeWoff1(data),
            MagicWoff2 => DecodeWoff2(data),
            _ when IsBareCff(data) => WrapBareCffAsOpenType(data),
            _ => throw new InvalidDataException($"Unrecognized font container magic 0x{magic:X8}.")
        };
    }

    /// <summary>
    /// Encodes an SFNT font into WOFF 1.0 format using zlib compression.
    /// </summary>
    public static byte[] EncodeWoff1(byte[] sfnt)
    {
        ArgumentNullException.ThrowIfNull(sfnt);
        if (sfnt.Length < 12)
        {
            throw new InvalidDataException("SFNT header truncated.");
        }

        uint flavor = SfntBinaryHelpers.ReadUInt32(sfnt, 0);
        ushort numTables = SfntBinaryHelpers.ReadUInt16(sfnt, 4);
        if (12L + numTables * 16L > sfnt.Length)
        {
            throw new InvalidDataException("SFNT table directory truncated.");
        }

        var entries = new List<(string tag, byte[] orig, byte[] comp, uint checksum)>(numTables);
        int sfntSize = 12 + numTables * 16;

        for (int i = 0; i < numTables; i++)
        {
            int rec = 12 + i * 16;
            string tag = SfntBinaryHelpers.ReadTag(sfnt, rec);
            uint checksum = SfntBinaryHelpers.ReadUInt32(sfnt, rec + 4);
            uint offsetU = SfntBinaryHelpers.ReadUInt32(sfnt, rec + 8);
            uint lengthU = SfntBinaryHelpers.ReadUInt32(sfnt, rec + 12);
            if ((ulong)offsetU + lengthU > (ulong)sfnt.Length || lengthU > MaxDecompressedFontBytes)
            {
                throw new InvalidDataException($"SFNT table '{tag}' out of bounds.");
            }
            int offset = (int)offsetU;
            int length = (int)lengthU;

            byte[] orig = new byte[length];
            Buffer.BlockCopy(sfnt, offset, orig, 0, length);
            sfntSize = checked(sfntSize + ((length + 3) & ~3));

            using var ms = new MemoryStream();
            using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(orig, 0, orig.Length);
            }
            byte[] compressed = ms.ToArray();
            byte[] stored = compressed.Length < orig.Length ? compressed : orig;
            entries.Add((tag, orig, stored, checksum));
        }

        int dirOffset = 44;
        int dataOffset = dirOffset + numTables * 20;
        int totalLen = dataOffset;
        foreach (var e in entries)
        {
            totalLen += (e.comp.Length + 3) & ~3;
        }

        byte[] woff = new byte[totalLen];
        Span<byte> span = woff;
        SfntBinaryHelpers.WriteUInt32(span, 0, MagicWoff1);
        SfntBinaryHelpers.WriteUInt32(span, 4, flavor);
        SfntBinaryHelpers.WriteUInt32(span, 8, (uint)totalLen);
        SfntBinaryHelpers.WriteUInt16(span, 12, numTables);
        SfntBinaryHelpers.WriteUInt16(span, 14, 0);
        SfntBinaryHelpers.WriteUInt32(span, 16, (uint)sfntSize);
        SfntBinaryHelpers.WriteUInt16(span, 20, 1);
        SfntBinaryHelpers.WriteUInt16(span, 22, 0);

        int curData = dataOffset;
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            int rec = dirOffset + i * 20;
            Encoding.ASCII.GetBytes(e.tag.PadRight(4).AsSpan(0, 4), span.Slice(rec, 4));
            SfntBinaryHelpers.WriteUInt32(span, rec + 4, (uint)curData);
            SfntBinaryHelpers.WriteUInt32(span, rec + 8, (uint)e.comp.Length);
            SfntBinaryHelpers.WriteUInt32(span, rec + 12, (uint)e.orig.Length);
            SfntBinaryHelpers.WriteUInt32(span, rec + 16, e.checksum);

            Buffer.BlockCopy(e.comp, 0, woff, curData, e.comp.Length);
            curData += (e.comp.Length + 3) & ~3;
        }

        return woff;
    }

    /// <summary>
    /// Decodes a WOFF 1.0 payload into standard SFNT bytes.
    /// </summary>
    public static byte[] DecodeWoff1(byte[] woff)
    {
        ArgumentNullException.ThrowIfNull(woff);
        if (woff.Length < 44)
        {
            throw new InvalidDataException("WOFF 1.0 header truncated.");
        }

        uint flavor = SfntBinaryHelpers.ReadUInt32(woff, 4);
        ushort numTables = SfntBinaryHelpers.ReadUInt16(woff, 12);
        if (44L + numTables * 20L > woff.Length)
        {
            throw new InvalidDataException("WOFF 1.0 table directory truncated.");
        }

        long totalDecompressed = 0;
        var tables = new Dictionary<string, byte[]>(numTables, StringComparer.Ordinal);
        for (int i = 0; i < numTables; i++)
        {
            int rec = 44 + i * 20;
            string tag = SfntBinaryHelpers.ReadTag(woff, rec);
            uint offsetU = SfntBinaryHelpers.ReadUInt32(woff, rec + 4);
            uint compLengthU = SfntBinaryHelpers.ReadUInt32(woff, rec + 8);
            uint origLengthU = SfntBinaryHelpers.ReadUInt32(woff, rec + 12);

            if ((ulong)offsetU + compLengthU > (ulong)woff.Length)
            {
                throw new InvalidDataException($"WOFF 1.0 table '{tag}' out of bounds.");
            }
            if (origLengthU > MaxDecompressedFontBytes)
            {
                throw new InvalidDataException($"WOFF 1.0 table '{tag}' decompressed length {origLengthU} exceeds limit ({MaxDecompressedFontBytes}).");
            }
            totalDecompressed += origLengthU;
            if (totalDecompressed > MaxDecompressedFontBytes)
            {
                throw new InvalidDataException($"WOFF 1.0 total decompressed size exceeds limit ({MaxDecompressedFontBytes}).");
            }

            int offset = (int)offsetU;
            int compLength = (int)compLengthU;
            int origLength = (int)origLengthU;

            if (compLength < origLength)
            {
                using var src = new MemoryStream(woff, offset, compLength);
                using var zlib = new ZLibStream(src, CompressionMode.Decompress);
                byte[] decoded = ReadStreamBounded(zlib, origLength, $"WOFF 1.0 table '{tag}'");
                if (decoded.Length != origLength)
                {
                    throw new InvalidDataException($"WOFF 1.0 table '{tag}' decompressed length mismatch ({decoded.Length} != {origLength}).");
                }
                tables[tag] = decoded;
            }
            else
            {
                byte[] raw = new byte[origLength];
                Buffer.BlockCopy(woff, offset, raw, 0, Math.Min(compLength, origLength));
                tables[tag] = raw;
            }
        }

        return SfntBinaryHelpers.BuildSfnt(flavor, tables);
    }

    /// <summary>
    /// Decodes a WOFF 2.0 payload (Brotli + transformed <c>glyf</c>/<c>loca</c> &amp; <c>hmtx</c>) into SFNT bytes.
    /// </summary>
    public static byte[] DecodeWoff2(byte[] woff2)
    {
        ArgumentNullException.ThrowIfNull(woff2);
        if (woff2.Length < 48)
        {
            throw new InvalidDataException("WOFF 2.0 header truncated.");
        }

        uint flavor = SfntBinaryHelpers.ReadUInt32(woff2, 4);
        ushort numTables = SfntBinaryHelpers.ReadUInt16(woff2, 12);
        uint totalCompressedSizeU = SfntBinaryHelpers.ReadUInt32(woff2, 20);

        int cursor = 48;
        long totalExpectedBytes = 0;
        var entries = new List<Woff2TableEntry>(numTables);
        for (int i = 0; i < numTables; i++)
        {
            if (cursor >= woff2.Length)
            {
                throw new InvalidDataException("WOFF 2.0 table directory truncated.");
            }
            byte flags = woff2[cursor++];
            int knownIndex = flags & 0x3F;
            int transformVersion = (flags >> 6) & 0x03;

            string tag;
            if (knownIndex == 63)
            {
                if (cursor + 4 > woff2.Length)
                {
                    throw new InvalidDataException("WOFF 2.0 custom table tag truncated.");
                }
                tag = Encoding.ASCII.GetString(woff2, cursor, 4);
                cursor += 4;
            }
            else if (knownIndex < KnownWoff2Tags.Length)
            {
                tag = KnownWoff2Tags[knownIndex];
            }
            else
            {
                throw new InvalidDataException($"Invalid WOFF2 known table index {knownIndex}.");
            }

            uint origLength = ReadUIntBase128(woff2, ref cursor);
            bool hasTransform = (tag is "glyf" or "loca") ? (transformVersion != 3) : (transformVersion != 0);
            uint transformLength = hasTransform ? ReadUIntBase128(woff2, ref cursor) : origLength;

            if (origLength > MaxDecompressedFontBytes || transformLength > MaxDecompressedFontBytes)
            {
                throw new InvalidDataException($"WOFF 2.0 table '{tag}' exceeds maximum allowed size ({MaxDecompressedFontBytes}).");
            }
            if (!(tag == "loca" && hasTransform))
            {
                totalExpectedBytes += hasTransform ? transformLength : origLength;
                if (totalExpectedBytes > MaxDecompressedFontBytes)
                {
                    throw new InvalidDataException($"WOFF 2.0 total table bytes exceed maximum allowed size ({MaxDecompressedFontBytes}).");
                }
            }

            entries.Add(new Woff2TableEntry(tag, transformVersion, hasTransform, (int)origLength, (int)transformLength));
        }

        if ((long)cursor + totalCompressedSizeU > woff2.Length)
        {
            throw new InvalidDataException("WOFF 2.0 compressed stream exceeds file length.");
        }

        byte[] decompressed;
        using (var compressedStream = new MemoryStream(woff2, cursor, (int)totalCompressedSizeU))
        using (var brotli = new BrotliStream(compressedStream, CompressionMode.Decompress))
        {
            decompressed = ReadStreamBounded(brotli, MaxDecompressedFontBytes, "WOFF 2.0 Brotli stream");
        }

        var rawStreams = new Dictionary<string, (Woff2TableEntry entry, byte[] data)>(StringComparer.Ordinal);
        long streamOffset = 0;
        foreach (var entry in entries)
        {
            if (entry.Tag == "loca" && entry.HasTransform)
            {
                rawStreams[entry.Tag] = (entry, []);
                continue;
            }

            int byteLen = entry.HasTransform ? entry.TransformLength : entry.OrigLength;
            if (byteLen < 0 || streamOffset + byteLen > decompressed.Length)
            {
                throw new InvalidDataException($"WOFF 2.0 decompressed stream too short for table '{entry.Tag}'.");
            }

            byte[] slice = new byte[byteLen];
            Buffer.BlockCopy(decompressed, (int)streamOffset, slice, 0, byteLen);
            streamOffset += byteLen;
            rawStreams[entry.Tag] = (entry, slice);
        }

        var tables = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (tag, pair) in rawStreams)
        {
            if (tag is "glyf" or "loca" or "hmtx" && pair.entry.HasTransform)
            {
                continue;
            }
            tables[tag] = pair.data;
        }

        short[]? glyphXMins = null;
        if (rawStreams.TryGetValue("glyf", out var glyfEntry))
        {
            if (glyfEntry.entry.HasTransform)
            {
                var (glyfBytes, locaBytes, indexFormat, xMins) = ReconstructGlyfAndLoca(glyfEntry.data);
                tables["glyf"] = glyfBytes;
                tables["loca"] = locaBytes;
                glyphXMins = xMins;

                if (tables.TryGetValue("head", out byte[]? head) && head.Length >= 52)
                {
                    SfntBinaryHelpers.WriteInt16(head, 50, (short)indexFormat);
                }
            }
            else
            {
                tables["glyf"] = glyfEntry.data;
                if (rawStreams.TryGetValue("loca", out var locaEntry))
                {
                    tables["loca"] = locaEntry.data;
                }
            }
        }

        if (rawStreams.TryGetValue("hmtx", out var hmtxEntry) && hmtxEntry.entry.HasTransform)
        {
            tables["hmtx"] = ReconstructHmtx(hmtxEntry.data, tables, glyphXMins);
        }

        return SfntBinaryHelpers.BuildSfnt(flavor, tables);
    }

    /// <summary>
    /// Wraps a bare CFF (<c>FontFile3</c>) stream into a minimal valid OpenType (<c>OTTO</c>) SFNT container.
    /// </summary>
    public static byte[] WrapBareCffAsOpenType(byte[] cffData)
    {
        ArgumentNullException.ThrowIfNull(cffData);

        ushort numGlyphs = EstimateCffGlyphCount(cffData);
        byte[] head = new byte[54];
        SfntBinaryHelpers.WriteUInt32(head, 0, 0x00010000u);
        SfntBinaryHelpers.WriteUInt32(head, 12, 0x5F0F3CF5u);
        SfntBinaryHelpers.WriteUInt16(head, 18, 1000);
        SfntBinaryHelpers.WriteInt16(head, 40, 1000);
        SfntBinaryHelpers.WriteInt16(head, 42, 1000);

        byte[] hhea = new byte[36];
        SfntBinaryHelpers.WriteUInt32(hhea, 0, 0x00010000u);
        SfntBinaryHelpers.WriteInt16(hhea, 4, 800);
        SfntBinaryHelpers.WriteInt16(hhea, 6, -200);
        SfntBinaryHelpers.WriteUInt16(hhea, 34, numGlyphs);

        byte[] maxp = new byte[6];
        SfntBinaryHelpers.WriteUInt32(maxp, 0, 0x00005000u);
        SfntBinaryHelpers.WriteUInt16(maxp, 4, numGlyphs);

        byte[] hmtx = new byte[numGlyphs * 4];
        for (int i = 0; i < numGlyphs; i++)
        {
            SfntBinaryHelpers.WriteUInt16(hmtx, i * 4, 600);
        }

        byte[] os2 = new byte[78];
        SfntBinaryHelpers.WriteUInt16(os2, 0, 1);
        SfntBinaryHelpers.WriteUInt16(os2, 4, 400);
        SfntBinaryHelpers.WriteUInt16(os2, 6, 5);
        SfntBinaryHelpers.WriteInt16(os2, 68, 800);
        SfntBinaryHelpers.WriteInt16(os2, 70, -200);

        var tables = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["CFF "] = cffData,
            ["head"] = head,
            ["hhea"] = hhea,
            ["maxp"] = maxp,
            ["hmtx"] = hmtx,
            ["OS/2"] = os2,
        };

        return SfntBinaryHelpers.BuildSfnt(MagicOtto, tables);
    }

    private static (byte[] glyf, byte[] loca, int indexFormat, short[] xMins) ReconstructGlyfAndLoca(byte[] transformed)
    {
        if (transformed.Length < 36)
        {
            throw new InvalidDataException("WOFF2 transformed glyf header truncated.");
        }

        ushort numGlyphs = SfntBinaryHelpers.ReadUInt16(transformed, 4);
        ushort indexFormat = SfntBinaryHelpers.ReadUInt16(transformed, 6);

        uint nContourSize = SfntBinaryHelpers.ReadUInt32(transformed, 8);
        uint nPointsSize = SfntBinaryHelpers.ReadUInt32(transformed, 12);
        uint flagSize = SfntBinaryHelpers.ReadUInt32(transformed, 16);
        uint glyphSize = SfntBinaryHelpers.ReadUInt32(transformed, 20);
        uint compositeSize = SfntBinaryHelpers.ReadUInt32(transformed, 24);
        uint bboxSize = SfntBinaryHelpers.ReadUInt32(transformed, 28);
        uint instructionSize = SfntBinaryHelpers.ReadUInt32(transformed, 32);

        long pos = 36;
        ReadOnlySpan<byte> SliceNext(uint len, string name)
        {
            if (pos + len > transformed.Length)
            {
                throw new InvalidDataException($"WOFF2 transformed glyf substream '{name}' exceeds buffer.");
            }
            var s = transformed.AsSpan((int)pos, (int)len);
            pos += len;
            return s;
        }

        var nContourSpan = SliceNext(nContourSize, "nContour");
        var nPointsSpan = SliceNext(nPointsSize, "nPoints");
        var flagSpan = SliceNext(flagSize, "flag");
        var glyphSpan = SliceNext(glyphSize, "glyph");
        var compositeSpan = SliceNext(compositeSize, "composite");
        var bboxSpan = SliceNext(bboxSize, "bbox");
        var instructionSpan = SliceNext(instructionSize, "instruction");

        int nContourPos = 0;
        int nPointsPos = 0;
        int flagPos = 0;
        int glyphPos = 0;
        int compositePos = 0;
        int instructionPos = 0;

        int bitmapLen = (numGlyphs + 7) / 8;
        if (bitmapLen > bboxSpan.Length)
        {
            throw new InvalidDataException("WOFF2 transformed glyf bbox bitmap truncated.");
        }
        int bboxPos = bitmapLen;

        using var glyfOut = new MemoryStream();
        uint[] offsets = new uint[numGlyphs + 1];
        short[] xMins = new short[numGlyphs];

        for (int g = 0; g < numGlyphs; g++)
        {
            if (glyfOut.Position > uint.MaxValue)
            {
                throw new InvalidDataException("WOFF2 reconstructed glyf table exceeds 4 GiB.");
            }
            offsets[g] = (uint)glyfOut.Position;
            if (nContourPos + 2 > nContourSpan.Length)
            {
                throw new InvalidDataException("WOFF2 transformed glyf nContour stream truncated.");
            }
            short nContours = SfntBinaryHelpers.ReadInt16(nContourSpan, nContourPos);
            nContourPos += 2;
            if (nContours < -1)
            {
                throw new InvalidDataException($"WOFF2 invalid glyph contour count {nContours}.");
            }

            bool hasBbox = (bboxSpan[g >> 3] & (0x80 >> (g & 7))) != 0;

            if (nContours == 0)
            {
                if (hasBbox)
                {
                    if (bboxPos + 8 > bboxSpan.Length)
                    {
                        throw new InvalidDataException("WOFF2 transformed glyf empty glyph bbox truncated.");
                    }
                    bboxPos += 8;
                }
                continue;
            }

            if (nContours == -1)
            {
                if (!hasBbox || bboxPos + 8 > bboxSpan.Length)
                {
                    throw new InvalidDataException("WOFF2 composite glyph missing or truncated bbox.");
                }

                short bxMin = SfntBinaryHelpers.ReadInt16(bboxSpan, bboxPos);
                short byMin = SfntBinaryHelpers.ReadInt16(bboxSpan, bboxPos + 2);
                short bxMax = SfntBinaryHelpers.ReadInt16(bboxSpan, bboxPos + 4);
                short byMax = SfntBinaryHelpers.ReadInt16(bboxSpan, bboxPos + 6);
                bboxPos += 8;
                xMins[g] = bxMin;

                WriteInt16Be(glyfOut, -1);
                WriteInt16Be(glyfOut, bxMin);
                WriteInt16Be(glyfOut, byMin);
                WriteInt16Be(glyfOut, bxMax);
                WriteInt16Be(glyfOut, byMax);

                bool haveInstructions = false;
                int componentCount = 0;
                while (true)
                {
                    if (++componentCount > MaxWoff2CompositeComponents)
                    {
                        throw new InvalidDataException("WOFF2 composite glyph exceeds component limit.");
                    }
                    if (compositePos + 4 > compositeSpan.Length)
                    {
                        throw new InvalidDataException("WOFF2 composite glyph stream truncated.");
                    }
                    ushort compFlags = SfntBinaryHelpers.ReadUInt16(compositeSpan, compositePos);
                    compositePos += 2;
                    ushort glyphIndex = SfntBinaryHelpers.ReadUInt16(compositeSpan, compositePos);
                    compositePos += 2;

                    WriteUInt16Be(glyfOut, compFlags);
                    WriteUInt16Be(glyfOut, glyphIndex);

                    int argBytes = (compFlags & 0x0001) != 0 ? 4 : 2;
                    int xformBytes = 0;
                    if ((compFlags & 0x0008) != 0) xformBytes = 2;
                    else if ((compFlags & 0x0040) != 0) xformBytes = 4;
                    else if ((compFlags & 0x0080) != 0) xformBytes = 8;

                    if (compositePos + argBytes + xformBytes > compositeSpan.Length)
                    {
                        throw new InvalidDataException("WOFF2 composite glyph arguments truncated.");
                    }
                    glyfOut.Write(compositeSpan.Slice(compositePos, argBytes + xformBytes));
                    compositePos += argBytes + xformBytes;

                    if ((compFlags & 0x0100) != 0) haveInstructions = true;
                    if ((compFlags & 0x0020) == 0) break;
                }

                if (haveInstructions)
                {
                    int instrLen = Read255UInt16(glyphSpan, ref glyphPos);
                    if (instructionPos + instrLen > instructionSpan.Length)
                    {
                        throw new InvalidDataException("WOFF2 composite glyph instructions truncated.");
                    }
                    WriteUInt16Be(glyfOut, (ushort)instrLen);
                    glyfOut.Write(instructionSpan.Slice(instructionPos, instrLen));
                    instructionPos += instrLen;
                }

                PadGlyfEntry(glyfOut);
                continue;
            }

            ushort[] endPts = new ushort[nContours];
            int totalPoints = 0;
            for (int c = 0; c < nContours; c++)
            {
                int count = Read255UInt16(nPointsSpan, ref nPointsPos);
                if (count <= 0 || totalPoints + count > MaxWoff2GlyphPoints)
                {
                    throw new InvalidDataException($"WOFF2 glyph point count exceeds limit ({MaxWoff2GlyphPoints}) or is non-positive.");
                }
                totalPoints += count;
                endPts[c] = (ushort)(totalPoints - 1);
            }

            int[] xs = new int[totalPoints];
            int[] ys = new int[totalPoints];
            bool[] onCurve = new bool[totalPoints];

            int curX = 0;
            int curY = 0;
            int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;

            for (int p = 0; p < totalPoints; p++)
            {
                if (flagPos >= flagSpan.Length)
                {
                    throw new InvalidDataException("WOFF2 transformed glyf flag stream truncated.");
                }
                byte rawFlag = flagSpan[flagPos++];
                onCurve[p] = (rawFlag & 0x80) == 0;
                int flag = rawFlag & 0x7F;
                var (dx, dy) = DecodeTriplet(flag, glyphSpan, ref glyphPos);
                curX += dx;
                curY += dy;
                xs[p] = curX;
                ys[p] = curY;

                if (curX < minX) minX = curX;
                if (curX > maxX) maxX = curX;
                if (curY < minY) minY = curY;
                if (curY > maxY) maxY = curY;
            }

            if (totalPoints == 0)
            {
                minX = minY = maxX = maxY = 0;
            }

            short gxMin = (short)minX, gyMin = (short)minY, gxMax = (short)maxX, gyMax = (short)maxY;
            if (hasBbox)
            {
                if (bboxPos + 8 > bboxSpan.Length)
                {
                    throw new InvalidDataException("WOFF2 transformed glyf simple glyph bbox truncated.");
                }
                gxMin = SfntBinaryHelpers.ReadInt16(bboxSpan, bboxPos);
                gyMin = SfntBinaryHelpers.ReadInt16(bboxSpan, bboxPos + 2);
                gxMax = SfntBinaryHelpers.ReadInt16(bboxSpan, bboxPos + 4);
                gyMax = SfntBinaryHelpers.ReadInt16(bboxSpan, bboxPos + 6);
                bboxPos += 8;
            }
            xMins[g] = gxMin;

            int simpleInstrLen = Read255UInt16(glyphSpan, ref glyphPos);

            WriteInt16Be(glyfOut, nContours);
            WriteInt16Be(glyfOut, gxMin);
            WriteInt16Be(glyfOut, gyMin);
            WriteInt16Be(glyfOut, gxMax);
            WriteInt16Be(glyfOut, gyMax);

            foreach (ushort ep in endPts)
            {
                WriteUInt16Be(glyfOut, ep);
            }

            WriteUInt16Be(glyfOut, (ushort)simpleInstrLen);
            if (simpleInstrLen > 0)
            {
                if (instructionPos + simpleInstrLen > instructionSpan.Length)
                {
                    throw new InvalidDataException("WOFF2 simple glyph instructions truncated.");
                }
                glyfOut.Write(instructionSpan.Slice(instructionPos, simpleInstrLen));
                instructionPos += simpleInstrLen;
            }

            int prevX = 0;
            int prevY = 0;
            for (int p = 0; p < totalPoints; p++)
            {
                int dx = xs[p] - prevX;
                int dy = ys[p] - prevY;
                prevX = xs[p];
                prevY = ys[p];

                byte ttFlag = (byte)(onCurve[p] ? 0x01 : 0x00);
                if (dx == 0) ttFlag |= 0x10;
                if (dy == 0) ttFlag |= 0x20;
                glyfOut.WriteByte(ttFlag);
            }

            prevX = 0;
            for (int p = 0; p < totalPoints; p++)
            {
                int dx = xs[p] - prevX;
                prevX = xs[p];
                if (dx != 0)
                {
                    WriteInt16Be(glyfOut, (short)dx);
                }
            }

            prevY = 0;
            for (int p = 0; p < totalPoints; p++)
            {
                int dy = ys[p] - prevY;
                prevY = ys[p];
                if (dy != 0)
                {
                    WriteInt16Be(glyfOut, (short)dy);
                }
            }

            PadGlyfEntry(glyfOut);
        }

        offsets[numGlyphs] = (uint)glyfOut.Position;

        byte[] locaBytes;
        if (indexFormat == 0)
        {
            locaBytes = new byte[(numGlyphs + 1) * 2];
            for (int i = 0; i <= numGlyphs; i++)
            {
                SfntBinaryHelpers.WriteUInt16(locaBytes, i * 2, (ushort)(offsets[i] >> 1));
            }
        }
        else
        {
            locaBytes = new byte[(numGlyphs + 1) * 4];
            for (int i = 0; i <= numGlyphs; i++)
            {
                SfntBinaryHelpers.WriteUInt32(locaBytes, i * 4, offsets[i]);
            }
        }

        return (glyfOut.ToArray(), locaBytes, indexFormat, xMins);
    }

    private static byte ReadStreamByte(ReadOnlySpan<byte> span, ref int pos, string context)
    {
        if ((uint)pos >= (uint)span.Length)
        {
            throw new InvalidDataException($"Unexpected end of {context}.");
        }
        return span[pos++];
    }

    private static byte[] ReadStreamBounded(Stream stream, int maxBytes, string context)
    {
        byte[] chunk = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            using var output = new MemoryStream();
            long total = 0;
            while (true)
            {
                int read;
                try
                {
                    read = stream.Read(chunk, 0, chunk.Length);
                }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidDataException($"{context} is corrupted.", ex);
                }
                if (read == 0)
                {
                    break;
                }
                total += read;
                if (total > maxBytes)
                {
                    throw new InvalidDataException($"{context} exceeded maximum allowed decompressed size ({maxBytes} bytes).");
                }
                output.Write(chunk, 0, read);
            }
            return output.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static (int dx, int dy) DecodeTriplet(int flag, ReadOnlySpan<byte> glyphSpan, ref int pos)
    {
        static int WithSign(int f, int absVal) => (f & 1) != 0 ? absVal : -absVal;

        if (flag < 10)
        {
            byte b0 = ReadStreamByte(glyphSpan, ref pos, "WOFF2 triplet stream");
            int dy = WithSign(flag, ((flag & 14) << 7) + b0);
            return (0, dy);
        }

        if (flag < 20)
        {
            byte b0 = ReadStreamByte(glyphSpan, ref pos, "WOFF2 triplet stream");
            int dx = WithSign(flag, (((flag - 10) & 14) << 7) + b0);
            return (dx, 0);
        }

        if (flag < 84)
        {
            int f = flag - 20;
            byte b0 = ReadStreamByte(glyphSpan, ref pos, "WOFF2 triplet stream");
            int dx = WithSign(flag, 1 + (f & 0x30) + (b0 >> 4));
            int dy = WithSign(flag >> 1, 1 + ((f & 0x0C) << 2) + (b0 & 0x0F));
            return (dx, dy);
        }

        if (flag < 120)
        {
            int f = flag - 84;
            byte b0 = ReadStreamByte(glyphSpan, ref pos, "WOFF2 triplet stream");
            byte b1 = ReadStreamByte(glyphSpan, ref pos, "WOFF2 triplet stream");
            int dx = WithSign(flag, 1 + ((f / 12) << 8) + b0);
            int dy = WithSign(flag >> 1, 1 + (((f % 12) >> 2) << 8) + b1);
            return (dx, dy);
        }

        if (flag < 124)
        {
            byte b0 = ReadStreamByte(glyphSpan, ref pos, "WOFF2 triplet stream");
            byte b1 = ReadStreamByte(glyphSpan, ref pos, "WOFF2 triplet stream");
            byte b2 = ReadStreamByte(glyphSpan, ref pos, "WOFF2 triplet stream");
            int dx = WithSign(flag, 1 + (b0 << 4) + (b1 >> 4));
            int dy = WithSign(flag >> 1, 1 + ((b1 & 0x0F) << 8) + b2);
            return (dx, dy);
        }

        {
            byte b0 = ReadStreamByte(glyphSpan, ref pos, "WOFF2 triplet stream");
            byte b1 = ReadStreamByte(glyphSpan, ref pos, "WOFF2 triplet stream");
            byte b2 = ReadStreamByte(glyphSpan, ref pos, "WOFF2 triplet stream");
            byte b3 = ReadStreamByte(glyphSpan, ref pos, "WOFF2 triplet stream");
            int dx = WithSign(flag, (b0 << 8) + b1);
            int dy = WithSign(flag >> 1, (b2 << 8) + b3);
            return (dx, dy);
        }
    }

    private static byte[] ReconstructHmtx(byte[] transformed, Dictionary<string, byte[]> tables, short[]? glyphXMins)
    {
        if (transformed.Length < 1) return transformed;
        byte flags = transformed[0];
        bool hasLsb = (flags & 0x01) == 0;
        bool hasLeftSideBearingTail = (flags & 0x02) == 0;

        ushort numGlyphs = tables.TryGetValue("maxp", out byte[]? maxp) && maxp.Length >= 6
            ? SfntBinaryHelpers.ReadUInt16(maxp, 4)
            : (ushort)0;
        ushort numberOfHMetrics = tables.TryGetValue("hhea", out byte[]? hhea) && hhea.Length >= 36
            ? SfntBinaryHelpers.ReadUInt16(hhea, 34)
            : (ushort)0;

        if (numGlyphs == 0 || numberOfHMetrics == 0)
        {
            return transformed;
        }
        if (numGlyphs < numberOfHMetrics)
        {
            throw new InvalidDataException($"WOFF2 invalid hmtx metadata: numGlyphs ({numGlyphs}) < numberOfHMetrics ({numberOfHMetrics}).");
        }

        int pos = 1;
        ushort[] advances = new ushort[numberOfHMetrics];
        if (pos + numberOfHMetrics * 2 > transformed.Length)
        {
            throw new InvalidDataException("WOFF2 transformed hmtx advances truncated.");
        }
        for (int i = 0; i < numberOfHMetrics; i++)
        {
            advances[i] = SfntBinaryHelpers.ReadUInt16(transformed, pos);
            pos += 2;
        }

        short[] lsbs = new short[numGlyphs];
        if (hasLsb)
        {
            if (pos + numberOfHMetrics * 2 > transformed.Length)
            {
                throw new InvalidDataException("WOFF2 transformed hmtx LSBs truncated.");
            }
            for (int i = 0; i < numberOfHMetrics; i++)
            {
                lsbs[i] = SfntBinaryHelpers.ReadInt16(transformed, pos);
                pos += 2;
            }
        }
        else if (glyphXMins is not null)
        {
            for (int i = 0; i < Math.Min(numberOfHMetrics, glyphXMins.Length); i++)
            {
                lsbs[i] = glyphXMins[i];
            }
        }

        if (hasLeftSideBearingTail)
        {
            int tailCount = numGlyphs - numberOfHMetrics;
            if (pos + tailCount * 2 > transformed.Length)
            {
                throw new InvalidDataException("WOFF2 transformed hmtx LSB tail truncated.");
            }
            for (int i = numberOfHMetrics; i < numGlyphs; i++)
            {
                lsbs[i] = SfntBinaryHelpers.ReadInt16(transformed, pos);
                pos += 2;
            }
        }
        else if (glyphXMins is not null)
        {
            for (int i = numberOfHMetrics; i < Math.Min(numGlyphs, glyphXMins.Length); i++)
            {
                lsbs[i] = glyphXMins[i];
            }
        }

        int hmtxLen = checked(numberOfHMetrics * 4 + (numGlyphs - numberOfHMetrics) * 2);
        byte[] hmtx = new byte[hmtxLen];
        for (int i = 0; i < numberOfHMetrics; i++)
        {
            SfntBinaryHelpers.WriteUInt16(hmtx, i * 4, advances[i]);
            SfntBinaryHelpers.WriteInt16(hmtx, i * 4 + 2, lsbs[i]);
        }

        int tailOff = numberOfHMetrics * 4;
        for (int i = numberOfHMetrics; i < numGlyphs; i++)
        {
            SfntBinaryHelpers.WriteInt16(hmtx, tailOff + (i - numberOfHMetrics) * 2, lsbs[i]);
        }

        return hmtx;
    }

    private static uint ReadUIntBase128(byte[] data, ref int offset)
    {
        uint accum = 0;
        for (int i = 0; i < 5; i++)
        {
            if ((uint)offset >= (uint)data.Length)
            {
                throw new InvalidDataException("Truncated UIntBase128 in WOFF2.");
            }
            byte b = data[offset++];
            if (i == 0 && b == 0x80)
            {
                throw new InvalidDataException("Invalid UIntBase128 leading zero in WOFF2.");
            }
            if ((accum & 0xFE000000u) != 0)
            {
                throw new InvalidDataException("UIntBase128 overflow in WOFF2.");
            }
            accum = (accum << 7) | (uint)(b & 0x7F);
            if ((b & 0x80) == 0)
            {
                return accum;
            }
        }
        throw new InvalidDataException("UIntBase128 exceeds 5 bytes.");
    }

    private static int Read255UInt16(ReadOnlySpan<byte> data, ref int pos)
    {
        byte code = ReadStreamByte(data, ref pos, "WOFF2 255UInt16");
        if (code == 253)
        {
            if (pos + 2 > data.Length)
            {
                throw new InvalidDataException("Truncated WOFF2 255UInt16 value.");
            }
            ushort val = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            pos += 2;
            return val;
        }
        if (code == 255)
        {
            return 253 + ReadStreamByte(data, ref pos, "WOFF2 255UInt16");
        }
        if (code == 254)
        {
            return 506 + ReadStreamByte(data, ref pos, "WOFF2 255UInt16");
        }
        return code;
    }

    private static void PadGlyfEntry(MemoryStream ms)
    {
        while ((ms.Position & 3) != 0)
        {
            ms.WriteByte(0);
        }
    }

    private static void WriteInt16Be(Stream stream, short value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteInt16BigEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteUInt16Be(Stream stream, ushort value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buf, value);
        stream.Write(buf);
    }

    private static bool IsBareCff(byte[] bytes) =>
        bytes.Length >= 8 && bytes[0] == 1 && bytes[1] == 0 && bytes[2] >= 4 && bytes[3] is >= 1 and <= 4;

    private static ushort EstimateCffGlyphCount(byte[] cff)
    {
        try
        {
            int hdrSize = cff[2];
            int pos = hdrSize;
            for (int idx = 0; idx < 3 && pos + 3 < cff.Length; idx++)
            {
                ushort count = SfntBinaryHelpers.ReadUInt16(cff, pos);
                pos += 2;
                if (count == 0) continue;
                byte offSize = cff[pos++];
                if (offSize is < 1 or > 4) return 256;
                int lastOffPos = pos + count * offSize;
                if (lastOffPos + offSize > cff.Length) return 256;
                uint lastOff = ReadOffset(cff, lastOffPos, offSize);
                pos = pos + (count + 1) * offSize + (int)lastOff - 1;
            }
        }
        catch
        {
            // Ignore malformed CFF offsets
        }

        return 256;
    }

    private static uint ReadOffset(byte[] data, int pos, int size)
    {
        uint val = 0;
        for (int i = 0; i < size; i++)
        {
            val = (val << 8) | data[pos + i];
        }
        return val;
    }

    private readonly record struct Woff2TableEntry(
        string Tag,
        int TransformVersion,
        bool HasTransform,
        int OrigLength,
        int TransformLength);
}

internal static class SfntBinaryHelpers
{
    public static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));

    public static short ReadInt16(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadInt16BigEndian(data.Slice(offset, 2));

    public static uint ReadUInt32(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));

    public static void WriteUInt16(Span<byte> dest, int offset, ushort value) =>
        BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(offset, 2), value);

    public static void WriteInt16(Span<byte> dest, int offset, short value) =>
        BinaryPrimitives.WriteInt16BigEndian(dest.Slice(offset, 2), value);

    public static void WriteUInt32(Span<byte> dest, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(offset, 4), value);

    public static string ReadTag(ReadOnlySpan<byte> data, int offset) =>
        Encoding.ASCII.GetString(data.Slice(offset, 4));

    public static uint ComputeTableChecksum(ReadOnlySpan<byte> tableBytes)
    {
        uint sum = 0;
        int fullWords = tableBytes.Length / 4;
        for (int i = 0; i < fullWords; i++)
        {
            sum += BinaryPrimitives.ReadUInt32BigEndian(tableBytes.Slice(i * 4, 4));
        }

        int remainder = tableBytes.Length & 3;
        if (remainder > 0)
        {
            Span<byte> tail = stackalloc byte[4];
            tail.Clear();
            tableBytes.Slice(fullWords * 4, remainder).CopyTo(tail);
            sum += BinaryPrimitives.ReadUInt32BigEndian(tail);
        }

        return sum;
    }

    public static (ushort searchRange, ushort entrySelector, ushort rangeShift) ComputeSearchParams(int numTables)
    {
        int maxPower2 = 1;
        ushort entrySelector = 0;
        while ((maxPower2 << 1) <= numTables)
        {
            maxPower2 <<= 1;
            entrySelector++;
        }

        ushort searchRange = (ushort)(maxPower2 * 16);
        ushort rangeShift = (ushort)(numTables * 16 - searchRange);
        return (searchRange, entrySelector, rangeShift);
    }

    public static byte[] BuildSfnt(uint sfntVersion, IReadOnlyDictionary<string, byte[]> tables)
    {
        var sortedTags = tables.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray();
        int numTables = sortedTags.Length;
        int headerSize = 12 + numTables * 16;

        int totalSize = headerSize;
        foreach (string tag in sortedTags)
        {
            int len = tables[tag].Length;
            totalSize += (len + 3) & ~3;
        }

        byte[] result = new byte[totalSize];
        Span<byte> span = result;

        WriteUInt32(span, 0, sfntVersion);
        WriteUInt16(span, 4, (ushort)numTables);
        var (searchRange, entrySelector, rangeShift) = ComputeSearchParams(numTables);
        WriteUInt16(span, 6, searchRange);
        WriteUInt16(span, 8, entrySelector);
        WriteUInt16(span, 10, rangeShift);

        int headOffset = -1;
        int currentOffset = headerSize;

        for (int i = 0; i < numTables; i++)
        {
            string tag = sortedTags[i];
            byte[] rawTable = tables[tag];
            byte[] tableData = (byte[])rawTable.Clone();

            if (tag == "head" && tableData.Length >= 12)
            {
                Array.Clear(tableData, 8, 4);
                headOffset = currentOffset;
            }

            uint checksum = ComputeTableChecksum(tableData);
            Buffer.BlockCopy(tableData, 0, result, currentOffset, tableData.Length);

            int recOffset = 12 + i * 16;
            Encoding.ASCII.GetBytes(tag.PadRight(4).AsSpan(0, 4), span.Slice(recOffset, 4));
            WriteUInt32(span, recOffset + 4, checksum);
            WriteUInt32(span, recOffset + 8, (uint)currentOffset);
            WriteUInt32(span, recOffset + 12, (uint)tableData.Length);

            currentOffset += (tableData.Length + 3) & ~3;
        }

        if (headOffset >= 0)
        {
            uint wholeChecksum = ComputeTableChecksum(result);
            uint checkSumAdjustment = unchecked(0xB1B0AFBAu - wholeChecksum);
            WriteUInt32(span, headOffset + 8, checkSumAdjustment);
        }

        return result;
    }
}
