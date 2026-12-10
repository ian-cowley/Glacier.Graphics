![Glacier.Graphics Banner](assets/banner.jpg)

# Glacier.Graphics

[![Tests](https://img.shields.io/badge/tests-80%2F80%20passing-brightgreen.svg)]()
[![Platform](https://img.shields.io/badge/platform-Windows%20%7C%20Linux%20%7C%20macOS%20%7C%20Android%20%7C%20iOS-blue.svg)]()
[![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)](https://dotnet.microsoft.com/)
[![Native AOT](https://img.shields.io/badge/Native%20AOT-Compatible-brightgreen.svg)](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](LICENSE)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)

`Glacier.Graphics` is a pure managed C# 2D graphics library for .NET 10+. It gives .NET developers vector path rendering, anti-aliased software rasterization, TrueType font loading, PNG/JPEG codecs, and PDF 1.7 document export without bundling native C++ binaries.

Instead of shipping platform-specific shared libraries (`libSkiaSharp`, FreeType, `libpng`, or `libjpeg-turbo`) or paying P/Invoke marshalling overhead on every draw call, your application links one Native AOT-compatible managed assembly that accelerates curve math, filtering, and pixel compositing directly with .NET SIMD intrinsics.

## Install

```bash
dotnet add package Glacier.Graphics
```

Target framework: `net10.0` (Native AOT compatible, zero external NuGet or native runtime dependencies).

## Quick Start

Draw a curve-filled shape and text onto an in-memory bitmap canvas, save it as PNG, and export a matching PDF page:

```csharp
using System.IO;
using Glacier.Graphics;
using Glacier.Graphics.Codecs.Png;
using Glacier.Graphics.Pdf;
using Glacier.Graphics.Text;
using Glacier.Graphics.Vector;

using var canvas = new CpuGraphicsCanvas(width: 800, height: 600);
canvas.Clear(new Rgba32(25, 28, 36, 255));

var path = new VectorPath();
path.MoveTo(50, 50);
path.CubicTo(100, 20, 200, 180, 250, 50);
path.LineTo(300, 200);
path.Close();

var fillPaint = new Paint(new Rgba32(0, 220, 255, 180), PaintStyle.Fill);
canvas.FillPath(path, fillPaint);

var strokePaint = new Paint(
    new Rgba32(255, 255, 255, 255),
    PaintStyle.Stroke,
    StrokeWidth: 3.5f,
    Cap: StrokeCap.Round,
    Join: StrokeJoin.Miter);
canvas.DrawPath(path, strokePaint);

var font = new Font(size: 24f, familyName: "Sans-Serif");
canvas.DrawText("Glacier.Graphics", x: 50, y: 120, font, new Paint(Rgba32.White));

using (var pngStream = File.Create("output.png"))
{
    PngEncoder.Encode(canvas.Framebuffer, pngStream);
}

using var doc = new PdfDocument();
var page = doc.AddPage(width: 595.28f, height: 841.89f);
using (var pdfCanvas = new PdfGraphicsCanvas(doc, page))
{
    pdfCanvas.FillPath(path, fillPaint);
    pdfCanvas.DrawText("Glacier.Graphics Report", 50, 760, font, new Paint(Rgba32.Black));
}
File.WriteAllBytes("report.pdf", doc.Save());
```

## What You Can Do

- **Unified 2D Canvas (`IGraphicsCanvas`)**: Share drawing code across an in-memory RGBA32/BGRA32 bitmap target (`CpuGraphicsCanvas`) and a resolution-independent PDF target (`PdfGraphicsCanvas`).
- **Vector Paths & Geometry**: Build contours with `MoveTo`, `LineTo`, `QuadTo`, `CubicTo`, rectangles, ovals, circles, stroke expansion (`Miter`/`Round`/`Bevel` joins, `Butt`/`Square`/`Round` caps, dashed patterns), and Sutherland-Hodgman polygon clipping.
- **CPU Software Rasterizers**: Choose between the multi-core SIMD scanline rasterizer (`CpuRasterizer`) and the parallel `16x16` tile compute rasterizer (`TileComputeRasterizer`) with `NonZero` and `EvenOdd` winding rules.
- **TrueType Text & Glyph Atlas**: Parse `.ttf` SFNT tables (`head`, `maxp`, `hhea`, `hmtx`, `loca`, `glyf`, `cmap` format 4 and 12), rasterize sub-pixel outlines with `LcdGlyphRasterizer`, and cache glyphs in an LRU R8 `GlyphAtlas`.
- **SIMD Image Codecs**: Encode and decode 8-bit PNG images (`PngEncoder`/`PngDecoder`) with CRC-32 validation and decompression limits, and decode baseline JPEGs (`4:4:4`, `4:2:2`, `4:4:0`, `4:2:0`, grayscale, restart markers) with `JpegDecoder`.
- **Vector PDF 1.7 Export**: Emit Flate-compressed content streams, vector paths, ASCIIHex inline RGB images, Standard 14 or embedded `.ttf` fonts, ExtGState alpha blend modes, fluent page layouts (`PdfBuilder` / `TinyPdfCreate`), and Markdown-to-PDF conversion.

## Platform & Compatibility

- **Runtime**: .NET 10.0 (`net10.0`), Native AOT compatible, pure managed C#.
- **SIMD Acceleration**: Uses AVX-512F (`Vector512<float>`) and AVX2 (`Vector256<float>`) when supported by the host CPU, with automatic scalar fallbacks on other architectures (ARM64, x64 without AVX2/AVX-512).
- **Current Format Scope**: Font outlines support TrueType `glyf`/`loca` tables (CFF `.otf` outlines are not parsed yet). `CpuGraphicsCanvas` composites grayscale R8 glyph coverage from `GlyphAtlas`. `PdfDocument` embeds full raw `.ttf` bytes when a `TrueTypeFont` is attached rather than subsetting glyphs.

## Benchmarks

Measured in Release on Windows 11 with .NET 10.0.15 and an AMD Ryzen AI 9 HX 370 (`Glacier.Graphics.Benchmarks` direct runner). See [Benchmark Report](docs/benchmarks.md) for machine specs, full breakdown, and reproduction commands.

| Workload | Measured Result | Throughput |
| :--- | :--- | :--- |
| Cubic Bézier evaluation (`100,000` pts, AVX-512 FMA) | `0.021 ms` | `4,681.1 M pts/s` (`8.07x` vs scalar) |
| `CpuRasterizer` fill (`800x600` oval) | `0.124 ms/frame` | `8,086.0 FPS` |
| `TileComputeRasterizer` fill (`800x600` oval) | `0.872 ms/frame` | `1,147.1 FPS` |
| PNG encode / decode (`512x512` RGBA32) | `0.31 ms` / `1.00 ms` | `13.9 KB` output / `1,000.9 FPS` decode |
| JPEG AAN 8x8 IDCT / YCbCr-to-RGBA (`64`-sample block) | `22.8 ns` / `28.0 ns` | `43.89 M` / `35.70 M` blocks/s |
| `PdfDocument` (`10`-page vector + text report) | `0.095 ms/doc` | `10,485.8 docs/sec` (`5.18 KB`) |
| `TinyPdfCreate.Markdown` (Markdown-to-PDF) | `0.080 ms/doc` | `12,576.1 docs/sec` (`2.52 KB`) |

## Documentation

- [User Manual](docs/manual.md) — Complete guide to canvases, vector paths, rasterizers, codecs, fonts, and PDF generation
- [Architecture](docs/architecture.md) — Internal pipelines, SIMD vectorization, framebuffer layout, and PDF binary serialization
- [Benchmarks](docs/benchmarks.md) — Reproducible Release measurements and BenchmarkDotNet options
- [Changelog](CHANGELOG.md) — Release history from `v1.0.0` through `v1.2.2`

## License & Credits

Licensed under the [MIT License](LICENSE). Copyright (c) 2026 Ian Cowley.

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
