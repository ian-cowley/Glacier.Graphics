namespace Glacier.Graphics.Tests;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Glacier.Graphics.Text;
using Xunit;

public class WoffAndAdobeGlyphListTests
{
    private const string CourierFontPath = @"C:\Windows\Fonts\cour.ttf";

    [Theory]
    [InlineData("A", "A")]
    [InlineData("period", ".")]
    [InlineData("space", " ")]
    [InlineData("uni0041", "A")]
    [InlineData("uni0041_uni0042", "AB")]
    [InlineData("u00E9", "é")]
    [InlineData("f_i", "fi")]
    [InlineData("A.sc", "A")]
    [InlineData("eng", "ŋ")]
    public void AdobeGlyphList_ResolvesKnownAndPatternNames(string glyphName, string expected)
    {
        Assert.True(AdobeGlyphList.TryResolve(glyphName, out string actual));
        Assert.Equal(expected, actual);
        Assert.Equal(expected, AdobeGlyphList.ResolveGlyphName(glyphName));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(".notdef")]
    [InlineData(".null")]
    [InlineData("nonmarkingreturn")]
    [InlineData("totally_unknown_glyph_xyz")]
    public void AdobeGlyphList_RejectsUnmappedAndControlNames(string? glyphName)
    {
        Assert.False(AdobeGlyphList.TryResolve(glyphName, out _));
        Assert.Null(AdobeGlyphList.ResolveGlyphName(glyphName));
    }

