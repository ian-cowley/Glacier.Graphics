# Tutorial: Getting Started with Glacier.Graphics

This guide walks through building `Glacier.Graphics`, drawing vector shapes and text onto an in-memory bitmap canvas, and exporting PNG, JPEG, lossless WebP, SVG, and PDF files in pure managed C#.

## Prerequisites

- **.NET 10 SDK** installed on Windows, Linux, or macOS.
- Repository cloned locally (or a new console app with `dotnet add package Glacier.Graphics`).

## Step 1: Build and Verify the Test Suite

From the `Glacier.Graphics` root directory:

```powershell
dotnet build Glacier.Graphics.slnx -c Release -p:NuGetAudit=false
dotnet test Glacier.Graphics.slnx -c Release --no-build -p:NuGetAudit=false
```

## Step 2: Draw a Path and Export PNG, JPEG, WebP, SVG, and PDF

Create a console project, install `Glacier.Graphics`, and render a curved path across `CpuGraphicsCanvas`, `SvgGraphicsCanvas`, and `PdfGraphicsCanvas`:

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
canvas.Clear(new Rgba32(15, 16, 20, 255));

var path = new VectorPath();
path.MoveTo(60, 80);
path.CubicTo(160, 20, 320, 260, 440, 120);
path.LineTo(520, 340);
path.Close();

var fill = new Paint(new Rgba32(6, 182, 212, 200), PaintStyle.Fill);
var stroke = new Paint(Rgba32.White, PaintStyle.Stroke, StrokeWidth: 3f, Cap: StrokeCap.Round);
canvas.FillPath(path, fill);
canvas.DrawPath(path, stroke);

var font = new Font(size: 24f, familyName: "Sans-Serif");
canvas.DrawText("Glacier.Graphics", x: 60, y: 420, font, new Paint(Rgba32.White));

using (var png = File.Create("scene.png"))
    PngEncoder.Encode(canvas.Framebuffer, png);

File.WriteAllBytes("scene.jpg", JpegEncoder.Encode(canvas.Framebuffer, quality: 90));
File.WriteAllBytes("scene.webp", WebpEncoder.EncodeLossless(canvas.Framebuffer));

using var svg = new SvgGraphicsCanvas(800, 600);
svg.Clear(new Rgba32(15, 16, 20, 255));
svg.FillPath(path, fill);
svg.DrawPath(path, stroke);
svg.DrawText("Glacier.Graphics", 60, 420, font, new Paint(Rgba32.White));
svg.Save("scene.svg");

using var doc = new PdfDocument();
var page = doc.AddPage(width: 595.28f, height: 841.89f);
using (var pdf = new PdfGraphicsCanvas(doc, page))
{
    pdf.FillPath(path, fill);
    pdf.DrawText("Glacier.Graphics Report", 60, 740, font, new Paint(Rgba32.Black));
}
File.WriteAllBytes("scene.pdf", doc.Save());
```

## Step 3: Explore Further

- Read [Tutorial 02: v2.0.0 Deep Dive](02_v2_deep_dive.md) for `VectorCommandBuffer`, `GpuTileComputeRasterizer`, `OpenTypeShaper`, `SvgGraphicsCanvas`, RFC 2083 PNG options, `JpegEncoder`, and lossless `VP8L` WebP.
- Read [`docs/manual.md`](../manual.md) for `TileComputeRasterizer`, `VectorCommandBuffer`, `GpuTileComputeRasterizer`, `OpenTypeShaper`, `WebpEncoder`/`WebpDecoder`, `JpegEncoder`/`JpegDecoder`, and `TinyPdfCreate.Markdown`.
- Read [`docs/benchmarks.md`](../benchmarks.md) to run the Release SIMD, codec, and export benchmarks locally.
