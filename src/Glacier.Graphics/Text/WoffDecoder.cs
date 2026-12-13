namespace Glacier.Graphics.Text;

using System;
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
        uint flavor = SfntBinaryHelpers.ReadUInt32(sfnt, 0);
        ushort numTables = SfntBinaryHelpers.ReadUInt16(sfnt, 4);

        var entries = new List<(string tag, byte[] orig, byte[] comp, uint checksum)>(numTables);
        int sfntSize = 12 + numTables * 16;

        for (int i = 0; i < numTables; i++)
        {
            int rec = 12 + i * 16;
            string tag = SfntBinaryHelpers.ReadTag(sfnt, rec);
            uint checksum = SfntBinaryHelpers.ReadUInt32(sfnt, rec + 4);
            int offset = (int)SfntBinaryHelpers.ReadUInt32(sfnt, rec + 8);
            int length = (int)SfntBinaryHelpers.ReadUInt32(sfnt, rec + 12);

            byte[] orig = new byte[length];
            Buffer.BlockCopy(sfnt, offset, orig, 0, length);
            sfntSize += (length + 3) & ~3;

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
        if (44 + numTables * 20 > woff.Length)
        {
            throw new InvalidDataException("WOFF 1.0 table directory truncated.");
        }

        var tables = new Dictionary<string, byte[]>(numTables, StringComparer.Ordinal);
        for (int i = 0; i < numTables; i++)
        {
            int rec = 44 + i * 20;
            string tag = SfntBinaryHelpers.ReadTag(woff, rec);
            int offset = (int)SfntBinaryHelpers.ReadUInt32(woff, rec + 4);
            int compLength = (int)SfntBinaryHelpers.ReadUInt32(woff, rec + 8);
            int origLength = (int)SfntBinaryHelpers.ReadUInt32(woff, rec + 12);

            if (offset < 0 || compLength < 0 || offset + compLength > woff.Length)
            {
                throw new InvalidDataException($"WOFF 1.0 table '{tag}' out of bounds.");
            }

            if (compLength < origLength)
            {
                using var src = new MemoryStream(woff, offset, compLength);
                using var zlib = new ZLibStream(src, CompressionMode.Decompress);
                byte[] decoded = new byte[origLength];
                zlib.ReadExactly(decoded);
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
        int totalCompressedSize = (int)SfntBinaryHelpers.ReadUInt32(woff2, 20);

        int cursor = 48;
        var entries = new List<Woff2TableEntry>(numTables);
        for (int i = 0; i < numTables; i++)
        {
            byte flags = woff2[cursor++];
            int knownIndex = flags & 0x3F;
            int transformVersion = (flags >> 6) & 0x03;

            string tag;
            if (knownIndex == 63)
            {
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

            entries.Add(new Woff2TableEntry(tag, transformVersion, hasTransform, (int)origLength, (int)transformLength));
        }

        if (cursor + totalCompressedSize > woff2.Length)
        {
            throw new InvalidDataException("WOFF 2.0 compressed stream exceeds file length.");
        }

        byte[] decompressed;
        using (var compressedStream = new MemoryStream(woff2, cursor, totalCompressedSize))
        using (var brotli = new BrotliStream(compressedStream, CompressionMode.Decompress))
        using (var output = new MemoryStream())
        {
            brotli.CopyTo(output);
            decompressed = output.ToArray();
        }

        var rawStreams = new Dictionary<string, (Woff2TableEntry entry, byte[] data)>(StringComparer.Ordinal);
        int streamOffset = 0;
        foreach (var entry in entries)
        {
            if (entry.Tag == "loca" && entry.HasTransform)
            {
                rawStreams[entry.Tag] = (entry, []);
                continue;
            }

            int byteLen = entry.HasTransform ? entry.TransformLength : entry.OrigLength;
            if (streamOffset + byteLen > decompressed.Length)
            {
                throw new InvalidDataException($"WOFF 2.0 decompressed stream too short for table '{entry.Tag}'.");
            }

            byte[] slice = new byte[byteLen];
            Buffer.BlockCopy(decompressed, streamOffset, slice, 0, byteLen);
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

        int nContourSize = (int)SfntBinaryHelpers.ReadUInt32(transformed, 8);
        int nPointsSize = (int)SfntBinaryHelpers.ReadUInt32(transformed, 12);
        int flagSize = (int)SfntBinaryHelpers.ReadUInt32(transformed, 16);
        int glyphSize = (int)SfntBinaryHelpers.ReadUInt32(transformed, 20);
        int compositeSize = (int)SfntBinaryHelpers.ReadUInt32(transformed, 24);
        int bboxSize = (int)SfntBinaryHelpers.ReadUInt32(transformed, 28);
        int instructionSize = (int)SfntBinaryHelpers.ReadUInt32(transformed, 32);

        int pos = 36;
        ReadOnlySpan<byte> SliceNext(int len)
        {
            var s = transformed.AsSpan(pos, len);
            pos += len;
            return s;
        }

        var nContourSpan = SliceNext(nContourSize);
        var nPointsSpan = SliceNext(nPointsSize);
        var flagSpan = SliceNext(flagSize);
        var glyphSpan = SliceNext(glyphSize);
        var compositeSpan = SliceNext(compositeSize);
        var bboxSpan = SliceNext(bboxSize);
        var instructionSpan = SliceNext(instructionSize);

        int nContourPos = 0;
        int nPointsPos = 0;
        int flagPos = 0;
        int glyphPos = 0;
        int compositePos = 0;
        int instructionPos = 0;

        int bitmapLen = (numGlyphs + 7) / 8;
        int bboxPos = bitmapLen;

        using var glyfOut = new MemoryStream();
        uint[] offsets = new uint[numGlyphs + 1];
        short[] xMins = new short[numGlyphs];

        for (int g = 0; g < numGlyphs; g++)
        {
            offsets[g] = (uint)glyfOut.Position;
            short nContours = SfntBinaryHelpers.ReadInt16(nContourSpan, nContourPos);
            nContourPos += 2;

            bool hasBbox = (bboxSpan[g >> 3] & (0x80 >> (g & 7))) != 0;

            if (nContours == 0)
            {
                if (hasBbox) bboxPos += 8;
                continue;
            }

            if (nContours == -1)
            {
                if (!hasBbox)
                {
                    throw new InvalidDataException("WOFF2 composite glyph missing bbox.");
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
                while (true)
                {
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

                    glyfOut.Write(compositeSpan.Slice(compositePos, argBytes + xformBytes));
                    compositePos += argBytes + xformBytes;

                    if ((compFlags & 0x0100) != 0) haveInstructions = true;
                    if ((compFlags & 0x0020) == 0) break;
                }

                if (haveInstructions)
                {
                    int instrLen = Read255UInt16(glyphSpan, ref glyphPos);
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

    private static (int dx, int dy) DecodeTriplet(int flag, ReadOnlySpan<byte> glyphSpan, ref int pos)
    {
        static int WithSign(int f, int absVal) => (f & 1) != 0 ? absVal : -absVal;

        if (flag < 10)
        {
            byte b0 = glyphSpan[pos++];
            int dy = WithSign(flag, ((flag & 14) << 7) + b0);
            return (0, dy);
        }

        if (flag < 20)
        {
            byte b0 = glyphSpan[pos++];
            int dx = WithSign(flag, (((flag - 10) & 14) << 7) + b0);
            return (dx, 0);
        }

        if (flag < 84)
        {
            int f = flag - 20;
            byte b0 = glyphSpan[pos++];
            int dx = WithSign(flag, 1 + (f & 0x30) + (b0 >> 4));
            int dy = WithSign(flag >> 1, 1 + ((f & 0x0C) << 2) + (b0 & 0x0F));
            return (dx, dy);
        }

        if (flag < 120)
        {
            int f = flag - 84;
            byte b0 = glyphSpan[pos++];
            byte b1 = glyphSpan[pos++];
            int dx = WithSign(flag, 1 + ((f / 12) << 8) + b0);
            int dy = WithSign(flag >> 1, 1 + (((f % 12) >> 2) << 8) + b1);
            return (dx, dy);
        }

        if (flag < 124)
        {
            byte b0 = glyphSpan[pos++];
            byte b1 = glyphSpan[pos++];
            byte b2 = glyphSpan[pos++];
            int dx = WithSign(flag, 1 + (b0 << 4) + (b1 >> 4));
            int dy = WithSign(flag >> 1, 1 + ((b1 & 0x0F) << 8) + b2);
            return (dx, dy);
        }

        {
            byte b0 = glyphSpan[pos++];
            byte b1 = glyphSpan[pos++];
            byte b2 = glyphSpan[pos++];
            byte b3 = glyphSpan[pos++];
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

        int pos = 1;
        ushort[] advances = new ushort[numberOfHMetrics];
        for (int i = 0; i < numberOfHMetrics; i++)
        {
            advances[i] = SfntBinaryHelpers.ReadUInt16(transformed, pos);
            pos += 2;
        }

        short[] lsbs = new short[numGlyphs];
        if (hasLsb)
        {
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

        byte[] hmtx = new byte[numberOfHMetrics * 4 + (numGlyphs - numberOfHMetrics) * 2];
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
        byte code = data[pos++];
        if (code == 253)
        {
            ushort val = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            pos += 2;
            return val;
        }
        if (code == 255)
        {
            return 253 + data[pos++];
        }
        if (code == 254)
        {
            return 506 + data[pos++];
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
