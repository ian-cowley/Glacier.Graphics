namespace Glacier.Graphics.Tests;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using Glacier.Graphics;
using Glacier.Graphics.Codecs.Jpeg;
using Glacier.Graphics.Codecs.Png;
using Glacier.Graphics.Codecs.Webp;
using Glacier.Graphics.Compute;
using Glacier.Graphics.Raster;
using Glacier.Graphics.Svg;
using Glacier.Graphics.Text;
using Glacier.Graphics.Vector;
using Xunit;

/// <summary>
/// Deterministic pixel-region, visual golden, and codec round-trip tests for Glacier.Graphics v2.0.0.
/// </summary>
public sealed class V2VisualGoldenAndCodecTests
{
    private static readonly Rgba32 GlacierBackdrop = new(15, 16, 20, 255);
    private static readonly Rgba32 GlacierCyan = new(6, 182, 212, 255);

    [Fact]
    public void SvgGraphicsCanvas_OutlineText_ShapesKerningAndLigaturesIntoShiftedPaths()
    {
        byte[] sfnt = BuildSyntheticFontWithGlyf(includeGposClassPair: true, includeGsubLigature: true);
        var typeface = new TrueTypeFont(sfnt.AsMemory());
        var font = new Font(typeface, 24f);
        var cyanPaint = new Paint(GlacierCyan);

        string shapedXml;
        string unshapedXml;

        using (var svgShaped = new SvgGraphicsCanvas(320, 120, new SvgExportOptions(IncludeXmlDeclaration: true, OutlineText: true)))
        {
            svgShaped.Clear(GlacierBackdrop);
            svgShaped.DrawShapedText("AV fi", 20f, 70f, font, cyanPaint, OpenTypeFeatures.Standard);
            shapedXml = svgShaped.ToSvgString();
        }

        using (var svgUnshaped = new SvgGraphicsCanvas(320, 120, new SvgExportOptions(IncludeXmlDeclaration: true, OutlineText: true)))
        {
            svgUnshaped.Clear(GlacierBackdrop);
            svgUnshaped.DrawShapedText("AV fi", 20f, 70f, font, cyanPaint, OpenTypeFeatures.None);
            unshapedXml = svgUnshaped.ToSvgString();
        }

        XDocument shapedDoc = XDocument.Parse(shapedXml);
        XDocument unshapedDoc = XDocument.Parse(unshapedXml);
        XNamespace svgNs = "http://www.w3.org/2000/svg";

        Assert.Empty(shapedDoc.Descendants(svgNs + "text"));
        Assert.Empty(unshapedDoc.Descendants(svgNs + "text"));

        var shapedPath = Assert.Single(shapedDoc.Descendants(svgNs + "path"));
        var unshapedPath = Assert.Single(unshapedDoc.Descendants(svgNs + "path"));

        Assert.Equal("#06B6D4", (string?)shapedPath.Attribute("fill"));

        string shapedD = (string)shapedPath.Attribute("d")!;
        string unshapedD = (string)unshapedPath.Attribute("d")!;

        // Standard shaping collapses "fi" -> 1 glyph (4 MoveTo commands for "AV fi": 'A', 'V', ' ', 'fi' -> space has no contours -> 3 MoveTo 'M')
        // Unshaped keeps "AV fi" -> 'A', 'V', 'f', 'i' -> 4 MoveTo 'M' contours
        int shapedMoveCount = CountChar(shapedD, 'M');
        int unshapedMoveCount = CountChar(unshapedD, 'M');
        Assert.Equal(3, shapedMoveCount);
        Assert.Equal(4, unshapedMoveCount);

        float shapedMaxX = ExtractMaxXFromMoveLines(shapedD);
        float unshapedMaxX = ExtractMaxXFromMoveLines(unshapedD);
        Assert.True(shapedMaxX < unshapedMaxX - 3.0f,
            $"Expected shaped outline maxX ({shapedMaxX:F2}) to be narrower than unshaped ({unshapedMaxX:F2}).");
    }

