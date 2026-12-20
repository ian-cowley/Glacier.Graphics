namespace Glacier.Graphics.Tests;

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using Glacier.Graphics.Codecs.Jpeg;
using Glacier.Graphics.Codecs.Png;
using Glacier.Graphics.Codecs.Webp;
using Glacier.Graphics.Text;
using Xunit;

/// <summary>
/// Deterministic regression suite committing the PNG, JPEG, WebP, WOFF1, and WOFF2 adversarial fuzz
/// payloads from the Phase 1 parser audit (plus a valid-CRC PNG IHDR bomb test).
/// </summary>
public sealed class FuzzCorpusRegressionTests
{
    private static byte[] BuildPngIhdrBomb(bool validCrc)
    {
        byte[] buf = new byte[33];
        byte[] sig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        sig.CopyTo(buf, 0);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), 13);
        "IHDR"u8.CopyTo(buf.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(16, 4), 65535);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(20, 4), 65535);
        buf[24] = 8; // bit depth
        buf[25] = 6; // RGBA
        if (validCrc)
        {
            uint crc = ComputeIeeeCrc32(buf.AsSpan(12, 17));
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(29, 4), crc);
        }
        return buf;
    }

    private static uint ComputeIeeeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : (crc >> 1);
            }
        }
        return ~crc;
    }

    [Fact]
    public void Png_Ihdr65535x65535ZeroCrc_ThrowsInvalidDataException()
    {
        byte[] buf = BuildPngIhdrBomb(validCrc: false);
        Assert.Throws<InvalidDataException>(() => PngDecoder.Decode(buf));
    }

    [Fact]
    public void Png_Ihdr65535x65535ValidCrc_ThrowsInvalidDataExceptionBeforeAllocation()
    {
        byte[] buf = BuildPngIhdrBomb(validCrc: true);

        var sw = Stopwatch.StartNew();
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PngDecoder.Decode(buf));
        sw.Stop();

        Assert.Contains("exceed maximum supported pixel count", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(sw.ElapsedMilliseconds < 4000, $"PNG bomb rejection took {sw.ElapsedMilliseconds} ms (limit 4000 ms).");
    }

    [Fact]
    public void Jpeg_Sof0Dimensions65535x65535_ThrowsInvalidDataExceptionImmediately()
    {
        byte[] buf =
        {
            0xFF, 0xD8, // SOI
            0xFF, 0xC0, 0x00, 0x11, 0x08,
            0xFF, 0xFF, // H=65535
            0xFF, 0xFF, // W=65535
            0x03, 0x01, 0x11, 0x00, 0x02, 0x11, 0x00, 0x03, 0x11, 0x00,
            0xFF, 0xD9
        };

        var sw = Stopwatch.StartNew();
        Assert.Throws<InvalidDataException>(() => JpegDecoder.Decode(buf));
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 4000, $"JPEG bomb rejection took {sw.ElapsedMilliseconds} ms (limit 4000 ms).");
    }

    [Fact]
    public void Webp_TruncatedVp8lWithIntMaxChunkLength_RejectsCleanly()
    {
        byte[] buf = new byte[20];
        "RIFF"u8.CopyTo(buf.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 0x7FFFFFFFu);
        "WEBP"u8.CopyTo(buf.AsSpan(8, 4));
        "VP8L"u8.CopyTo(buf.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), 0x7FFFFFFFu);

        Exception? ex = Record.Exception(() => WebpDecoder.Decode(buf));
        Assert.NotNull(ex);
        Assert.True(ex is FormatException or InvalidDataException, $"Expected FormatException or InvalidDataException, got {ex.GetType().Name}.");
    }

    [Fact]
    public void Woff1_200MiBZlibOrigLength_ThrowsInvalidDataException()
    {
        byte[] raw = new byte[2 * 1024 * 1024];
        byte[] comp;
        using (var zms = new MemoryStream())
        {
            using (var zs = new ZLibStream(zms, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                zs.Write(raw);
            }
            comp = zms.ToArray();
        }

        byte[] woff = new byte[44 + 20 + comp.Length];
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(0, 4), 0x774F4646u); // 'wOFF'
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(4, 4), 0x00010000u); // flavor
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(8, 4), (uint)woff.Length);
        BinaryPrimitives.WriteUInt16BigEndian(woff.AsSpan(12, 2), 1);         // numTables
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(16, 4), 200u * 1024 * 1024);
        Encoding.ASCII.GetBytes("head").CopyTo(woff, 44);
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(48, 4), 64);
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(52, 4), (uint)comp.Length);
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(56, 4), 200u * 1024 * 1024);
        comp.CopyTo(woff, 64);

        Assert.Throws<InvalidDataException>(() => WoffDecoder.DecodeWoff1(woff));
    }

    [Fact]
    public void Woff2_InvalidLeadingZeroUIntBase128With200MiBSfnt_ThrowsInvalidDataException()
    {
        byte[] raw = new byte[2 * 1024 * 1024];
        byte[] comp;
        using (var bms = new MemoryStream())
        {
            using (var bs = new BrotliStream(bms, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                bs.Write(raw);
            }
            comp = bms.ToArray();
        }

        byte[] woff2 = new byte[48 + 4 + comp.Length];
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(0, 4), 0x774F4632u); // 'wOF2'
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(4, 4), 0x00010000u); // flavor
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(8, 4), (uint)woff2.Length);
        BinaryPrimitives.WriteUInt16BigEndian(woff2.AsSpan(12, 2), 1);         // numTables
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(16, 4), 200u * 1024 * 1024);
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(20, 4), (uint)comp.Length);
        woff2[48] = 0x06; // 'head' known tag index 6
        woff2[49] = 0x80; // invalid UIntBase128 leading zero
        woff2[50] = 0x80;
        woff2[51] = 0x01;
        comp.CopyTo(woff2, 52);

        Assert.Throws<InvalidDataException>(() => WoffDecoder.DecodeWoff2(woff2));
    }

    [Fact]
    public void Woff2_CorruptBrotliPayload_ThrowsInvalidDataExceptionNotInvalidOperationException()
    {
        // Regression from SharpFuzz/libFuzzer: BrotliStream threw InvalidOperationException on corrupt payload.
        byte[] payload = Convert.FromBase64String(
            "d09GJzIAAAA0AAEAAAAAAEAAAAAAAAAOKgABAAAAAAAAAAAAAAAAAQAAAP////8AgAEAAAAAAP////8AgIABBgAAAA==");

        Assert.Throws<InvalidDataException>(() => WoffDecoder.DecodeWoff2(payload));
    }
}
