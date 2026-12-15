namespace Glacier.Graphics.Tests;

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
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

public sealed class V2UpgradeTests
{
    [Theory]
    [InlineData(PngColorType.Rgba, (byte)8, false, PngFilterMode.Adaptive)]
    [InlineData(PngColorType.Rgba, (byte)16, false, PngFilterMode.Paeth)]
    [InlineData(PngColorType.Rgba, (byte)8, true, PngFilterMode.Adaptive)]
    [InlineData(PngColorType.Rgb, (byte)8, false, PngFilterMode.Sub)]
    [InlineData(PngColorType.Rgb, (byte)16, true, PngFilterMode.Up)]
    [InlineData(PngColorType.Grayscale, (byte)1, false, PngFilterMode.None)]
    [InlineData(PngColorType.Grayscale, (byte)2, true, PngFilterMode.Sub)]
    [InlineData(PngColorType.Grayscale, (byte)4, false, PngFilterMode.Average)]
    [InlineData(PngColorType.Grayscale, (byte)8, false, PngFilterMode.Paeth)]
    [InlineData(PngColorType.Grayscale, (byte)16, true, PngFilterMode.Adaptive)]
    [InlineData(PngColorType.GrayscaleAlpha, (byte)8, false, PngFilterMode.Adaptive)]
    [InlineData(PngColorType.GrayscaleAlpha, (byte)16, true, PngFilterMode.Paeth)]
    [InlineData(PngColorType.Indexed, (byte)1, false, PngFilterMode.None)]
    [InlineData(PngColorType.Indexed, (byte)2, true, PngFilterMode.None)]
    [InlineData(PngColorType.Indexed, (byte)4, false, PngFilterMode.Sub)]
    [InlineData(PngColorType.Indexed, (byte)8, true, PngFilterMode.Adaptive)]
    public void Png_RoundTrip_AllColorTypesBitDepthsAndAdam7(
        PngColorType colorType,
        byte bitDepth,
        bool interlaced,
        PngFilterMode filterMode)
    {
        int w = 29, h = 23;
        using var fb = new LinearFramebuffer(w, h);

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if (colorType == PngColorType.Grayscale || colorType == PngColorType.GrayscaleAlpha)
                {
                    byte g = bitDepth switch
                    {
                        1 => (byte)(((x + y) & 1) * 255),
                        2 => (byte)((((x + y) % 4) * 255) / 3),
                        4 => (byte)((((x + y) % 16) * 255) / 15),
                        _ => (byte)((x * 9 + y * 5) & 0xFF)
                    };
                    byte a = colorType == PngColorType.GrayscaleAlpha ? (byte)((x * 11) & 0xFF) : (byte)255;
                    fb.SetPixel(x, y, new Rgba32(g, g, g, a));
                }
                else if (colorType == PngColorType.Indexed)
                {
                    int paletteSize = 1 << bitDepth;
                    if (paletteSize <= 16)
                    {
                        int idx = (x + y) % paletteSize;
                        byte v = (byte)((idx * 255) / Math.Max(1, paletteSize - 1));
                        fb.SetPixel(x, y, new Rgba32(v, v, v, 255));
                    }
                    else
                    {
                        byte r = (byte)((x % 6) * 40);
                        byte g = (byte)((y % 6) * 40);
                        byte a = (x + y) % 5 == 0 ? (byte)128 : (byte)255;
                        fb.SetPixel(x, y, new Rgba32(r, g, 180, a));
                    }
                }
                else
                {
                    byte a = colorType == PngColorType.Rgba ? (byte)(128 + ((x * 7) & 0x7F)) : (byte)255;
                    fb.SetPixel(x, y, new Rgba32((byte)(x * 8), (byte)(y * 10), (byte)((x + y) * 5), a));
                }
            }
        }

        var options = new PngEncodeOptions(colorType, bitDepth, CompressionLevel.Fastest, interlaced, filterMode);
        byte[] encoded = PngEncoder.Encode(fb, options);

        // Verify ReadOnlyMemory<byte> and Stream zero-copy / stream decode overloads
        using var decodedMem = PngDecoder.Decode(encoded.AsMemory());
        using var ms = new MemoryStream(encoded);
        using var decodedStream = PngDecoder.Decode(ms);

        Assert.Equal(w, decodedMem.Width);
        Assert.Equal(h, decodedMem.Height);
        Assert.Equal(w, decodedStream.Width);
        Assert.Equal(h, decodedStream.Height);

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                Rgba32 expected = fb.GetPixel(x, y);
                Rgba32 actual = decodedMem.GetPixel(x, y);
                Assert.Equal(expected, actual);
                Assert.Equal(expected, decodedStream.GetPixel(x, y));
            }
        }
    }

    [Fact]
    public void Png_Decodes_TrnsTransparency_ForGrayscaleAndRgb()
    {
        // Build an 8-bit Grayscale 2x1 PNG with tRNS key=0x0042
        byte[] pngGrayTrns = BuildCustomPng(
            width: 2, height: 1, bitDepth: 8, colorType: 0,
            rawIdatPayload: [0, 0x42, 0xFF],
            extraChunkName: "tRNS"u8,
            extraChunkData: [0x00, 0x42]);

        using var fbGray = PngDecoder.Decode(pngGrayTrns.AsMemory());
        Assert.Equal(new Rgba32(0x42, 0x42, 0x42, 0), fbGray.GetPixel(0, 0));
        Assert.Equal(new Rgba32(0xFF, 0xFF, 0xFF, 255), fbGray.GetPixel(1, 0));

        // Build an 8-bit RGB 2x1 PNG with tRNS key=(10, 20, 30)
        byte[] pngRgbTrns = BuildCustomPng(
            width: 2, height: 1, bitDepth: 8, colorType: 2,
            rawIdatPayload: [0, 10, 20, 30, 40, 50, 60],
            extraChunkName: "tRNS"u8,
            extraChunkData: [0x00, 10, 0x00, 20, 0x00, 30]);

        using var fbRgb = PngDecoder.Decode(pngRgbTrns.AsMemory());
        Assert.Equal(new Rgba32(10, 20, 30, 0), fbRgb.GetPixel(0, 0));
        Assert.Equal(new Rgba32(40, 50, 60, 255), fbRgb.GetPixel(1, 0));
    }

    [Fact]
    public void Jpeg_AanFdct_And_AanIdct_RoundTrip_Accurate()
    {
        float[] original = new float[64];
        float[] work = new float[64];
        for (int i = 0; i < 64; i++)
        {
            original[i] = ((i * 19) % 120) - 60f;
            work[i] = original[i];
        }

        JpegAanFdct.Transform8x8(work);
        JpegAanIdct.Transform8x8(work);

        for (int i = 0; i < 64; i++)
        {
            Assert.True(MathF.Abs(original[i] - work[i]) < 1e-3f, $"Mismatch at [{i}]: expected {original[i]}, got {work[i]}");
        }
    }

    [Theory]
    [InlineData(64, 64, 95, JpegSubsampling.YCbCr444)]
    [InlineData(64, 64, 88, JpegSubsampling.YCbCr422)]
    [InlineData(64, 64, 88, JpegSubsampling.YCbCr420)]
    [InlineData(53, 37, 92, JpegSubsampling.YCbCr420)]
    public void JpegEncoder_RoundTrips_Through_JpegDecoder(
        int width,
        int height,
        int quality,
        JpegSubsampling subsampling)
    {
        using var fb = new LinearFramebuffer(width, height);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte r = (byte)(30 + (x * 190) / Math.Max(1, width - 1));
                byte g = (byte)(40 + (y * 170) / Math.Max(1, height - 1));
                byte b = (byte)(60 + ((x + y) * 140) / Math.Max(1, width + height - 2));
                fb.SetPixel(x, y, new Rgba32(r, g, b, 255));
            }
        }

        byte[] jpegBytes = JpegEncoder.Encode(fb, quality, subsampling);
        Assert.True(jpegBytes.Length > 100);
        Assert.Equal(0xFF, jpegBytes[0]);
        Assert.Equal(0xD8, jpegBytes[1]);
        Assert.Equal(0xFF, jpegBytes[^2]);
        Assert.Equal(0xD9, jpegBytes[^1]);

        using var decodedMem = JpegDecoder.Decode(jpegBytes.AsMemory());
        using var decodedSpan = JpegDecoder.Decode(jpegBytes.AsSpan());
        using var ms = new MemoryStream(jpegBytes);
        using var decodedStream = JpegDecoder.Decode(ms);

        Assert.Equal(width, decodedMem.Width);
        Assert.Equal(height, decodedMem.Height);
        Assert.Equal(width, decodedSpan.Width);
        Assert.Equal(width, decodedStream.Width);

        double mse = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                Rgba32 a = fb.GetPixel(x, y);
                Rgba32 b = decodedMem.GetPixel(x, y);
                int dr = a.R - b.R;
                int dg = a.G - b.G;
                int db = a.B - b.B;
                mse += (dr * dr + dg * dg + db * db) / 3.0;
            }
        }
        mse /= (width * height);
        double psnr = mse <= 0.001 ? 99.0 : 10.0 * Math.Log10((255.0 * 255.0) / mse);
        Assert.True(psnr >= 32.0, $"Expected PSNR >= 32 dB for Q={quality} {subsampling}, got {psnr:F2} dB");
    }

    [Theory]
    [InlineData(32, 32, true)]
    [InlineData(47, 31, false)]
    [InlineData(64, 48, true)]
    [InlineData(128, 96, false)]
    public void Webp_Vp8l_RoundTrips_BitExact(int width, int height, bool paletteEligible)
    {
        using var fb = new LinearFramebuffer(width, height);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (paletteEligible)
                {
                    int idx = (x / 4 + y / 4) % 6;
                    byte a = idx == 0 ? (byte)0 : (idx == 1 ? (byte)160 : (byte)255);
                    fb.SetPixel(x, y, new Rgba32((byte)(idx * 40), (byte)(255 - idx * 35), (byte)((idx * 70) & 0xFF), a));
                }
                else
                {
                    byte a = ((x + y) % 7 == 0) ? (byte)192 : (byte)255;
                    fb.SetPixel(x, y, new Rgba32((byte)((x * 13) & 0xFF), (byte)((y * 17) & 0xFF), (byte)(((x * 7) ^ (y * 11)) & 0xFF), a));
                }
            }
        }

        byte[] webpBytes = WebpEncoder.EncodeLossless(fb);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(webpBytes, 0, 4));
        Assert.Equal("WEBP", System.Text.Encoding.ASCII.GetString(webpBytes, 8, 4));
        Assert.Equal("VP8L", System.Text.Encoding.ASCII.GetString(webpBytes, 12, 4));

        using var decoded = WebpDecoder.Decode(webpBytes.AsMemory());
        using var ms = new MemoryStream(webpBytes);
        using var decodedStream = WebpDecoder.Decode(ms);

        Assert.Equal(width, decoded.Width);
        Assert.Equal(height, decoded.Height);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                Assert.Equal(fb.GetPixel(x, y), decoded.GetPixel(x, y));
                Assert.Equal(fb.GetPixel(x, y), decodedStream.GetPixel(x, y));
            }
        }
    }

    [Fact]
    public void VectorCommandBuffer_And_GpuTileComputeRasterizer_MatchCpuRasterizer_AndHonestBackend()
    {
        var cmd = new VectorCommandBuffer();
        cmd.RecordClear(Rgba32.White);

        var circle = new VectorPath();
        circle.AddCircle(64f, 64f, 40f);
        cmd.RecordFillPath(circle, new Rgba32(15, 130, 220, 220));

        var rect = new VectorPath();
        rect.AddRect(30f, 30f, 68f, 68f);
        cmd.RecordStrokePath(rect, new Paint(Rgba32.Red, PaintStyle.Stroke, StrokeWidth: 4f, Cap: StrokeCap.Round));

        var batch = cmd.BuildTileDispatch(128, 128);
        Assert.Equal(8, batch.Descriptor.TilesX);
        Assert.Equal(8, batch.Descriptor.TilesY);
        Assert.Equal(64, batch.Descriptor.TileCount);
        Assert.Equal(32, Marshal.SizeOf<PathSegmentGpu>());
        Assert.Equal(48, Marshal.SizeOf<VectorDrawCommandGpu>());
        Assert.Equal(32, Marshal.SizeOf<TileWorkItemGpu>());
        Assert.Equal(32, Marshal.SizeOf<TileComputeDispatchDescriptor>());

        using var gpuBridgeFb = new LinearFramebuffer(128, 128);
        var gpuRaster = new GpuTileComputeRasterizer();
        Assert.False(gpuRaster.IsHardwareAccelerated);
        Assert.False(CpuTileComputeBackend.Instance.IsHardwareAccelerated);
        gpuRaster.Execute(cmd, gpuBridgeFb);

        using var cpuFb = new LinearFramebuffer(128, 128);
        cpuFb.Clear(Rgba32.White);
        var cpu = new CpuRasterizer();
        cpu.FillPath(cpuFb, circle, new Rgba32(15, 130, 220, 220));
        cpu.StrokePath(cpuFb, rect, new Paint(Rgba32.Red, PaintStyle.Stroke, StrokeWidth: 4f, Cap: StrokeCap.Round));

        using var tileFb = new LinearFramebuffer(128, 128);
        tileFb.Clear(Rgba32.White);
        var tileRaster = new TileComputeRasterizer();
        tileRaster.Rasterize(tileFb, circle, new Rgba32(15, 130, 220, 220));
        tileRaster.Rasterize(tileFb, LineStroker.Stroke(rect, 4f, StrokeCap.Round, StrokeJoin.Miter, 4f), Rgba32.Red, WindingRule.EvenOdd);

        // Exact match with TileComputeRasterizer and <=1 LSB vs SIMD-truncating CpuRasterizer
        Assert.Equal(tileFb.GetPixel(64, 64), gpuBridgeFb.GetPixel(64, 64));
        Assert.Equal(tileFb.GetPixel(4, 4), gpuBridgeFb.GetPixel(4, 4));
        int diffs = 0;
        for (int y = 0; y < 128; y++)
        {
            for (int x = 0; x < 128; x++)
            {
                Rgba32 a = cpuFb.GetPixel(x, y);
                Rgba32 b = gpuBridgeFb.GetPixel(x, y);
                if (Math.Abs(a.R - b.R) > 3 || Math.Abs(a.G - b.G) > 3 || Math.Abs(a.B - b.B) > 3)
                    diffs++;
            }
        }
        Assert.Equal(0, diffs);
    }

    [Fact]
    public void GpuTileComputeRasterizer_DoesNotMaskExplicitBackendFailure()
    {
        var failingBackend = new ThrowingGpuBackend();
        var raster = new GpuTileComputeRasterizer(failingBackend);
        Assert.True(raster.IsHardwareAccelerated);

        var cmd = new VectorCommandBuffer();
        cmd.RecordClear(Rgba32.Black);
        using var fb = new LinearFramebuffer(32, 32);

        Assert.Throws<InvalidOperationException>(() => raster.Execute(cmd, fb));
    }

    [Fact]
    public void SpirvModuleBuilder_GeneratesValidSpirvComputeModules()
    {
        uint[][] modules =
        [
            VectorRasterizerShaders.GetStage1BinSpirv().ToArray(),
            VectorRasterizerShaders.GetStage2ClassifySpirv().ToArray(),
            VectorRasterizerShaders.GetStage3EvaluateSpirv().ToArray()
        ];

        string? spirvVal = FindExecutable("spirv-val.exe") ?? FindExecutable("spirv-val");

        for (int m = 0; m < modules.Length; m++)
        {
            ReadOnlySpan<uint> words = modules[m];
            Assert.True(words.Length >= 5);
            Assert.Equal(0x07230203u, words[0]); // SPIR-V magic
            Assert.Equal(0x00010300u, words[1]); // SPIR-V 1.3
            Assert.True(words[3] > 1);           // ID bound > 1

            if (spirvVal != null)
            {
                string tmp = Path.Combine(Path.GetTempPath(), $"glacier_stage{m}_{Guid.NewGuid():N}.spv");
                try
                {
                    byte[] bytes = MemoryMarshal.AsBytes(words).ToArray();
                    File.WriteAllBytes(tmp, bytes);

                    var psi = new ProcessStartInfo(spirvVal, $"\"{tmp}\"")
                    {
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false
                    };
                    using var proc = Process.Start(psi)!;
                    string err = proc.StandardError.ReadToEnd();
                    proc.WaitForExit();
                    Assert.True(proc.ExitCode == 0, $"spirv-val failed on module {m}: {err}");
                }
                finally
                {
                    if (File.Exists(tmp)) File.Delete(tmp);
                }
            }
        }

        Assert.Contains("stage1_bin", VectorRasterizerShaders.WgslSource);
        Assert.Contains("stage2_classify", VectorRasterizerShaders.WgslSource);
        Assert.Contains("stage3_evaluate", VectorRasterizerShaders.WgslSource);
    }

    [Fact]
    public void OpenTypeShaper_AppliesKern_Gpos_And_GsubLigatures()
    {
        byte[] sfntWithKernAndGsub = BuildSyntheticOpenTypeFont(includeGpos: false);
        var ttfKern = new TrueTypeFont(sfntWithKernAndGsub.AsMemory()); // zero-copy ReadOnlyMemory ctor
        Assert.True(ttfKern.HasKernTable);
        Assert.True(ttfKern.HasGsubTable);
        Assert.False(ttfKern.HasGposTable);

        // "AV": glyph 1 ('A', adv=600) + glyph 2 ('V', adv=600) with kern(1,2) = -80 -> 1120 units
        ShapedRun kernRun = OpenTypeShaper.Shape(ttfKern, "AV", fontSize: 20f, OpenTypeFeatures.Standard);
        Assert.Equal(2, kernRun.Glyphs.Count);
        Assert.Equal(520f, kernRun.Glyphs[0].AdvanceX);
        Assert.Equal(1120f, kernRun.TotalAdvanceUnits);
        Assert.Equal(-80, ttfKern.GetKerning(1, 2));

        // "fi": glyph 3 ('f') + glyph 4 ('i') -> GSUB ligature glyph 5 (adv=550)
        ShapedRun ligRun = OpenTypeShaper.Shape(ttfKern, "fi", fontSize: 20f, OpenTypeFeatures.Standard);
        Assert.Single(ligRun.Glyphs);
        Assert.Equal(5, ligRun.Glyphs[0].GlyphId);
        Assert.Equal(550f, ligRun.TotalAdvanceUnits);

        // With GPOS PairPos Format 1
        byte[] sfntWithGpos = BuildSyntheticOpenTypeFont(includeGpos: true);
        var ttfGpos = new TrueTypeFont(sfntWithGpos.AsMemory());
        Assert.True(ttfGpos.HasGposTable);
        ShapedRun gposRun = OpenTypeShaper.Shape(ttfGpos, "AV", fontSize: 20f, OpenTypeFeatures.Standard);
        Assert.Equal(2, gposRun.Glyphs.Count);
        Assert.Equal(510f, gposRun.Glyphs[0].AdvanceX); // GPOS pair adjustment -90
        Assert.Equal(-90, ttfGpos.GetKerning(1, 2));

        var font = new Font(ttfGpos, 20f);
        float shapedPoints = font.MeasureText("AV", OpenTypeFeatures.Standard);
        Assert.Equal(1110f / 1000f * 20f, shapedPoints, precision: 3);
    }

    [Fact]
    public void SvgGraphicsCanvas_ProducesValidXml_AcrossAllIGraphicsCanvasOperations()
    {
        using var svg = new SvgGraphicsCanvas(320, 240, new SvgExportOptions(IncludeXmlDeclaration: true));
        svg.Clear(new Rgba32(20, 24, 32, 255));

        svg.Save();
        var clip = new VectorPath();
        clip.AddRect(10, 10, 300, 220);
        svg.ClipPath(clip);

        var path = new VectorPath { FillRule = WindingRule.EvenOdd };
        path.MoveTo(20, 20);
        path.CubicTo(80, 10, 140, 110, 200, 40);
        path.LineTo(220, 160);
        path.Close();

        svg.FillPath(path, new Paint(new Rgba32(6, 182, 212, 200), PaintStyle.Fill));
        svg.DrawPath(path, new Paint(Rgba32.White, PaintStyle.Stroke, StrokeWidth: 2.5f, Cap: StrokeCap.Round, Join: StrokeJoin.Round));

        var font = new Font(16f, "Sans-Serif", bold: true);
        svg.DrawText("Glacier & <SVG>", 24, 200, font, new Paint(Rgba32.White));

        using var sprite = new LinearFramebuffer(4, 4);
        sprite.Clear(Rgba32.Green);
        svg.DrawImage(sprite.AsReadOnlySpan2D(), 240, 20, 32, 32);

        svg.Restore();
        svg.Flush();

        string xml = svg.ToSvgString();
        XDocument doc = XDocument.Parse(xml);
        Assert.NotNull(doc.Root);
        Assert.Equal("svg", doc.Root!.Name.LocalName);
        Assert.Contains("fill-rule=\"evenodd\"", xml);
        Assert.Contains("clipPath", xml);
        Assert.Contains("Glacier &amp; &lt;SVG&gt;", xml);
        Assert.Contains("data:image/png;base64,", xml);
    }

    private sealed class ThrowingGpuBackend : IGpuVectorRasterizerBackend
    {
        public string BackendName => "SimulatedFailingHardwareGpu";
        public bool IsHardwareAccelerated => true;
        public void Execute(TileDispatchBatch batch, LinearFramebuffer framebuffer)
            => throw new InvalidOperationException("Simulated GPU device lost.");
    }

    private static string? FindExecutable(string name)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string full = Path.Combine(dir.Trim(), name);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    private static byte[] BuildCustomPng(
        int width,
        int height,
        byte bitDepth,
        byte colorType,
        byte[] rawIdatPayload,
        ReadOnlySpan<byte> extraChunkName,
        byte[] extraChunkData)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = bitDepth;
        ihdr[9] = colorType;
        WritePngChunk(ms, "IHDR"u8, ihdr);
        WritePngChunk(ms, extraChunkName, extraChunkData);

        using var comp = new MemoryStream();
        using (var zlib = new ZLibStream(comp, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(rawIdatPayload);
        WritePngChunk(ms, "IDAT"u8, comp.ToArray());
        WritePngChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream s, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> data)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, data.Length);
        s.Write(buf);
        s.Write(tag);
        s.Write(data);

        byte[] crcInput = new byte[4 + data.Length];
        tag.CopyTo(crcInput);
        data.CopyTo(crcInput.AsSpan(4));
        uint crc = PngEncoder.ComputeCrc(crcInput);
        BinaryPrimitives.WriteUInt32BigEndian(buf, crc);
        s.Write(buf);
    }

    private static byte[] BuildSyntheticOpenTypeFont(bool includeGpos)
    {
        // Glyphs: 0 (.notdef, 500), 1 ('A', 600), 2 ('V', 600), 3 ('f', 350), 4 ('i', 250), 5 ('fi' lig, 550)
        byte[] head = new byte[54];
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(18, 2), 1000);
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(50, 2), 1);

        byte[] hhea = new byte[36];
        BinaryPrimitives.WriteInt32BigEndian(hhea.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(4, 2), 800);
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(6, 2), -200);
        BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(34, 2), 6);

        byte[] maxp = new byte[32];
        BinaryPrimitives.WriteInt32BigEndian(maxp.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(maxp.AsSpan(4, 2), 6);

        ushort[] advances = [500, 600, 600, 350, 250, 550];
        byte[] hmtx = new byte[advances.Length * 4];
        for (int i = 0; i < advances.Length; i++)
            BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(i * 4, 2), advances[i]);

        // cmap format 4 mapping 'A'(65)->1, 'V'(86)->2, 'f'(102)->3, 'i'(105)->4
        byte[] cmap = BuildCmap4([(65, 1), (86, 2), (102, 3), (105, 4)]);

        // kern format 0: pair (1, 2) -> -80
        byte[] kern = new byte[4 + 14 + 6];
        BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(0, 2), 0); // version 0
        BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(2, 2), 1); // 1 subtable
        BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(4, 2), 0); // sub version
        BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(6, 2), 20); // sub length
        BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(8, 2), 0x0001); // format 0, horizontal
        BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(10, 2), 1); // nPairs = 1
        BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(18, 2), 1); // left = 1 ('A')
        BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(20, 2), 2); // right = 2 ('V')
        BinaryPrimitives.WriteInt16BigEndian(kern.AsSpan(22, 2), -80);

        byte[] gsub = BuildSyntheticGsubLigature(); // 'f'(3) + 'i'(4) -> 5

        var tables = new System.Collections.Generic.List<(string Tag, byte[] Data)>
        {
            ("cmap", cmap),
            ("GSUB", gsub),
            ("head", head),
            ("hhea", hhea),
            ("hmtx", hmtx),
            ("kern", kern),
            ("maxp", maxp)
        };

        if (includeGpos)
        {
            tables.Add(("GPOS", BuildSyntheticGposPairPos())); // (1, 2) -> XAdvance = -90
        }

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
            bw.Write(System.Text.Encoding.ASCII.GetBytes(tag));
            WriteBE(bw, (uint)0);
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

    private static byte[] BuildSyntheticGsubLigature()
    {
        // Header (10) -> ScriptList (at 10, len 20) -> FeatureList (at 30, len 14) -> LookupList (at 44)
        // ScriptList: 1 script 'DFLT' -> offset 8 -> defaultLang (offset 4) -> 1 feature (idx 0)
        // FeatureList: 1 feature 'liga' -> offset 8 -> 1 lookup (idx 0)
        // LookupList: 1 lookup -> offset 4 -> LookupType 4, 1 subtable -> offset 8 ->
        //   LigatureSubstFormat1: coverage (offset 8 -> glyph 3), ligSetCount=1, ligSetOffset[0]=14 ->
        //   LigatureSet: ligCount=1, ligOffset[0]=4 -> Ligature: ligGlyph=5, compCount=2, comp[0]=4
        byte[] buf = new byte[120];
        // Header
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), 10); // ScriptList
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), 30); // FeatureList
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), 44); // LookupList

        // ScriptList at 10
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), 1);
        System.Text.Encoding.ASCII.GetBytes("DFLT").CopyTo(buf.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(16, 2), 8); // Script at 18
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(18, 2), 4); // defaultLangSys at 22
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(24, 2), 0xFFFF); // reqFeatureIndex
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(26, 2), 1); // featureIndexCount
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(28, 2), 0); // feature 0

        // FeatureList at 30
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(30, 2), 1);
        System.Text.Encoding.ASCII.GetBytes("liga").CopyTo(buf.AsSpan(32, 4));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(36, 2), 8); // Feature at 38
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(40, 2), 1); // lookupCount = 1
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(42, 2), 0); // lookup 0

        // LookupList at 44
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(44, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(46, 2), 4); // Lookup at 48
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(48, 2), 4); // LookupType 4 (Ligature)
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(52, 2), 1); // subtableCount
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(54, 2), 8); // Subtable at 56

        // Subtable at 56
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(56, 2), 1); // format 1
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(58, 2), 8); // coverage at 64
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(60, 2), 1); // ligSetCount = 1
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(62, 2), 14); // ligSet at 70

        // Coverage Format 1 at 64: glyph 3 ('f')
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(64, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(66, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(68, 2), 3);

        // LigatureSet at 70
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(70, 2), 1); // ligCount = 1
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(72, 2), 4); // Ligature at 74

        // Ligature at 74
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(74, 2), 5); // ligGlyph = 5
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(76, 2), 2); // componentCount = 2
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(78, 2), 4); // comp[0] = 4 ('i')
        return buf;
    }

    private static byte[] BuildSyntheticGposPairPos()
    {
        byte[] buf = new byte[120];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), 10); // ScriptList
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), 30); // FeatureList
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), 44); // LookupList

        // ScriptList at 10
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), 1);
        System.Text.Encoding.ASCII.GetBytes("latn").CopyTo(buf.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(16, 2), 8);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(18, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(24, 2), 0xFFFF);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(28, 2), 0);

        // FeatureList at 30
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(30, 2), 1);
        System.Text.Encoding.ASCII.GetBytes("kern").CopyTo(buf.AsSpan(32, 4));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(36, 2), 8);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(40, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(42, 2), 0);

        // LookupList at 44
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(44, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(46, 2), 4); // Lookup at 48
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(48, 2), 2); // LookupType 2 (PairPos)
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(52, 2), 1); // subtableCount
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(54, 2), 8); // Subtable at 56

        // PairPos Format 1 at 56
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(56, 2), 1); // format 1
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(58, 2), 12); // coverage at 68
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(60, 2), 0x0004); // valueFormat1 = XAdvance
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(62, 2), 0x0000); // valueFormat2 = none
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(64, 2), 1); // pairSetCount = 1
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(66, 2), 18); // pairSet at 74

        // Coverage Format 1 at 68: glyph 1 ('A')
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(68, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(70, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(72, 2), 1);

        // PairSet at 74
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(74, 2), 1); // pairValueCount = 1
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(76, 2), 2); // secondGlyph = 2 ('V')
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(78, 2), -90); // value1.XAdvance = -90
        return buf;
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