    [Fact]
    public void SvgGraphicsCanvas_ClipPath_StrokeAndFill_ImageRoundTrip_And_AutoClosesGroups()
    {
        using var sprite = new LinearFramebuffer(6, 6);
        for (int y = 0; y < 6; y++)
        {
            for (int x = 0; x < 6; x++)
            {
                bool even = ((x + y) & 1) == 0;
                sprite.SetPixel(x, y, even ? GlacierCyan : new Rgba32(240, 180, 40, 200));
            }
        }

        string xml;
        using (var svg = new SvgGraphicsCanvas(240f, 180f, new SvgExportOptions(IncludeXmlDeclaration: true, PrettyPrint: false)))
        {
            svg.Clear(new Rgba32(15, 16, 20, 204));
            svg.Save();

            var clip = new VectorPath { FillRule = WindingRule.EvenOdd };
            clip.AddRect(8f, 8f, 224f, 164f);
            svg.ClipPath(clip);

            var shape = new VectorPath { FillRule = WindingRule.EvenOdd };
            shape.AddRect(20f, 20f, 80f, 60f);
            svg.DrawPath(shape, new Paint(new Rgba32(6, 182, 212, 128), PaintStyle.StrokeAndFill, StrokeWidth: 4f, Cap: StrokeCap.Square, Join: StrokeJoin.Bevel));

            svg.DrawText("A & B < C > \"D\" 'E'", 20f, 120f, new Font(14f, "Sans-Serif", bold: true, italic: true), new Paint(Rgba32.White));
            svg.DrawImage(sprite.AsReadOnlySpan2D(), 140f, 20f, 48f, 48f);

            // Intentionally omit Restore() to verify ToSvgString() closes dangling <g> tags cleanly.
            xml = svg.ToSvgString();
        }

        XDocument doc = XDocument.Parse(xml);
        XNamespace svgNs = "http://www.w3.org/2000/svg";

        var clipPathEl = Assert.Single(doc.Descendants(svgNs + "clipPath"));
        var clipChildPath = Assert.Single(clipPathEl.Elements(svgNs + "path"));
        Assert.Equal("evenodd", (string?)clipChildPath.Attribute("clip-rule"));

        var rectEl = Assert.Single(doc.Descendants(svgNs + "rect"));
        Assert.Equal("#0F1014", (string?)rectEl.Attribute("fill"));
        Assert.Equal("0.8", (string?)rectEl.Attribute("fill-opacity"));

        var paths = doc.Descendants(svgNs + "path").Where(p => p.Parent?.Name != svgNs + "clipPath").ToList();
        Assert.Equal(2, paths.Count); // FillPath + DrawPath emitted by PaintStyle.StrokeAndFill
        Assert.Equal("evenodd", (string?)paths[0].Attribute("fill-rule"));
        Assert.Equal("square", (string?)paths[1].Attribute("stroke-linecap"));
        Assert.Equal("bevel", (string?)paths[1].Attribute("stroke-linejoin"));

        var textEl = Assert.Single(doc.Descendants(svgNs + "text"));
        Assert.Equal("A & B < C > \"D\" 'E'", textEl.Value);
        Assert.Equal("bold", (string?)textEl.Attribute("font-weight"));
        Assert.Equal("italic", (string?)textEl.Attribute("font-style"));

        var imgEl = Assert.Single(doc.Descendants(svgNs + "image"));
        string href = (string)imgEl.Attribute("href")!;
        const string prefix = "data:image/png;base64,";
        Assert.StartsWith(prefix, href, StringComparison.Ordinal);

        byte[] embeddedPng = Convert.FromBase64String(href.Substring(prefix.Length));
        using var decodedSprite = PngDecoder.Decode(embeddedPng.AsMemory());
        Assert.Equal(6, decodedSprite.Width);
        Assert.Equal(6, decodedSprite.Height);

        for (int y = 0; y < 6; y++)
        {
            for (int x = 0; x < 6; x++)
            {
                Assert.Equal(sprite.GetPixel(x, y), decodedSprite.GetPixel(x, y));
            }
        }
    }

    [Theory]
    [InlineData(WindingRule.EvenOdd)]
    [InlineData(WindingRule.NonZero)]
    public void CpuTileComputeBackend_And_GpuTileComputeRasterizer_MatchGoldenRegionsAndCpuParity(WindingRule rule)
    {
        // Nested concentric squares wound in the same clockwise direction:
        // EvenOdd creates a hollow ring; NonZero fills the center solidly.
        var ring = new VectorPath { FillRule = rule };
        ring.MoveTo(16f, 16f);
        ring.LineTo(112f, 16f);
        ring.LineTo(112f, 112f);
        ring.LineTo(16f, 112f);
        ring.Close();

        ring.MoveTo(40f, 40f);
        ring.LineTo(88f, 40f);
        ring.LineTo(88f, 88f);
        ring.LineTo(40f, 88f);
        ring.Close();

        var cmd = new VectorCommandBuffer();
        cmd.RecordClear(GlacierBackdrop);
        cmd.RecordFillPath(ring, GlacierCyan, rule);

        using var gpuFb = new LinearFramebuffer(128, 128);
        var gpuRaster = new GpuTileComputeRasterizer();
        Assert.False(gpuRaster.IsHardwareAccelerated);
        Assert.Equal("CpuTileCompute", gpuRaster.Backend.BackendName);
        gpuRaster.Execute(cmd, gpuFb);

        using var tileFb = new LinearFramebuffer(128, 128);
        tileFb.Clear(GlacierBackdrop);
        new TileComputeRasterizer().Rasterize(tileFb, ring, GlacierCyan, rule);

        using var cpuFb = new LinearFramebuffer(128, 128);
        cpuFb.Clear(GlacierBackdrop);
        new CpuRasterizer().FillPath(cpuFb, ring, GlacierCyan, rule);

        // Region checks: exterior, ring band, center
        Assert.Equal(GlacierBackdrop, gpuFb.GetPixel(4, 4));
        Assert.Equal(GlacierBackdrop, gpuFb.GetPixel(122, 122));
        Assert.Equal(GlacierCyan, gpuFb.GetPixel(24, 64));
        Assert.Equal(GlacierCyan, gpuFb.GetPixel(100, 64));

        Rgba32 expectedCenter = rule == WindingRule.EvenOdd ? GlacierBackdrop : GlacierCyan;
        Assert.Equal(expectedCenter, gpuFb.GetPixel(64, 64));

        // Exact parity with TileComputeRasterizer and <= 2 LSB tolerance vs SIMD CpuRasterizer
        for (int y = 0; y < 128; y++)
        {
            for (int x = 0; x < 128; x++)
            {
                Assert.Equal(tileFb.GetPixel(x, y), gpuFb.GetPixel(x, y));
                Rgba32 c = cpuFb.GetPixel(x, y);
                Rgba32 g = gpuFb.GetPixel(x, y);
                Assert.True(Math.Abs(c.R - g.R) <= 2 && Math.Abs(c.G - g.G) <= 2 && Math.Abs(c.B - g.B) <= 2,
                    $"Pixel ({x},{y}) mismatch: CPU={c}, TileCompute={g}");
            }
        }
    }

