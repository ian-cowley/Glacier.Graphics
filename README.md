![Glacier.Graphics Banner](assets/banner.jpg)

# Glacier.Graphics

[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](LICENSE)
[![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)](https://dotnet.microsoft.com/)
[![Native AOT](https://img.shields.io/badge/Native%20AOT-Ready-brightgreen.svg)](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
[![NuGet](https://img.shields.io/nuget/v/Glacier.Graphics.svg)](https://www.nuget.org/packages/Glacier.Graphics/)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)
[![Glacier Ecosystem](https://img.shields.io/badge/Glacier-Ecosystem-0891b2.svg)](https://github.com/ian-cowley/Glacier.Ecosystem)

`Glacier.Graphics` (`v2.1.0`) gives .NET developers 2D vector path rendering, anti-aliased software rasterization, a tile-compute GPU rasterizer bridge, OpenType text shaping, PNG/JPEG/lossless WebP codecs, and vector SVG & PDF 1.7 export in one pure managed C# assembly.

Instead of bundling native shared libraries (`libSkiaSharp`, FreeType, `libpng`, `libjpeg-turbo`, `libwebp`) or paying P/Invoke overhead on every draw call, your application links one Native AOT-compatible assembly with zero external dependencies and AVX-512, AVX2, and ARM64 NEON (`AdvSimd`) curve, scan, DCT, and pixel kernels.

![Glacier.Graphics Architecture](assets/architecture.jpg)

## Quick Start

```powershell
dotnet add package Glacier.Graphics
```

Draw a Bezier path and text onto a bitmap canvas, save PNG / JPEG / lossless WebP outputs, and export matching vector SVG and PDF pages:

```csharp
using System.IO;
using Glacier.Graphics;
using Glacier.Graphics.Codecs.Jpeg;
using Glacier.Graphics.Codecs.Png;
using Glacier.Graphics.Codecs.Webp;
using Glacier.Graphics.Pdf;
using Glacier.Graphics.Svg;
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

File.WriteAllBytes("output.png", PngEncoder.Encode(canvas.Framebuffer));
File.WriteAllBytes("output.jpg", JpegEncoder.Encode(canvas.Framebuffer, quality: 90));
File.WriteAllBytes("output.webp", WebpEncoder.EncodeLossless(canvas.Framebuffer));

using var svg = new SvgGraphicsCanvas(800, 600);
svg.FillPath(path, fillPaint);
svg.DrawText("Glacier.Graphics", 50, 120, font, new Paint(Rgba32.Black));
svg.Save("output.svg");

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
| **Unified Canvas (`IGraphicsCanvas`)** | `CpuGraphicsCanvas` (RGBA32/BGRA32), `SvgGraphicsCanvas` (SVG 1.1/2.0), and `PdfGraphicsCanvas` (PDF 1.7) | Share one drawing path across bitmaps, vector SVGs, and resolution-independent PDFs |
| **Vector Paths & Clipping** | `VectorPath` (`MoveTo`, `LineTo`, `QuadTo`, `CubicTo`), stroke joins/caps, dashes | Sutherland-Hodgman polygon clipping and AVX-512 FMA curve evaluation |
| **Software & Tile-Compute Rasterizers** | `CpuRasterizer` (SIMD scanline), `TileComputeRasterizer` (`16x16` tiles), `VectorCommandBuffer`, `GpuTileComputeRasterizer`, `IGpuVectorRasterizerBackend` | `NonZero` and `EvenOdd` winding rules with embedded SPIR-V 1.3 & WGSL shaders and multi-core CPU fallback |
| **Fonts & OpenType Shaping** | `.ttf` SFNT parser (`ReadOnlyMemory<byte>` zero-copy), `OpenTypeShaper` (`kern`/`GPOS`/`GSUB`), `WoffDecoder` (WOFF 1.0/2.0, bare CFF), `AdobeGlyphList`, `LcdGlyphRasterizer`, LRU `GlyphAtlas` | Pair kerning, ligature substitution, and subpixel LCD coverage without native FreeType/HarfBuzz |
| **Image Codecs** | Full RFC 2083 PNG (1/2/4/8/16-bit, grayscale, grayscale+alpha, indexed `PLTE`+`tRNS`, RGB, RGBA, Adam7), baseline `JpegEncoder`/`JpegDecoder` (`4:4:4`/`4:2:2`/`4:2:0`), lossless WebP (`VP8L`) `WebpEncoder`/`WebpDecoder` | Pure managed zero-dependency AOT codecs with `ReadOnlyMemory<byte>` zero-copy paths and SIMD kernels |

## Benchmarks

Measured in Release on Windows 11 (`.NET 10.0.15`, `AMD Ryzen AI 9 HX 370`):

| Workload | Measured Result | Throughput |
| :--- | :--- | :--- |
| Cubic Bezier evaluation (`100,000` pts, AVX-512 FMA) | `0.021 ms` | `4,795.5 M pts/s` (`8.55x` vs scalar) |
| `CpuRasterizer` / `GpuTileComputeRasterizer` (`800x600` oval) | `0.129 ms` / `0.361 ms` | `7,766.7 FPS` / `2,768.5 FPS` |
| PNG encode / decode (`512x512` RGBA32) | `0.33 ms` / `0.79 ms` | `13.9 KB` / `1,260.2 FPS` decode |
| JPEG encode / decode (`512x512` Q85 `4:2:0`) | `6.23 ms` / `10.59 ms` | `17.9 KB` / `94.5 FPS` decode |
| Lossless WebP (`VP8L`) encode / decode (`512x512`) | `7.93 ms` / `5.33 ms` | `187.5 FPS` decode |
| `PdfDocument` (`10`-page vector + text) / `SvgGraphicsCanvas` (`800x600`) | `0.100 ms` / `0.021 ms` | `9,971.0` docs/sec / `460 bytes` |

Measured in Release on Apple M6 (`macOS 27.3.0`, `.NET 10.0.16` `Arm64`, `AdvSimd` medians):

| ARM64 NEON Kernel | Shape / Scope | Median Latency | Throughput |
| :--- | :--- | ---: | :--- |
| `JpegAanFdct` / `JpegAanIdct` (`8x8`) | `16,384` blocks | `0.2282 ms` / `0.2452 ms` | **71.80 / 66.81 M blocks/s** |
| `PngFilters` Up reconstruct / Paeth apply | `1920x1080` RGBA | `0.2424 ms` / `1.0894 ms` | **34.22 GB/s** / **7.614 GB/s** |
| `SubgroupPrefixSum` (`subgroup_exclusive_add_32`) | `4 MiB` `uint32` | `0.1096 ms` | **38.25 GB/s** (`3.50x` vs scalar) |

## Go Deeper

- [Tutorial 01: Getting Started](docs/tutorials/01_getting_started.md) — create your first vector scene and export PNG, JPEG, WebP, SVG, and PDF outputs
- [User Manual](docs/manual.md) — canvases, `VectorPath`, rasterizers, tile-compute GPU bridge, PNG/JPEG/WebP codecs, OpenType shaping, SVG, and PDF generation
- [Architecture](docs/architecture.md) — internal pipelines, SIMD vectorization, command buffers, SPIR-V/WGSL compute shaders, and PDF/SVG serialization
- [Benchmarks](docs/benchmarks.md), [v2.0.0 Upgrade Plan](docs/V2_UPGRADE_PLAN.md), and [Changelog](CHANGELOG.md) — BenchmarkDotNet reproduction and release history (`v1.0.0`–`v2.1.0`)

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
