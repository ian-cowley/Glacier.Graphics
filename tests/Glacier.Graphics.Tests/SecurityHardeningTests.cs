using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Glacier.Graphics.Codecs.Jpeg;
using Glacier.Graphics.Codecs.Webp;
using Glacier.Graphics.Pdf;
using Glacier.Graphics.Text;
using Glacier.Graphics.Vector;
using Xunit;

namespace Glacier.Graphics.Tests;

public class SecurityHardeningTests
{
    [Fact]
    public void Woff1_HugeOrigLength_ThrowsInvalidDataExceptionWithoutOom()
    {
        byte[] woff = new byte[44 + 20];
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(0, 4), 0x774F4646u); // 'wOFF'
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(4, 4), 0x00010000u); // flavor
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(8, 4), (uint)woff.Length);
        BinaryPrimitives.WriteUInt16BigEndian(woff.AsSpan(12, 2), 1); // numTables

        // Table entry claiming origLength = 0x7FFFFFFF (2 GB)
        Encoding.ASCII.GetBytes("head", woff.AsSpan(44, 4));
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(48, 4), 64); // offset
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(52, 4), 0);  // compLength
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(56, 4), 0x7FFFFFFFu); // origLength

        Assert.Throws<InvalidDataException>(() => WoffDecoder.DecodeWoff1(woff));
    }

    [Fact]
    public void Woff1_OffsetPlusCompLengthOverflow_ThrowsInvalidDataException()
    {
        byte[] woff = new byte[44 + 20];
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(0, 4), 0x774F4646u);
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(4, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(8, 4), (uint)woff.Length);
        BinaryPrimitives.WriteUInt16BigEndian(woff.AsSpan(12, 2), 1);

        Encoding.ASCII.GetBytes("head", woff.AsSpan(44, 4));
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(48, 4), 0xFFFFFFF0u);
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(52, 4), 0x20u);
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(56, 4), 16u);

        Assert.Throws<InvalidDataException>(() => WoffDecoder.DecodeWoff1(woff));
    }

    [Fact]
    public void Woff2_BrotliDecompressionBomb_IsRejected()
    {
        // Compress 65 MiB of zeros into a tiny Brotli stream (~tens of KB)
        using var compMs = new MemoryStream();
        using (var brotli = new BrotliStream(compMs, CompressionLevel.Fastest, leaveOpen: true))
        {
            byte[] zeros = new byte[1024 * 1024];
            for (int i = 0; i < 65; i++)
            {
                brotli.Write(zeros, 0, zeros.Length);
            }
        }
        byte[] compressed = compMs.ToArray();

        // Build minimal WOFF2 header with 1 table ('head', known index 1) declaring small origLength
        byte[] dir = [0x01, 0x01]; // flags=1 ('head'), origLength=1 (UIntBase128)
        byte[] woff2 = new byte[48 + dir.Length + compressed.Length];
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(0, 4), 0x774F4632u); // 'wOF2'
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(4, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(8, 4), (uint)woff2.Length);
        BinaryPrimitives.WriteUInt16BigEndian(woff2.AsSpan(12, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(20, 4), (uint)compressed.Length);
        dir.CopyTo(woff2, 48);
        compressed.CopyTo(woff2, 48 + dir.Length);

        Assert.Throws<InvalidDataException>(() => WoffDecoder.DecodeWoff2(woff2));
    }

    [Fact]
    public void Woff2_TruncatedDirectory_ThrowsInvalidDataException()
    {
        byte[] woff2 = new byte[48];
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(0, 4), 0x774F4632u);
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(4, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(woff2.AsSpan(12, 2), 1); // claims 1 table but 0 directory bytes

        Assert.Throws<InvalidDataException>(() => WoffDecoder.DecodeWoff2(woff2));
    }

    [Fact]
    public void Jpeg_SofHugeDimensions_ThrowsInvalidDataExceptionImmediately()
    {
        // Minimal JPEG SOI + SOF0 with 65535 x 65535
        byte[] jpeg =
        [
            0xFF, 0xD8,             // SOI
            0xFF, 0xC0,             // SOF0
            0x00, 0x11,             // length = 17
            0x08,                   // precision = 8
            0xFF, 0xFF,             // height = 65535
            0xFF, 0xFF,             // width = 65535
            0x03,                   // components = 3
            1, 0x11, 0,
            2, 0x11, 0,
            3, 0x11, 0,
            0xFF, 0xD9              // EOI
        ];

        Assert.Throws<InvalidDataException>(() => JpegDecoder.Decode(jpeg));
    }

    [Fact]
    public void Jpeg_TruncatedSegments_ThrowFormatException()
    {
        byte[] truncatedDqt = [0xFF, 0xD8, 0xFF, 0xDB, 0x00, 0x05, 0x00, 0x01, 0x02];
        Assert.Throws<FormatException>(() => JpegDecoder.Decode(truncatedDqt));

        byte[] truncatedSof = [0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x04, 0x08, 0x01];
        Assert.Throws<FormatException>(() => JpegDecoder.Decode(truncatedSof));

        byte[] truncatedDht = [0xFF, 0xD8, 0xFF, 0xC4, 0x00, 0x04, 0x00, 0x01];
        Assert.Throws<FormatException>(() => JpegDecoder.Decode(truncatedDht));

        byte[] truncatedSos = [0xFF, 0xD8, 0xFF, 0xDA, 0x00, 0x03, 0x03];
        Assert.Throws<FormatException>(() => JpegDecoder.Decode(truncatedSos));
    }

    [Fact]
    public void Webp_MoreThanFourTransforms_ThrowsInvalidDataException()
    {
        // Minimal RIFF/WEBP with VP8L containing 5 SubtractGreen transform bits (1, type=2)
        // Header: 0x2F, width=1 (0), height=1 (0), alpha=0, version=0
        // Transform bits: repeat [1, 0, 1] (transform=1, type=2 -> 0b101)
        // 5 * 3 = 15 bits: 0b101_101_101_101_101
        byte[] vp8l =
        [
            0x2F,
            0x00, 0x00, 0x00, 0x00,
            0x6D, 0xDB, 0xB6, 0x6D
        ];
        byte[] webp = BuildWebpContainer(vp8l);
        Assert.Throws<InvalidDataException>(() => WebpDecoder.Decode(webp));
    }

    [Fact]
    public void Pdf_LinkUrl_EscapesSpecialCharsAndPreventsInjection()
    {
        string evilUrl = ") >> >> /AA << /O << /S /JavaScript /JS (app.alert(1)) >> >>\\";
        var builder = TinyPdfCreate.Create();
        builder.Compress = false;
        builder.Page(ctx =>
        {
            ctx.Text(ReadOnlyMemory<char>.Empty, "a\r\n\u0001b".AsMemory(), 10, 50, 12);
            ctx.Link(evilUrl, 10, 10, 100, 20);
        });
        byte[] pdf = builder.Build();
        string content = Encoding.Latin1.GetString(pdf);

        Assert.DoesNotContain("/JavaScript /JS (app.alert(1))", content);
        Assert.Contains("(a\\r\\n?b) Tj", content);
        Assert.Contains("/URI (\\) >> >> /AA << /O << /S /JavaScript /JS \\(app.alert\\(1\\)\\) >> >>\\\\)", content);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JAVASCRIPT:alert(1)")]
    [InlineData(" javascript:alert(1)")]
    [InlineData("\tjavascript:alert(1)")]
    [InlineData("java\nscript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("foo bar:baz")]
    public void Pdf_LinkUrl_DisallowedScheme_ThrowsArgumentException(string url)
    {
        var builder = TinyPdfCreate.Create();
        Assert.Throws<ArgumentException>(() =>
            builder.Page(ctx => ctx.Link(url, 0, 0, 50, 10)));
    }

    [Fact]
    public void Pdf_Wedge_ZeroAndHugeSweep_DoNotHangOrEmitNaN()
    {
        var builder = TinyPdfCreate.Create();
        builder.Compress = false;
        builder.Page(ctx =>
        {
            ctx.Wedge(100, 100, 50, 45, 45, fill: "#ff0000");
            ctx.Wedge(100, 100, 50, 0, 1e9, fill: "#00ff00", stroke: "#0000ff");
            ctx.Wedge(100, 100, 50, 0, 90, fill: "not-a-color");
        });
        byte[] pdf = builder.Build();
        string content = Encoding.Latin1.GetString(pdf);

        Assert.DoesNotContain("NaN", content);
        Assert.DoesNotContain("Infinity", content);
    }

    [Fact]
    public void LineStroker_InvalidDashPatterns_TerminateCleanly()
    {
        var path = new VectorPath();
        path.MoveTo(new PointF(0, 0));
        path.LineTo(new PointF(1e8f, 0));

        Assert.Equal(0, LineStroker.Stroke(path, 2f, dashPattern: [10f, -2f]).PointCount);
        Assert.Equal(0, LineStroker.Stroke(path, 2f, dashPattern: [0f, 5f]).PointCount);
        Assert.Equal(0, LineStroker.Stroke(path, 2f, dashPattern: [float.NaN, 5f]).PointCount);
        Assert.Equal(0, LineStroker.Stroke(path, float.NaN, dashPattern: [5f, 5f]).PointCount);

        // Sub-ULP positive dash length relative to 1e8f should break without hanging
        _ = LineStroker.Stroke(path, 2f, dashPattern: [1e-6f, 1e-6f]);

        // Huge segment with 1f dashes must hit per-segment iteration cap without OOM/CPU DoS
        var capped = LineStroker.Stroke(path, 2f, dashPattern: [1f, 1f]);
        Assert.True(capped.PointCount < 200_000, $"Expected dash iteration cap, got {capped.PointCount} points.");
    }

    [Fact]
    public void LcdGlyphRasterizer_NonFiniteOrHugeScale_ThrowsArgumentOutOfRange()
    {
        var path = new VectorPath();
        path.MoveTo(new PointF(0, 0));
        path.LineTo(new PointF(10, 0));
        path.LineTo(new PointF(10, 10));
        path.LineTo(new PointF(0, 10));
        path.Close();

        Assert.Throws<ArgumentOutOfRangeException>(() => LcdGlyphRasterizer.Rasterize(path, float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => LcdGlyphRasterizer.Rasterize(path, 0f));
        Assert.Throws<ArgumentOutOfRangeException>(() => LcdGlyphRasterizer.Rasterize(path, 10000f));
    }

    [Fact]
    public void LcdGlyphRasterizer_NonZeroWinding_FillsOverlappingSameDirectionContours()
    {
        var path = new VectorPath();
        // Outer square (CCW)
        path.MoveTo(new PointF(0, 0));
        path.LineTo(new PointF(20, 0));
        path.LineTo(new PointF(20, 20));
        path.LineTo(new PointF(0, 20));
        path.Close();
        // Inner square (same CCW winding)
        path.MoveTo(new PointF(5, 5));
        path.LineTo(new PointF(15, 5));
        path.LineTo(new PointF(15, 15));
        path.LineTo(new PointF(5, 15));
        path.Close();

        var nonZero = LcdGlyphRasterizer.Rasterize(path, 1f, rule: WindingRule.NonZero);
        var evenOdd = LcdGlyphRasterizer.Rasterize(path, 1f, rule: WindingRule.EvenOdd);

        int cx = nonZero.Width / 2;
        int cy = nonZero.Height / 2;
        int idx = cy * nonZero.Stride + cx * 3;

        Assert.True(nonZero.Data[idx] > 200);
        Assert.Equal(0, evenOdd.Data[idx]);
    }

    private static byte[] BuildWebpContainer(byte[] vp8lPayload)
    {
        byte[] webp = new byte[12 + 8 + vp8lPayload.Length + (vp8lPayload.Length & 1)];
        Encoding.ASCII.GetBytes("RIFF", webp.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(woffLengthSpan(webp), (uint)(webp.Length - 8));
        Encoding.ASCII.GetBytes("WEBP", webp.AsSpan(8, 4));
        Encoding.ASCII.GetBytes("VP8L", webp.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(webp.AsSpan(16, 4), (uint)vp8lPayload.Length);
        vp8lPayload.CopyTo(webp, 20);
        return webp;

        static Span<byte> woffLengthSpan(byte[] buf) => buf.AsSpan(4, 4);
    }
}