    [Fact]
    public void GpuTileComputeRasterizer_ClipRectAndCustomBackend_EnforceBoundsAndDispatchInvariants()
    {
        var cmd = new VectorCommandBuffer();
        cmd.RecordClear(GlacierBackdrop);

        var bigRect = new VectorPath();
        bigRect.AddRect(0f, 0f, 96f, 96f);
        cmd.RecordFillPath(bigRect, GlacierCyan, WindingRule.NonZero, clipRect: RectF.FromLTRB(20f, 20f, 76f, 76f));

        var borderRect = new VectorPath();
        borderRect.AddRect(16f, 16f, 64f, 64f);
        cmd.RecordStrokePath(borderRect, new Paint(Rgba32.White, PaintStyle.Stroke, StrokeWidth: 4f), clipRect: RectF.FromLTRB(10f, 10f, 86f, 86f));

        TileDispatchBatch batch = cmd.BuildTileDispatch(96, 96);
        Assert.Equal(6, batch.Descriptor.TilesX);
        Assert.Equal(6, batch.Descriptor.TilesY);
        Assert.Equal(36, batch.Descriptor.TileCount);
        Assert.Equal(cmd.CommandCount, batch.Descriptor.CommandCount);
        Assert.Equal(cmd.SegmentCount, batch.Descriptor.SegmentCount);
        Assert.NotEmpty(batch.SegmentIndices);

        using var fb = new LinearFramebuffer(96, 96);
        new GpuTileComputeRasterizer(CpuTileComputeBackend.Instance).Execute(cmd, fb);

        // Interior inside both fill & clip
        Assert.Equal(GlacierCyan, fb.GetPixel(48, 48));
        // Stroke pixel on border inside clip
        Assert.Equal(Rgba32.White, fb.GetPixel(16, 48));
        // Outside clipRect (20..76) and stroke border (16..80) must stay backdrop
        Assert.Equal(GlacierBackdrop, fb.GetPixel(4, 4));
        Assert.Equal(GlacierBackdrop, fb.GetPixel(90, 90));
        Assert.Equal(GlacierBackdrop, fb.GetPixel(24, 12));

        // Custom backend propagation check (no hardware spoofing)
        var recordingBackend = new RecordingHardwareBackend();
        var customRasterizer = new GpuTileComputeRasterizer(recordingBackend);
        Assert.True(customRasterizer.IsHardwareAccelerated);
        customRasterizer.Execute(cmd, fb);

        Assert.Equal(1, recordingBackend.ExecuteCount);
        Assert.Equal(36, recordingBackend.LastTileCount);
        Assert.Equal(Rgba32.Yellow, fb.GetPixel(0, 0));
    }

    [Fact]
    public void OpenTypeShaper_ClassPairPosFormat2_ExtensionPos_GsubLigature_And_InkWidth()
    {
        byte[] sfnt = BuildSyntheticFontWithGlyf(includeGposClassPair: true, includeGsubLigature: true);
        var ttf = new TrueTypeFont(sfnt.AsMemory());

        Assert.True(ttf.HasGlyfTable);
        Assert.True(ttf.HasGposTable);
        Assert.True(ttf.HasGsubTable);
        Assert.Equal(sfnt.Length, ttf.FontData.Length);

        // PairPos Format 2 sets class('A') vs class('V') XAdvance adjustment = -120
        Assert.Equal(-120, ttf.GetKerning(1, 2));

        ShapedRun unkerned = OpenTypeShaper.Shape(ttf, "AV", fontSize: 32f, OpenTypeFeatures.None);
        ShapedRun kerned = OpenTypeShaper.Shape(ttf, "AV", fontSize: 32f, OpenTypeFeatures.Standard);
        Assert.Equal(2, unkerned.Glyphs.Count);
        Assert.Equal(2, kerned.Glyphs.Count);
        Assert.Equal(1200f, unkerned.TotalAdvanceUnits);
        Assert.Equal(1080f, kerned.TotalAdvanceUnits);
        // ExtensionPos (LookupType 9 -> LookupType 1 SingleAdjust) adds OffsetY = +10 on glyph 1 ('A')
        Assert.Equal(10f, kerned.Glyphs[0].OffsetY);

        // GSUB ligature "fi" -> glyph 5
        ShapedRun ligature = OpenTypeShaper.Shape(ttf, "fi", fontSize: 32f, OpenTypeFeatures.Standard);
        Assert.Single(ligature.Glyphs);
        Assert.Equal(5, ligature.Glyphs[0].GlyphId);
        Assert.Equal(0, ligature.Glyphs[0].Cluster);

        // Visual ink bounding-box assertion on CpuGraphicsCanvas
        using var unkernedCanvas = new CpuGraphicsCanvas(160, 64);
        unkernedCanvas.Clear(GlacierBackdrop);
        var font = new Font(ttf, 32f);
        unkernedCanvas.DrawShapedText("AV", 16f, 44f, font, new Paint(Rgba32.White), OpenTypeFeatures.None);

        using var kernedCanvas = new CpuGraphicsCanvas(160, 64);
        kernedCanvas.Clear(GlacierBackdrop);
        kernedCanvas.DrawShapedText("AV", 16f, 44f, font, new Paint(Rgba32.White), OpenTypeFeatures.Standard);

        (int minXUnk, int maxXUnk, int inkUnk) = MeasureInkSpanX(unkernedCanvas.Framebuffer, GlacierBackdrop);
        (int minXKrn, int maxXKrn, int inkKrn) = MeasureInkSpanX(kernedCanvas.Framebuffer, GlacierBackdrop);

        Assert.True(inkUnk > 100 && inkKrn > 100);
        int widthUnk = maxXUnk - minXUnk;
        int widthKrn = maxXKrn - minXKrn;
        Assert.True(widthKrn < widthUnk,
            $"Expected kerned 'AV' pixel ink width ({widthKrn}px) to be narrower than unkerned ({widthUnk}px).");
    }