    [Fact]
    public void WoffDecoder_WrapBareCffAsOpenType_ProducesOttoContainer()
    {
        byte[] fakeCff = [1, 0, 4, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        byte[] otf = WoffDecoder.NormalizeToSfnt(fakeCff);

        Assert.Equal((byte)'O', otf[0]);
        Assert.Equal((byte)'T', otf[1]);
        Assert.Equal((byte)'T', otf[2]);
        Assert.Equal((byte)'O', otf[3]);
    }

    [Fact]
    public void Woff1_EncodeAndDecode_RoundTripsSystemFontAndGlyphOutlines()
    {
        if (!File.Exists(CourierFontPath))
        {
            return;
        }

        byte[] ttf = File.ReadAllBytes(CourierFontPath);
        byte[] woff1 = WoffDecoder.EncodeWoff1(ttf);

        Assert.Equal((byte)'w', woff1[0]);
        Assert.Equal((byte)'O', woff1[1]);
        Assert.Equal((byte)'F', woff1[2]);
        Assert.Equal((byte)'F', woff1[3]);

        byte[] restored = WoffDecoder.NormalizeToSfnt(woff1);
        var origFont = new TrueTypeFont(ttf);
        var restoredFont = new TrueTypeFont(restored);

        Assert.Equal(origFont.UnitsPerEm, restoredFont.UnitsPerEm);
        Assert.Equal(origFont.NumGlyphs, restoredFont.NumGlyphs);

        int gidAOrig = origFont.GetGlyphIndex('A');
        int gidARestored = restoredFont.GetGlyphIndex('A');
        Assert.Equal(gidAOrig, gidARestored);

        RectF bOrig = origFont.GetGlyphPath(gidAOrig).ComputeBounds();
        RectF bRestored = restoredFont.GetGlyphPath(gidARestored).ComputeBounds();
        Assert.Equal(bOrig.Width, bRestored.Width, 2);
        Assert.Equal(bOrig.Height, bRestored.Height, 2);
    }

    [Fact]
    public void Woff2_Decode_ReconstructsGlyfAndLoca_AndRendersIdenticalBounds()
    {
        if (!File.Exists(CourierFontPath))
        {
            return;
        }

        byte[] ttf = File.ReadAllBytes(CourierFontPath);
        byte[] woff2 = BuildMinimalWoff2(ttf);

        Assert.Equal((byte)'w', woff2[0]);
        Assert.Equal((byte)'O', woff2[1]);
        Assert.Equal((byte)'F', woff2[2]);
        Assert.Equal((byte)'2', woff2[3]);

        byte[] decodedSfnt = WoffDecoder.NormalizeToSfnt(woff2);
        var origFont = new TrueTypeFont(ttf);
        var decFont = new TrueTypeFont(decodedSfnt);
        Assert.True(decFont.HasGlyfTable);

        int gidA = decFont.GetGlyphIndex('A');
        int gidE = decFont.GetGlyphIndex('e');
        Assert.NotEqual(0, gidA);
        Assert.NotEqual(0, gidE);

        RectF bOrigA = origFont.GetGlyphPath(gidA).ComputeBounds();
        RectF bDecA = decFont.GetGlyphPath(gidA).ComputeBounds();
        Assert.Equal(bOrigA.Width, bDecA.Width, 1);
        Assert.Equal(bOrigA.Height, bDecA.Height, 1);

        RectF bOrigE = origFont.GetGlyphPath(gidE).ComputeBounds();
        RectF bDecE = decFont.GetGlyphPath(gidE).ComputeBounds();
        Assert.Equal(bOrigE.Width, bDecE.Width, 1);
    }

    private static byte[] BuildMinimalWoff2(byte[] sourceSfnt)
    {
        uint sfntVersion = BinaryPrimitives.ReadUInt32BigEndian(sourceSfnt.AsSpan(0, 4));
        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(sourceSfnt.AsSpan(4, 2));
        var tables = new Dictionary<string, byte[]>(numTables, StringComparer.Ordinal);
        for (int i = 0; i < numTables; i++)
        {
            int rec = 12 + i * 16;
            string tag = Encoding.ASCII.GetString(sourceSfnt, rec, 4);
            int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(sourceSfnt.AsSpan(rec + 8, 4));
            int length = (int)BinaryPrimitives.ReadUInt32BigEndian(sourceSfnt.AsSpan(rec + 12, 4));
            byte[] slice = new byte[length];
            Buffer.BlockCopy(sourceSfnt, offset, slice, 0, length);
            tables[tag] = slice;
        }

        byte[] head = tables["head"];
        byte[] maxp = tables["maxp"];
        byte[] rawGlyf = tables["glyf"];
        byte[] rawLoca = tables["loca"];
        short indexToLocFormat = BinaryPrimitives.ReadInt16BigEndian(head.AsSpan(50, 2));
        ushort numGlyphs = BinaryPrimitives.ReadUInt16BigEndian(maxp.AsSpan(4, 2));

        uint[] origOffsets = new uint[numGlyphs + 1];
        for (int i = 0; i <= numGlyphs; i++)
        {
            origOffsets[i] = indexToLocFormat == 0
                ? (uint)(BinaryPrimitives.ReadUInt16BigEndian(rawLoca.AsSpan(i * 2, 2)) * 2)
                : BinaryPrimitives.ReadUInt32BigEndian(rawLoca.AsSpan(i * 4, 4));
        }

        using var nContourMs = new MemoryStream();
        using var nPointsMs = new MemoryStream();
        using var flagMs = new MemoryStream();
        using var glyphMs = new MemoryStream();
        using var bboxDataMs = new MemoryStream();

        int bitmapLen = (numGlyphs + 7) / 8;
        byte[] bboxBitmap = new byte[bitmapLen];

        for (int g = 0; g < numGlyphs; g++)
        {
            uint start = origOffsets[g];
            uint end = origOffsets[g + 1];
            if (end <= start || start + 10 > rawGlyf.Length)
            {
                WriteInt16Be(nContourMs, 0);
                continue;
            }

            short nContours = BinaryPrimitives.ReadInt16BigEndian(rawGlyf.AsSpan((int)start, 2));
            if (nContours <= 0)
            {
                WriteInt16Be(nContourMs, 0);
                continue;
            }

            short xMin = BinaryPrimitives.ReadInt16BigEndian(rawGlyf.AsSpan((int)start + 2, 2));
            short yMin = BinaryPrimitives.ReadInt16BigEndian(rawGlyf.AsSpan((int)start + 4, 2));
            short xMax = BinaryPrimitives.ReadInt16BigEndian(rawGlyf.AsSpan((int)start + 6, 2));
            short yMax = BinaryPrimitives.ReadInt16BigEndian(rawGlyf.AsSpan((int)start + 8, 2));

            WriteInt16Be(nContourMs, nContours);
            bboxBitmap[g >> 3] |= (byte)(0x80 >> (g & 7));
            WriteInt16Be(bboxDataMs, xMin);
            WriteInt16Be(bboxDataMs, yMin);
            WriteInt16Be(bboxDataMs, xMax);
            WriteInt16Be(bboxDataMs, yMax);

            int pos = (int)start + 10;
            ushort[] endPts = new ushort[nContours];
            for (int c = 0; c < nContours; c++)
            {
                endPts[c] = BinaryPrimitives.ReadUInt16BigEndian(rawGlyf.AsSpan(pos, 2));
                pos += 2;
                int count = c == 0 ? endPts[0] + 1 : endPts[c] - endPts[c - 1];
                Write255UInt16(nPointsMs, count);
            }

            int totalPts = endPts[nContours - 1] + 1;
            ushort instrLen = BinaryPrimitives.ReadUInt16BigEndian(rawGlyf.AsSpan(pos, 2));
            pos += 2 + instrLen;

            byte[] ttFlags = new byte[totalPts];
            for (int p = 0; p < totalPts; p++)
            {
                byte f = rawGlyf[pos++];
                ttFlags[p] = f;
                if ((f & 0x08) != 0)
                {
                    byte rep = rawGlyf[pos++];
                    for (int r = 0; r < rep && p + 1 < totalPts; r++)
                    {
                        ttFlags[++p] = f;
                    }
                }
            }

            int[] dxs = new int[totalPts];
            for (int p = 0; p < totalPts; p++)
            {
                byte f = ttFlags[p];
                if ((f & 0x02) != 0)
                {
                    int mag = rawGlyf[pos++];
                    dxs[p] = (f & 0x10) != 0 ? mag : -mag;
                }
                else if ((f & 0x10) == 0)
                {
                    dxs[p] = BinaryPrimitives.ReadInt16BigEndian(rawGlyf.AsSpan(pos, 2));
                    pos += 2;
                }
            }

            int[] dys = new int[totalPts];
            for (int p = 0; p < totalPts; p++)
            {
                byte f = ttFlags[p];
                if ((f & 0x04) != 0)
                {
                    int mag = rawGlyf[pos++];
                    dys[p] = (f & 0x20) != 0 ? mag : -mag;
                }
                else if ((f & 0x20) == 0)
                {
                    dys[p] = BinaryPrimitives.ReadInt16BigEndian(rawGlyf.AsSpan(pos, 2));
                    pos += 2;
                }
            }

            for (int p = 0; p < totalPts; p++)
            {
                bool onCurve = (ttFlags[p] & 0x01) != 0;
                int dx = dxs[p];
                int dy = dys[p];
                int flagVal = 124 | (dx >= 0 ? 1 : 0) | (dy >= 0 ? 2 : 0);
                if (!onCurve) flagVal |= 0x80;
                flagMs.WriteByte((byte)flagVal);

                WriteUInt16Be(glyphMs, (ushort)Math.Abs(dx));
                WriteUInt16Be(glyphMs, (ushort)Math.Abs(dy));
            }

            Write255UInt16(glyphMs, 0);
        }

        byte[] bboxAll = new byte[bitmapLen + (int)bboxDataMs.Length];
        Buffer.BlockCopy(bboxBitmap, 0, bboxAll, 0, bitmapLen);
        Buffer.BlockCopy(bboxDataMs.ToArray(), 0, bboxAll, bitmapLen, (int)bboxDataMs.Length);

        byte[] nContourArr = nContourMs.ToArray();
        byte[] nPointsArr = nPointsMs.ToArray();
        byte[] flagArr = flagMs.ToArray();
        byte[] glyphArr = glyphMs.ToArray();

        using var transformedGlyf = new MemoryStream();
        WriteUInt32Be(transformedGlyf, 0);
        WriteUInt16Be(transformedGlyf, numGlyphs);
        WriteUInt16Be(transformedGlyf, (ushort)indexToLocFormat);
        WriteUInt32Be(transformedGlyf, (uint)nContourArr.Length);
        WriteUInt32Be(transformedGlyf, (uint)nPointsArr.Length);
        WriteUInt32Be(transformedGlyf, (uint)flagArr.Length);
        WriteUInt32Be(transformedGlyf, (uint)glyphArr.Length);
        WriteUInt32Be(transformedGlyf, 0);
        WriteUInt32Be(transformedGlyf, (uint)bboxAll.Length);
        WriteUInt32Be(transformedGlyf, 0);

        transformedGlyf.Write(nContourArr);
        transformedGlyf.Write(nPointsArr);
        transformedGlyf.Write(flagArr);
        transformedGlyf.Write(glyphArr);
        transformedGlyf.Write(bboxAll);

        byte[] glyfTransformedBytes = transformedGlyf.ToArray();
        var tableOrder = new (string tag, byte knownIdx, byte xformVer, byte[] streamBytes, int origLen)[]
        {
            ("OS/2", 6, 0, tables["OS/2"], tables["OS/2"].Length),
            ("cmap", 0, 0, tables["cmap"], tables["cmap"].Length),
            ("glyf", 10, 0, glyfTransformedBytes, rawGlyf.Length),
            ("head", 1, 0, tables["head"], tables["head"].Length),
            ("hhea", 2, 0, tables["hhea"], tables["hhea"].Length),
            ("hmtx", 3, 0, tables["hmtx"], tables["hmtx"].Length),
            ("loca", 11, 0, [], rawLoca.Length),
            ("maxp", 4, 0, tables["maxp"], tables["maxp"].Length),
            ("name", 5, 0, tables["name"], tables["name"].Length),
            ("post", 7, 0, tables["post"], tables["post"].Length),
        };

        using var dirMs = new MemoryStream();
        using var payloadMs = new MemoryStream();
        foreach (var t in tableOrder)
        {
            byte flags = (byte)(t.knownIdx | (t.xformVer << 6));
            dirMs.WriteByte(flags);
            WriteUIntBase128(dirMs, (uint)t.origLen);
            if (t.tag is "glyf" or "loca")
            {
                WriteUIntBase128(dirMs, (uint)t.streamBytes.Length);
            }
            payloadMs.Write(t.streamBytes);
        }

        byte[] rawPayload = payloadMs.ToArray();
        byte[] compressedPayload;
        using (var compMs = new MemoryStream())
        {
            using (var brotli = new BrotliStream(compMs, CompressionLevel.Optimal, leaveOpen: true))
            {
                brotli.Write(rawPayload, 0, rawPayload.Length);
            }
            compressedPayload = compMs.ToArray();
        }

        byte[] dirBytes = dirMs.ToArray();
        int totalSize = 48 + dirBytes.Length + compressedPayload.Length;
        byte[] woff2 = new byte[totalSize];
        Span<byte> hdr = woff2;

        BinaryPrimitives.WriteUInt32BigEndian(hdr.Slice(0, 4), 0x774F4632u);
        BinaryPrimitives.WriteUInt32BigEndian(hdr.Slice(4, 4), sfntVersion);
        BinaryPrimitives.WriteUInt32BigEndian(hdr.Slice(8, 4), (uint)totalSize);
        BinaryPrimitives.WriteUInt16BigEndian(hdr.Slice(12, 2), (ushort)tableOrder.Length);
        BinaryPrimitives.WriteUInt16BigEndian(hdr.Slice(14, 2), 0);
        BinaryPrimitives.WriteUInt32BigEndian(hdr.Slice(16, 4), (uint)sourceSfnt.Length);
        BinaryPrimitives.WriteUInt32BigEndian(hdr.Slice(20, 4), (uint)compressedPayload.Length);

        Buffer.BlockCopy(dirBytes, 0, woff2, 48, dirBytes.Length);
        Buffer.BlockCopy(compressedPayload, 0, woff2, 48 + dirBytes.Length, compressedPayload.Length);
        return woff2;
    }

    private static void WriteInt16Be(Stream s, short v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteInt16BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteUInt16Be(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteUInt32Be(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        s.Write(b);
    }

    private static void Write255UInt16(Stream s, int val)
    {
        if (val < 253)
        {
            s.WriteByte((byte)val);
        }
        else if (val < 506)
        {
            s.WriteByte(255);
            s.WriteByte((byte)(val - 253));
        }
        else
        {
            s.WriteByte(253);
            WriteUInt16Be(s, (ushort)val);
        }
    }

    private static void WriteUIntBase128(Stream s, uint val)
    {
        Span<byte> buf = stackalloc byte[5];
        int count = 0;
        do
        {
            buf[count++] = (byte)(val & 0x7F);
            val >>= 7;
        }
        while (val > 0);

        for (int i = count - 1; i >= 0; i--)
        {
            byte b = buf[i];
            if (i > 0) b |= 0x80;
            s.WriteByte(b);
        }
    }
}
