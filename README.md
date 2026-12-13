![Glacier.Graphics Banner](assets/banner.jpg)

# Glacier.Graphics

[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](LICENSE)
[![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)](https://dotnet.microsoft.com/)
[![Native AOT](https://img.shields.io/badge/Native%20AOT-Ready-brightgreen.svg)](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
[![NuGet](https://img.shields.io/nuget/v/Glacier.Graphics.svg)](https://www.nuget.org/packages/Glacier.Graphics/)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)
[![Glacier Ecosystem](https://img.shields.io/badge/Glacier-Ecosystem-0891b2.svg)](https://github.com/ian-cowley/Glacier.Ecosystem)

`Glacier.Graphics` gives .NET developers 2D vector path rendering, anti-aliased software rasterization, TrueType font loading, PNG/JPEG codecs, and vector PDF 1.7 export in one pure managed C# assembly.

Instead of bundling native shared libraries (`libSkiaSharp`, FreeType, `libpng`, `libjpeg-turbo`) or paying P/Invoke overhead on every draw call, your application links one Native AOT-compatible assembly with zero external dependencies and AVX-512/AVX2 curve and pixel kernels.

![Glacier.Graphics Architecture](assets/architecture.jpg)

## Quick Start

```powershell
dotnet add package Glacier.Graphics
```

Draw a Bezier path and text onto a bitmap canvas, save a PNG, and export a matching vector PDF page:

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

var fillPaint = new Paint(new Rgba32(6, 182, 212, 180), PaintStyle.Fill);
canvas.FillPath(path, fillPaint);

var font = new Font(size: 24f, familyName: "Sans-Serif");
canvas.DrawText("Glacier.Graphics", x: 50, y: 120, font, new Paint(Rgba32.White));

using (var pngStream = File.Create("output.png"))
    PngEncoder.Encode(canvas.Framebuffer, pngStream);

using var doc = new PdfDocument();
var page = doc.AddPage(width: 595.28f, height: 841.89f);
using (var pdfCanvas = new PdfGraphicsCanvas(doc, page))
{
    pdfCanvas.FillPath(path, fillPaint);
    pdfCanvas.DrawText("Glacier.Graphics Report", 50, 760, font, new Paint(Rgba32.Black));
}
File.WriteAllBytes("report.pdf", doc.Save());
```

## Key Capabilities

| Area | What It Covers | Implementation Edge |
| :--- | :--- | :--- |
| **Unified Canvas (`IGraphicsCanvas`)** | `CpuGraphicsCanvas` (RGBA32/BGRA32) and `PdfGraphicsCanvas` (PDF 1.7) | Share one drawing path across bitmaps and resolution-independent PDFs |
| **Vector Paths & Clipping** | `VectorPath` (`MoveTo`, `LineTo`, `QuadTo`, `CubicTo`), stroke joins/caps, dashes | Sutherland-Hodgman polygon clipping and AVX-512 FMA curve evaluation |
| **Software Rasterizers** | `CpuRasterizer` (SIMD scanline) and `TileComputeRasterizer` (`16x16` tiles) | `NonZero` and `EvenOdd` winding rules with multi-core scaling |
| **Fonts & Image Codecs** | `.ttf` SFNT parser, `WoffDecoder` (WOFF 1.0/2.0, bare CFF), `AdobeGlyphList`, `LcdGlyphRasterizer`, LRU `GlyphAtlas`, PNG/JPEG codecs | Pure managed AOT codecs with CRC-32 checks and scalar fallbacks |

## Benchmarks

Measured in Release on Windows 11 (`.NET 10.0.15`, `AMD Ryzen AI 9 HX 370`):

| Workload | Measured Result | Throughput |
| :--- | :--- | :--- |
| Cubic Bezier evaluation (`100,000` pts, AVX-512 FMA) | `0.021 ms` | `4,681.1 M pts/s` (`8.07x` vs scalar) |
| `CpuRasterizer` fill (`800x600` oval) | `0.124 ms/frame` | `8,086.0 FPS` |
| PNG encode / decode (`512x512` RGBA32) | `0.31 ms` / `1.00 ms` | `13.9 KB` / `1,000.9 FPS` decode |
| `PdfDocument` (`10`-page vector + text) / `TinyPdfCreate.Markdown` | `0.095 ms` / `0.080 ms` | `10,485.8` / `12,576.1 docs/sec` |

## Go Deeper

- [Tutorial 01: Getting Started](docs/tutorials/01_getting_started.md) — create your first vector scene and export PNG and PDF outputs
- [User Manual](docs/manual.md) — canvases, `VectorPath`, rasterizers, PNG/JPEG codecs, fonts, and PDF generation
- [Architecture](docs/architecture.md) — internal pipelines, SIMD vectorization, framebuffer layout, and PDF serialization
- [Benchmarks](docs/benchmarks.md) and [Changelog](CHANGELOG.md) — BenchmarkDotNet reproduction and release history (`v1.0.0`–`v1.3.0`)

## Part of the Glacier Ecosystem

`Glacier.Graphics` is the foundational 2D rendering and export layer across the [Glacier Ecosystem](https://github.com/ian-cowley/Glacier.Ecosystem):

- [Glacier.Plot](https://github.com/ian-cowley/Glacier.Plot) — scientific and statistical charting built directly on `CpuGraphicsCanvas`
- [Glacier.Pdf](https://github.com/ian-cowley/Glacier.Pdf) — PDF reader, text extraction, and corrupt-`/ToUnicode` visual glyph recovery built on `Glacier.Graphics`
- [Glacier.Desktop](https://github.com/ian-cowley/Glacier.Desktop) — retained-mode desktop UI engine presenting `LinearFramebuffer` surfaces
- [Glacier.Game](https://github.com/ian-cowley/Glacier.Game) — 2D/3D ECS engine using `Glacier.Graphics` sprite batching and fonts
- [Glacier.Mobile](https://github.com/ian-cowley/Glacier.Mobile) — embeds `CpuGraphicsCanvas` inside cached `PlotView` framebuffers

## Credits & Support

Created by **Ian Cowley** — **[Glacier Software](https://glaciersoftware.dev/)** · MIT License ([LICENSE](LICENSE))  
Developed with Antigravity (Google DeepMind) and Claude.

- **Website & Docs:** [glaciersoftware.dev](https://glaciersoftware.dev/)
- **All Repositories:** [github.com/ian-cowley](https://github.com/ian-cowley)
- **GitHub Sponsors:** [github.com/sponsors/ian-cowley](https://github.com/sponsors/ian-cowley)
- **Buy Me a Coffee:** [buymeacoffee.com/glaciersoftware](https://buymeacoffee.com/glaciersoftware)