    [Fact]
    public void TrueTypeFont_ReadOnlyMemory_Cmap12SurrogatePair_TracksUtf16Clusters()
    {
        byte[] sfnt = BuildCmap12SurrogateFont();
        var ttf = new TrueTypeFont(sfnt.AsMemory());

        Assert.Equal(1, ttf.GetGlyphIndex(0x1F600));
        Assert.Equal(2, ttf.GetGlyphIndex('A'));

        ShapedRun run = OpenTypeShaper.Shape(ttf, "😀A", fontSize: 20f, OpenTypeFeatures.None);
        Assert.Equal(2, run.Glyphs.Count);
        Assert.Equal(0x1F600, run.Glyphs[0].CodePoint);
        Assert.Equal(0, run.Glyphs[0].Cluster);
        Assert.Equal(1, run.Glyphs[0].GlyphId);
        Assert.Equal('A', run.Glyphs[1].CodePoint);
        Assert.Equal(2, run.Glyphs[1].Cluster);
        Assert.Equal(2, run.Glyphs[1].GlyphId);
    }

    [Theory]
    [InlineData(PngColorType.Grayscale, (byte)1, false, 1, 1)]
    [InlineData(PngColorType.Grayscale, (byte)1, true, 17, 13)]
    [InlineData(PngColorType.Grayscale, (byte)2, true, 7, 5)]
    [InlineData(PngColorType.Grayscale, (byte)4, true, 17, 13)]
    [InlineData(PngColorType.Grayscale, (byte)8, true, 17, 13)]
    [InlineData(PngColorType.Grayscale, (byte)16, true, 17, 13)]
    [InlineData(PngColorType.Rgb, (byte)8, true, 17, 13)]
    [InlineData(PngColorType.Rgb, (byte)16, true, 7, 5)]
    [InlineData(PngColorType.Indexed, (byte)1, true, 17, 13)]
    [InlineData(PngColorType.Indexed, (byte)2, true, 17, 13)]
    [InlineData(PngColorType.Indexed, (byte)4, true, 17, 13)]
    [InlineData(PngColorType.Indexed, (byte)8, true, 17, 13)]
    [InlineData(PngColorType.GrayscaleAlpha, (byte)8, true, 17, 13)]
    [InlineData(PngColorType.GrayscaleAlpha, (byte)16, true, 7, 5)]
    [InlineData(PngColorType.Rgba, (byte)8, true, 17, 13)]
    [InlineData(PngColorType.Rgba, (byte)16, true, 17, 13)]
    public void Png_Rfc2083_AllBitDepthsAndAdam7_RoundTripBitExactWithIhdrVerification(
        PngColorType colorType,
        byte bitDepth,
        bool interlaced,
        int width,
        int height)
    {
        using var src = new LinearFramebuffer(width, height);
        PopulateDeterministicPngPattern(src, colorType, bitDepth);

        var options = new PngEncodeOptions(
            ColorType: colorType,
            BitDepth: bitDepth,
            CompressionLevel: CompressionLevel.Optimal,
            Interlaced: interlaced,
            FilterMode: PngFilterMode.Adaptive);

        byte[] encoded = PngEncoder.Encode(src.AsReadOnlySpan2D(), options);

        // Verify RFC 2083 signature & IHDR bytes directly
        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], encoded.AsSpan(0, 8).ToArray());
        Assert.Equal(width, BinaryPrimitives.ReadInt32BigEndian(encoded.AsSpan(16, 4)));
        Assert.Equal(height, BinaryPrimitives.ReadInt32BigEndian(encoded.AsSpan(20, 4)));
        Assert.Equal(bitDepth, encoded[24]);
        Assert.Equal((byte)colorType, encoded[25]);
        Assert.Equal(interlaced ? (byte)1 : (byte)0, encoded[28]);

        using var decMem = PngDecoder.Decode(encoded.AsMemory());
        using var ms = new MemoryStream(encoded);
        using var decStream = PngDecoder.Decode(ms);

        Assert.Equal(width, decMem.Width);
        Assert.Equal(height, decMem.Height);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                Rgba32 expected = src.GetPixel(x, y);
                Assert.Equal(expected, decMem.GetPixel(x, y));
                Assert.Equal(expected, decStream.GetPixel(x, y));
            }
        }
    }

    [Theory]
    [InlineData(JpegSubsampling.YCbCr444, 96, 64)]
    [InlineData(JpegSubsampling.YCbCr422, 96, 64)]
    [InlineData(JpegSubsampling.YCbCr420, 96, 64)]
    [InlineData(JpegSubsampling.YCbCr420, 67, 43)]
    public void JpegEncoder_QualityLadder_IncreasesPsnrAndPreservesQuadrantColorRegions(
        JpegSubsampling subsampling,
        int width,
        int height)
    {
        using var src = new LinearFramebuffer(width, height);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                double nx = x / (double)Math.Max(1, width - 1);
                double ny = y / (double)Math.Max(1, height - 1);
                double wTL = (1.0 - nx) * (1.0 - ny);
                double wTR = nx * (1.0 - ny);
                double wBL = (1.0 - nx) * ny;
                double wBR = nx * ny;

                // Bilinear corner blend: TL=red, TR=green, BL=blue, BR=cyan
                byte r = (byte)Math.Clamp((int)Math.Round(225 * wTL + 40 * wTR + 45 * wBL + 30 * wBR), 0, 255);
                byte g = (byte)Math.Clamp((int)Math.Round(45 * wTL + 205 * wTR + 70 * wBL + 195 * wBR), 0, 255);
                byte b = (byte)Math.Clamp((int)Math.Round(45 * wTL + 60 * wTR + 220 * wBL + 215 * wBR), 0, 255);
                src.SetPixel(x, y, new Rgba32(r, g, b, 255));
            }
        }

        byte[] q30 = JpegEncoder.Encode(src, new JpegEncodeOptions(30, subsampling));
        byte[] q75 = JpegEncoder.Encode(src, new JpegEncodeOptions(75, subsampling));
        byte[] q95 = JpegEncoder.Encode(src.AsReadOnlySpan2D(), 95, subsampling);

        Assert.True(q95.Length > q75.Length && q75.Length > q30.Length,
            $"Expected JPEG size to grow with quality: Q30={q30.Length}, Q75={q75.Length}, Q95={q95.Length}");

        using var dec30 = JpegDecoder.Decode(q30.AsMemory());
        using var dec75 = JpegDecoder.Decode(q75.AsMemory());
        using var dec95 = JpegDecoder.Decode(q95.AsMemory());

        Assert.Equal(width, dec95.Width);
        Assert.Equal(height, dec95.Height);

        double psnr30 = ComputeRgbPsnr(src, dec30);
        double psnr75 = ComputeRgbPsnr(src, dec75);
        double psnr95 = ComputeRgbPsnr(src, dec95);

        Assert.True(psnr95 > psnr75 && psnr75 > psnr30,
            $"Expected monotonic PSNR for {subsampling} {width}x{height}: Q30={psnr30:F2}dB, Q75={psnr75:F2}dB, Q95={psnr95:F2}dB");
        Assert.True(psnr75 >= 29.0, $"Expected Q75 PSNR >= 29 dB, got {psnr75:F2} dB");
        Assert.True(psnr95 >= 34.0, $"Expected Q95 PSNR >= 34 dB, got {psnr95:F2} dB");

        // Verify corner-region color dominance at Q95 (outer 12% corners)
        Rgba32 topLeft = dec95.GetPixel(width / 10, height / 10);
        Rgba32 bottomRight = dec95.GetPixel((width * 9) / 10, (height * 9) / 10);
        Assert.True(topLeft.R > topLeft.G + 80 && topLeft.R > topLeft.B + 80);
        Assert.True(bottomRight.B > bottomRight.R + 80 && bottomRight.G > bottomRight.R + 80);
    }

    [Theory]
    [InlineData(1, 1, 2, true, true, true, true)]
    [InlineData(19, 17, 2, true, false, false, false)]     // 1-bit palette
    [InlineData(23, 19, 4, true, true, true, true)]        // 2-bit palette
    [InlineData(29, 21, 16, true, true, true, true)]       // 4-bit palette
    [InlineData(41, 27, 120, true, false, true, true)]     // 8-bit palette
    [InlineData(53, 37, 400, false, true, true, true)]     // >256 colors: SubtractGreen + Predictor + LZ77 + ColorCache
    [InlineData(47, 31, 400, false, false, true, false)]   // Predictor only
    [InlineData(35, 29, 400, false, true, false, true)]    // SubtractGreen + LZ77 without Predictor
    public void Webp_Vp8l_PaletteTiersAndTransformPermutations_RoundTripBitExact(
        int width,
        int height,
        int distinctColors,
        bool usePalette,
        bool useSubtractGreen,
        bool usePredictor,
        bool useLz77)
    {
        using var src = new LinearFramebuffer(width, height);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int idx = (x * 7 + y * 13) % distinctColors;
                byte r = (byte)((idx * 53) & 0xFF);
                byte g = (byte)((idx * 97 + 17) & 0xFF);
                byte b = (byte)((idx * 151 + 43) & 0xFF);
                byte a = (idx % 4) switch
                {
                    0 => 0,
                    1 => 96,
                    2 => 192,
                    _ => 255
                };
                src.SetPixel(x, y, new Rgba32(r, g, b, a));
            }
        }

        var options = new WebpEncodeOptions(
            UsePalette: usePalette,
            UseSubtractGreen: useSubtractGreen,
            UsePredictor: usePredictor,
            UseLz77: useLz77,
            UseColorCache: useLz77,
            ColorCacheBits: useLz77 ? 6 : 0);

        byte[] webpBytes = WebpEncoder.EncodeLossless(src.AsReadOnlySpan2D(), options);
        using var msOut = new MemoryStream();
        WebpEncoder.EncodeLossless(src, msOut, options);
        byte[] streamEncoded = msOut.ToArray();

        Assert.Equal(webpBytes, streamEncoded);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(webpBytes, 0, 4));
        Assert.Equal("WEBP", Encoding.ASCII.GetString(webpBytes, 8, 4));
        Assert.Equal("VP8L", Encoding.ASCII.GetString(webpBytes, 12, 4));

        using var decMem = WebpDecoder.Decode(webpBytes.AsMemory());
        using var decSpan = WebpDecoder.Decode(webpBytes.AsSpan());
        using var decBytes = WebpDecoder.Decode(webpBytes);
        using var msIn = new MemoryStream(webpBytes);
        using var decStream = WebpDecoder.Decode(msIn);

        Assert.Equal(width, decMem.Width);
        Assert.Equal(height, decMem.Height);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                Rgba32 expected = src.GetPixel(x, y);
                Assert.Equal(expected, decMem.GetPixel(x, y));
                Assert.Equal(expected, decSpan.GetPixel(x, y));
                Assert.Equal(expected, decBytes.GetPixel(x, y));
                Assert.Equal(expected, decStream.GetPixel(x, y));
            }
        }
    }

    private sealed class RecordingHardwareBackend : IGpuVectorRasterizerBackend
    {
        public string BackendName => "RecordingSimulatedGpu";
        public bool IsHardwareAccelerated => true;
        public int ExecuteCount { get; private set; }
        public int LastTileCount { get; private set; }

        public void Execute(TileDispatchBatch batch, LinearFramebuffer framebuffer)
        {
            ExecuteCount++;
            LastTileCount = batch.Descriptor.TileCount;
            framebuffer.SetPixel(0, 0, Rgba32.Yellow);
        }
    }

    private static void PopulateDeterministicPngPattern(LinearFramebuffer fb, PngColorType colorType, byte bitDepth)
    {
        int w = fb.Width;
        int h = fb.Height;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if (colorType == PngColorType.Grayscale || colorType == PngColorType.GrayscaleAlpha)
                {
                    byte g = bitDepth switch
                    {
                        1 => (byte)(((x + y) & 1) * 255),
                        2 => (byte)((((x * 3 + y) % 4) * 255) / 3),
                        4 => (byte)((((x * 5 + y * 3) % 16) * 255) / 15),
                        _ => (byte)((x * 11 + y * 7) & 0xFF)
                    };
                    byte a = colorType == PngColorType.GrayscaleAlpha ? (byte)(50 + ((x * 13 + y * 5) % 200)) : (byte)255;
                    fb.SetPixel(x, y, new Rgba32(g, g, g, a));
                }
                else if (colorType == PngColorType.Indexed)
                {
                    int maxColors = 1 << bitDepth;
                    int idx = (x * 3 + y * 5) % maxColors;
                    byte r = (byte)((idx * 37) & 0xFF);
                    byte g = (byte)((idx * 73 + 20) & 0xFF);
                    byte b = (byte)((idx * 113 + 60) & 0xFF);
                    byte a = idx == 0 ? (byte)0 : (idx == 1 && maxColors > 2 ? (byte)140 : (byte)255);
                    fb.SetPixel(x, y, new Rgba32(r, g, b, a));
                }
                else
                {
                    byte a = colorType == PngColorType.Rgba ? (byte)(64 + ((x * 9 + y * 7) % 192)) : (byte)255;
                    fb.SetPixel(x, y, new Rgba32((byte)(x * 13), (byte)(y * 17), (byte)((x + y) * 9), a));
                }
            }
        }
    }

    private static double ComputeRgbPsnr(LinearFramebuffer expected, LinearFramebuffer actual)
    {
        double mse = 0.0;
        int w = expected.Width;
        int h = expected.Height;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                Rgba32 a = expected.GetPixel(x, y);
                Rgba32 b = actual.GetPixel(x, y);
                int dr = a.R - b.R;
                int dg = a.G - b.G;
                int db = a.B - b.B;
                mse += (dr * dr + dg * dg + db * db) / 3.0;
            }
        }
        mse /= (w * h);
        return mse <= 1e-6 ? 99.0 : 10.0 * Math.Log10((255.0 * 255.0) / mse);
    }

    private static (int MinX, int MaxX, int InkPixels) MeasureInkSpanX(LinearFramebuffer fb, Rgba32 background)
    {
        int minX = int.MaxValue;
        int maxX = int.MinValue;
        int count = 0;
        for (int y = 0; y < fb.Height; y++)
        {
            var row = fb.GetRowSpan(y);
            for (int x = 0; x < fb.Width; x++)
            {
                Rgba32 px = row[x];
                if (px.R != background.R || px.G != background.G || px.B != background.B)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    count++;
                }
            }
        }
        return (minX, maxX, count);
    }

    private static int CountChar(string s, char target)
    {
        int count = 0;
        foreach (char c in s)
        {
            if (c == target) count++;
        }
        return count;
    }

    private static float ExtractMaxXFromMoveLines(string d)
    {
        float maxX = float.MinValue;
        string[] tokens = d.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tokens.Length; i++)
        {
            string tok = tokens[i];
            if (tok.Length > 1 && (tok[0] == 'M' || tok[0] == 'L'))
            {
                if (float.TryParse(tok.AsSpan(1), NumberStyles.Float, CultureInfo.InvariantCulture, out float xVal) && xVal > maxX)
                {
                    maxX = xVal;
                }
                i++; // skip paired Y coordinate token
            }
        }
        return maxX;
    }

    private static byte[] BuildSyntheticFontWithGlyf(bool includeGposClassPair, bool includeGsubLigature)
    {
        // Glyphs: 0=.notdef, 1='A'(600), 2='V'(600), 3='f'(350), 4='i'(250), 5='fi'(500), 6=' '(300)
        byte[] head = new byte[54];
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(18, 2), 1000);
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(50, 2), 1); // long loca

        byte[] hhea = new byte[36];
        BinaryPrimitives.WriteInt32BigEndian(hhea.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(4, 2), 800);
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(6, 2), -200);
        BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(34, 2), 7);

        byte[] maxp = new byte[32];
        BinaryPrimitives.WriteInt32BigEndian(maxp.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(maxp.AsSpan(4, 2), 7);

        ushort[] advances = [500, 600, 600, 350, 250, 500, 300];
        byte[] hmtx = new byte[advances.Length * 4];
        for (int i = 0; i < advances.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(i * 4, 2), advances[i]);
        }

        byte[] cmap = BuildCmap4([(32, 6), (65, 1), (86, 2), (102, 3), (105, 4)]);

        // Rectangular glyf outlines for glyphs 0..5, empty for space (glyph 6)
        (short x0, short y0, short x1, short y1)[] boxes =
        [
            (50, 0, 400, 700),  // 0: .notdef
            (40, 0, 540, 700),  // 1: 'A'
            (40, 0, 540, 700),  // 2: 'V'
            (30, 0, 300, 700),  // 3: 'f'
            (30, 0, 200, 700),  // 4: 'i'
            (30, 0, 440, 700),  // 5: 'fi'
            (0, 0, 0, 0)        // 6: ' ' (empty)
        ];

        using var glyfMs = new MemoryStream();
        byte[] loca = new byte[(boxes.Length + 1) * 4];
        for (int g = 0; g < boxes.Length; g++)
        {
            BinaryPrimitives.WriteInt32BigEndian(loca.AsSpan(g * 4, 4), (int)glyfMs.Position);
            var (x0, y0, x1, y1) = boxes[g];
            if (x1 > x0 && y1 > y0)
            {
                byte[] simpleGlyph = BuildSimpleBoxGlyph(x0, y0, x1, y1);
                glyfMs.Write(simpleGlyph);
            }
        }
        BinaryPrimitives.WriteInt32BigEndian(loca.AsSpan(boxes.Length * 4, 4), (int)glyfMs.Position);
        byte[] glyf = glyfMs.ToArray();

        var tables = new List<(string Tag, byte[] Data)>
        {
            ("cmap", cmap),
            ("glyf", glyf),
            ("head", head),
            ("hhea", hhea),
            ("hmtx", hmtx),
            ("loca", loca),
            ("maxp", maxp)
        };

        if (includeGsubLigature)
        {
            tables.Add(("GSUB", BuildGsubLigatureTable()));
        }

        if (includeGposClassPair)
        {
            tables.Add(("GPOS", BuildGposClassPairAndExtensionSingleTable()));
        }

        return AssembleSfnt(tables);
    }

    private static byte[] BuildSimpleBoxGlyph(short x0, short y0, short x1, short y1)
    {
        // 1 contour, 4 on-curve points, 16-bit deltas (flag = 0x01)
        // Header (10) + endPts(2) + instrLen(2) + flags(4) + xCoords(8) + yCoords(8) = 34 bytes
        byte[] buf = new byte[34];
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(0, 2), 1);  // numberOfContours = 1
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(2, 2), x0);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(4, 2), y0);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(6, 2), x1);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(8, 2), y1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), 3); // endPts[0] = 3
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(12, 2), 0); // instructionLength = 0
        buf[14] = 0x01; buf[15] = 0x01; buf[16] = 0x01; buf[17] = 0x01;

        short w = (short)(x1 - x0);
        short h = (short)(y1 - y0);
        // X deltas: x0, +w, 0, -w
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(18, 2), x0);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(20, 2), w);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(22, 2), 0);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(24, 2), (short)-w);
        // Y deltas: y0, 0, +h, -h
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(26, 2), y0);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(28, 2), 0);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(30, 2), h);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(32, 2), (short)-h);
        return buf;
    }

    private static byte[] BuildGsubLigatureTable()
    {
        byte[] buf = new byte[96];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), 10); // ScriptList
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), 30); // FeatureList
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), 44); // LookupList

        // ScriptList at 10
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), 1);
        Encoding.ASCII.GetBytes("DFLT").CopyTo(buf.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(16, 2), 8);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(18, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(24, 2), 0xFFFF);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(28, 2), 0);

        // FeatureList at 30
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(30, 2), 1);
        Encoding.ASCII.GetBytes("liga").CopyTo(buf.AsSpan(32, 4));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(36, 2), 8);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(40, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(42, 2), 0);

        // LookupList at 44
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(44, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(46, 2), 4); // Lookup 0 at 48
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(48, 2), 4); // LookupType 4 (Ligature)
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(52, 2), 1); // subtableCount
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(54, 2), 8); // Subtable at 56

        // LigatureSubst Format 1 at 56
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(56, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(58, 2), 8);  // coverage at 64
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(60, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(62, 2), 14); // ligSet at 70

        // Coverage Format 1 at 64: glyph 3 ('f')
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(64, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(66, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(68, 2), 3);

        // LigatureSet at 70
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(70, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(72, 2), 4); // Ligature at 74
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(74, 2), 5); // ligGlyph = 5 ('fi')
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(76, 2), 2); // componentCount = 2
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(78, 2), 4); // comp[0] = 4 ('i')
        return buf;
    }

    private static byte[] BuildGposClassPairAndExtensionSingleTable()
    {
        // Two lookups under 'kern':
        // Lookup 0: LookupType 2 PairPos Format 2 (class-based): class1(glyph 1='A' -> 1) x class2(glyph 2='V' -> 1) => XAdvance = -120
        // Lookup 1: LookupType 9 ExtensionPos -> LookupType 1 SingleAdjust Format 1: glyph 1 ('A') => YPlacement = +10
        byte[] buf = new byte[220];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), 10); // ScriptList
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), 30); // FeatureList
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), 46); // LookupList

        // ScriptList at 10
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), 1);
        Encoding.ASCII.GetBytes("latn").CopyTo(buf.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(16, 2), 8);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(18, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(24, 2), 0xFFFF);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(28, 2), 0);

        // FeatureList at 30
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(30, 2), 1);
        Encoding.ASCII.GetBytes("kern").CopyTo(buf.AsSpan(32, 4));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(36, 2), 8);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(40, 2), 2); // lookupCount = 2
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(42, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(44, 2), 1);

        // LookupList at 46
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(46, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(48, 2), 6);   // Lookup 0 at 52
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(50, 2), 102); // Lookup 1 at 148

        // Lookup 0 at 52: Type 2 (PairPos), 1 subtable at +8 => 60
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(52, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(56, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(58, 2), 8);

        // PairPos Format 2 at 60: header(16) + 2x2x2 = 8 bytes class matrix at 76..84
        // coverage at 60 + 24 = 84; classDef1 at 60 + 30 = 90; classDef2 at 60 + 40 = 100
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(60, 2), 2);      // Format 2
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(62, 2), 24);     // Coverage -> 84
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(64, 2), 0x0004); // valueFormat1 = XAdvance
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(66, 2), 0x0000); // valueFormat2 = none
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(68, 2), 30);     // classDef1 -> 90
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(70, 2), 40);     // classDef2 -> 100
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(72, 2), 2);      // class1Count = 2
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(74, 2), 2);      // class2Count = 2
        // Matrix[class1=1, class2=1] is at 76 + (1*2 + 1)*2 = 82
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(82, 2), -120);

        // Coverage Format 1 at 84: glyph 1 ('A')
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(84, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(86, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(88, 2), 1);

        // ClassDef1 Format 1 at 90: startGlyph=1, count=1, class=1
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(90, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(92, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(94, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(96, 2), 1);

        // ClassDef2 Format 2 at 100: 1 range (glyph 2..2 -> class 1)
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(100, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(102, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(104, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(106, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(108, 2), 1);

        // Lookup 1 at 148: Type 9 (ExtensionPos), 1 subtable at +8 => 156
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(148, 2), 9);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(152, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(154, 2), 8);

        // ExtensionPos at 156: format=1, extLookupType=1 (SingleAdjust), extOffset=16 -> 172
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(156, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(158, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(160, 4), 16);

        // SingleAdjust Format 1 at 172: cov at +8 => 180, valueFormat = 0x0002 (YPlacement), val = +10
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(172, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(174, 2), 8);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(176, 2), 0x0002);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(178, 2), 10);

        // Coverage Format 1 at 180: glyph 1 ('A')
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(180, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(182, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(184, 2), 1);

        return buf;
    }

    private static byte[] BuildCmap12SurrogateFont()
    {
        byte[] head = new byte[54];
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(18, 2), 1000);

        byte[] hhea = new byte[36];
        BinaryPrimitives.WriteInt32BigEndian(hhea.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(34, 2), 3);

        byte[] maxp = new byte[32];
        BinaryPrimitives.WriteInt32BigEndian(maxp.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(maxp.AsSpan(4, 2), 3);

        byte[] hmtx = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(0, 2), 500);
        BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(4, 2), 800);
        BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(8, 2), 600);

        // cmap Format 12: 2 sequential groups: 'A'(65)->2, U+1F600->1
        byte[] cmap = new byte[12 + 16 + 24];
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(4, 2), 3);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(6, 2), 10);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(8, 4), 12);

        int s = 12;
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(s, 2), 12);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(s + 4, 4), 40);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(s + 12, 4), 2); // numGroups

        // Group 0: 'A' (65..65) -> 2
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(s + 16, 4), 65);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(s + 20, 4), 65);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(s + 24, 4), 2);
        // Group 1: U+1F600 -> 1
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(s + 28, 4), 0x1F600);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(s + 32, 4), 0x1F600);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(s + 36, 4), 1);

        return AssembleSfnt(
        [
            ("cmap", cmap),
            ("head", head),
            ("hhea", hhea),
            ("hmtx", hmtx),
            ("maxp", maxp)
        ]);
    }

    private static byte[] BuildCmap4((ushort Cp, ushort Glyph)[] mappings)
    {
        int segCount = mappings.Length + 1;
        ushort segCountX2 = (ushort)(segCount * 2);
        int subLen = 16 + segCount * 8;

        byte[] cmap = new byte[12 + subLen];
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(4, 2), 3);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(8, 4), 12);

        int s = 12;
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(s, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(s + 2, 2), (ushort)subLen);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(s + 6, 2), segCountX2);

        int endPos = s + 14;
        int startPos = endPos + segCountX2 + 2;
        int deltaPos = startPos + segCountX2;

        for (int i = 0; i < mappings.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(endPos + i * 2, 2), mappings[i].Cp);
            BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(startPos + i * 2, 2), mappings[i].Cp);
            BinaryPrimitives.WriteInt16BigEndian(cmap.AsSpan(deltaPos + i * 2, 2), unchecked((short)(mappings[i].Glyph - mappings[i].Cp)));
        }

        int last = mappings.Length;
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(endPos + last * 2, 2), 0xFFFF);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(startPos + last * 2, 2), 0xFFFF);
        BinaryPrimitives.WriteInt16BigEndian(cmap.AsSpan(deltaPos + last * 2, 2), 1);
        return cmap;
    }

    private static byte[] AssembleSfnt(List<(string Tag, byte[] Data)> tables)
    {
        tables.Sort((a, b) => string.CompareOrdinal(a.Tag, b.Tag));

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write([0x00, 0x01, 0x00, 0x00]);
        WriteBE(bw, (ushort)tables.Count);
        WriteBE(bw, (ushort)64);
        WriteBE(bw, (ushort)2);
        WriteBE(bw, (ushort)0);

        int offset = 12 + tables.Count * 16;
        foreach (var (tag, data) in tables)
        {
            bw.Write(Encoding.ASCII.GetBytes(tag));
            WriteBE(bw, 0u);
            WriteBE(bw, (uint)offset);
            WriteBE(bw, (uint)data.Length);
            offset += (data.Length + 3) & ~3;
        }
        foreach (var (_, data) in tables)
        {
            bw.Write(data);
            int pad = ((data.Length + 3) & ~3) - data.Length;
            for (int p = 0; p < pad; p++) bw.Write((byte)0);
        }

        return ms.ToArray();
    }

    private static void WriteBE(BinaryWriter bw, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, v);
        bw.Write(b);
    }

    private static void WriteBE(BinaryWriter bw, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        bw.Write(b);
    }
}
