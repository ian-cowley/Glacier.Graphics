# Glacier.Graphics User Manual

This manual covers all public APIs in `Glacier.Graphics` across its five subsystems: canvas rendering, vector geometry, software rasterization, PNG/JPEG codecs, TrueType text rendering, and PDF 1.7 generation.

## Table of Contents

1. [Colors, Geometry, and Canvas State (`IGraphicsCanvas`)](#1-colors-geometry-and-canvas-state-igraphicsCanvas)
2. [Vector Paths, Stroking, and Clipping (`Glacier.Graphics.Vector`)](#2-vector-paths-stroking-and-clipping-glaciergraphicsvector)
3. [Framebuffers and Rasterizers (`Glacier.Graphics.Raster`)](#3-framebuffers-and-rasterizers-glaciergraphicsraster)
4. [PNG and JPEG Image Codecs (`Glacier.Graphics.Codecs`)](#4-png-and-jpeg-image-codecs-glaciergraphicscodecs)
5. [TrueType Fonts, Glyph Atlas, and Text Measurement (`Glacier.Graphics.Text`)](#5-truetype-fonts-glyph-atlas-and-text-measurement-glaciergraphicstext)
6. [Vector PDF 1.7 and Markdown Export (`Glacier.Graphics.Pdf`)](#6-vector-pdf-17-and-markdown-export-glaciergraphicspdf)

---

## 1. Colors, Geometry, and Canvas State (`IGraphicsCanvas`)

Core value types live in the `Glacier.Graphics` namespace (`Models.cs`):

- `Rgba32` and `Bgra32`: 32-bit packed pixel structs with named constants (`Rgba32.Black`, `White`, `Red`, `Green`, `Blue`, `Yellow`, `Cyan`, `Magenta`, `Gray`, `Transparent`), factories (`FromRgb`, `FromRgba`, `FromFloat`), and conversions (`ToBgra32()`, `ToRgbaUint()`).
- `PointF`, `RectF`, and `Matrix3x2`: 2D coordinates (`+`, `-`, `*`, `/`, `Length()`, `Normalize()`), rectangles (`FromLTRB`, `Contains`, `IntersectsWith`, `Intersect`), and affine 2D transforms (`CreateTranslation`, `CreateScale`, `CreateRotation`, `Multiply`, `TransformPoint`).
- `Paint`: Immutable `readonly record struct` controlling `Color`, `Style` (`PaintStyle.Fill`, `Stroke`, `StrokeAndFill`), `StrokeWidth` (default `1.0f`), `Join` (`StrokeJoin.Miter`, `Round`, `Bevel`), `Cap` (`StrokeCap.Butt`, `Square`, `Round`), `AntiAlias`, and `MiterLimit` (default `4.0f`).
- `ReadOnlySpan2D<T>`: Non-allocating 2D view (`Width`, `Height`, `Stride`, `GetRowSpan(y)`, `[x, y]`) used by `IGraphicsCanvas.DrawImage`.

### `CpuGraphicsCanvas`

`CpuGraphicsCanvas` implements `IGraphicsCanvas` over a `LinearFramebuffer`:

```csharp
using var canvas = new CpuGraphicsCanvas(width: 1024, height: 768);
canvas.Clear(Rgba32.White);

canvas.Save();
canvas.ClipPath(clipRegionPath);
canvas.FillPath(shapePath, new Paint(Rgba32.Blue));
canvas.DrawPath(shapePath, new Paint(Rgba32.Black, PaintStyle.Stroke, StrokeWidth: 2f));
canvas.Restore();

canvas.DrawImage(spriteFramebuffer.AsReadOnlySpan2D(), x: 10, y: 10, width: 128, height: 128);
```

You can also wrap an externally owned `LinearFramebuffer` via `new CpuGraphicsCanvas(existingFramebuffer)`. When wrapping an external framebuffer, `canvas.Dispose()` leaves the framebuffer unmanaged memory intact so the caller keeps ownership.

> Note: `CpuGraphicsCanvas` tracks transform and clip state via `Save()` / `Restore()` and clips fills, strokes, text, and images against the intersected axis-aligned bounding rectangle of `ClipPath(path)`.

---

## 2. Vector Paths, Stroking, and Clipping (`Glacier.Graphics.Vector`)

### Building Paths (`VectorPath`)

`VectorPath` stores path verbs (`PathVerb.MoveTo`, `LineTo`, `QuadTo`, `CubicTo`, `Close`) and control points in contiguous arrays:

```csharp
var path = new VectorPath { FillRule = WindingRule.EvenOdd };
path.AddRect(20, 20, 200, 120);
path.AddCircle(cx: 120, cy: 80, radius: 40);
path.AddOval(x: 260, y: 40, width: 140, height: 90);
path.AddLine(10, 180, 400, 180);

path.Transform(Matrix3x2.CreateTranslation(15, 25));
RectF bounds = path.ComputeBounds();
List<List<PointF>> contours = path.Flatten(tolerance: 0.25f);
```

`VectorPath.Flatten(tolerance)` calls `BezierKernels.EvaluateQuadratic` and `BezierKernels.EvaluateCubic`, which automatically dispatch to `EvaluateCubicAvx512`, `EvaluateCubicVector256`, or scalar baselines based on vector length and CPU instruction support.

### Stroke Expansion and Dashing (`LineStroker`)

`LineStroker.Stroke` converts an open or closed `VectorPath` into a filled outline `VectorPath`:

```csharp
ReadOnlySpan<float> dash = [8f, 4f, 2f, 4f];
VectorPath dashedOutline = LineStroker.Stroke(
    path,
    strokeWidth: 4f,
    cap: StrokeCap.Round,
    join: StrokeJoin.Miter,
    miterLimit: 4f,
    dashPattern: dash,
    dashPhase: 0f);
```

Closed contours without a dash pattern emit outer and counter-wound inner contours so `EvenOdd` or `NonZero` fills carve interior holes properly.

### Polygon Clipping and Winding Tests (`PolygonClipper`)

`PolygonClipper` operates on `ReadOnlySpan<PointF>` without heap allocations on polygons up to the stackalloc threshold:

- `PolygonClipper.ClipToRect(input, rect, output)` clips a polygon against an axis-aligned `RectF`.
- `PolygonClipper.ClipConvex(subject, clipPolygon, output)` clips against an arbitrary convex polygon using Sutherland-Hodgman.
- `PolygonClipper.ComputeWindingNumber(pt, polygon)` and `PolygonClipper.IsPointInPolygon(pt, polygon, rule)` evaluate `NonZero` or `EvenOdd` containment.

---

## 3. Framebuffers and Rasterizers (`Glacier.Graphics.Raster`)

### `LinearFramebuffer`

`LinearFramebuffer` allocates zeroed native memory (`NativeMemory.AllocZeroed`) or wraps an existing `void*` pointer with explicit `stride`:

```csharp
using var fb = new LinearFramebuffer(1920, 1080);
fb.SetPixel(100, 100, Rgba32.Cyan);
Rgba32 pixel = fb.GetPixel(100, 100);
Span<Rgba32> row = fb.GetRowSpan(100);
Span<Rgba32> allPixels = fb.AsRgbaSpan();
ReadOnlySpan2D<Rgba32> view = fb.AsReadOnlySpan2D();
```

Use `GetRowSpan(y)` instead of `AsRgbaSpan()` when wrapping an external buffer whose `Stride > Width * 4`.

### `CpuRasterizer` and `TileComputeRasterizer`

Both rasterizers support `WindingRule.NonZero` and `WindingRule.EvenOdd` with analytical trapezoidal anti-aliasing:

```csharp
var cpu = new CpuRasterizer();
cpu.FillPath(fb, path, Rgba32.Blue, WindingRule.NonZero, clipRect: RectF.FromLTRB(0, 0, 800, 600));

var tile = new TileComputeRasterizer();
tile.Rasterize(fb, path, Rgba32.Green, WindingRule.EvenOdd);
```

- `CpuRasterizer` processes horizontal bands of 32 scanlines in parallel using SIMD scanline prefix sums (`Vector512<float>` / `Vector256<float>`) and straight-alpha Porter-Duff `SRC_OVER` span blending (`ColorBlend`).
- `TileComputeRasterizer` bins path segments into `16x16` pixel tiles across CPU cores via `Parallel.For`, classifies each tile (`Empty`, `Full`, or `Complex` with left-backdrop winding segments), and integrates signed trapezoidal coverage per pixel.

---

## 4. PNG and JPEG Image Codecs (`Glacier.Graphics.Codecs`)

### PNG (`Glacier.Graphics.Codecs.Png`)

`PngEncoder` writes RFC 2083 8-bit RGBA PNG datastreams (`IHDR`, `IDAT` with ZLIB Deflate and SIMD `Sub` filtering, `IEND`, and CRC-32 checksums):

```csharp
byte[] pngBytes = PngEncoder.Encode(fb);
using var decoded = PngDecoder.Decode(pngBytes);
```

`PngDecoder` supports 8-bit RGBA (color type `6`) and 8-bit RGB (color type `2`) PNG streams, validates every chunk's CRC-32, and enforces bounds against decompression bombs (`128,000,000` max pixels, `512 MB` max decompressed payload).

### JPEG (`Glacier.Graphics.Codecs.Jpeg`)

`JpegDecoder` decodes baseline DCT JPEG bitstreams into a `LinearFramebuffer`:

```csharp
byte[] jpegBytes = File.ReadAllBytes("photo.jpg");
using LinearFramebuffer image = JpegDecoder.Decode(jpegBytes);
```

Supported baseline features:
- Grayscale and 3-component YCbCr (`4:4:4`, `4:2:2`, `4:4:0`, and `4:2:0` subsampling with bilinear chroma upsampling)
- Quantization (`DQT`) and Huffman (`DHT`) tables with DRI/RST restart markers
- `Vector256<float>` AAN 8x8 IDCT (`JpegAanIdct.Transform8x8`) and SIMD YCbCr-to-RGBA conversion (`JpegColorTransform.ConvertBlock`)

---

## 5. TrueType Fonts, Glyph Atlas, and Text Measurement (`Glacier.Graphics.Text`)

### Loading and Measuring Fonts

`TrueTypeFont` parses SFNT tables directly from `.ttf` bytes (`head`, `maxp`, `hhea`, `hmtx`, `loca`, `glyf`, and `cmap` format `4` BMP or format `12` full Unicode):

```csharp
var typeface = new TrueTypeFont(File.ReadAllBytes("Inter-Regular.ttf"));
var font = new Font(typeface, size: 18f);

float widthPx = font.MeasureText("Hello Glacier");
double widthPdfPts = typeface.MeasureText("Hello Glacier", fontSize: 18.0);
int glyphId = typeface.GetGlyphIndex('G');
VectorPath outline = typeface.GetGlyphPath(glyphId);
```

If you construct `new Font(size: 16f, familyName: "Sans-Serif")` without a `TrueTypeFont`, `Font.EffectiveTypeface` resolves a cross-platform system font fallback (Arial/Segoe UI on Windows, DejaVu/Liberation on Linux, Helvetica/Arial on macOS) or falls back to proportional width estimation (`0.6 em` per character) if none is found.

> Current limitation: `TrueTypeFont` parses `glyf`/`loca` quadratic outlines; CFF `.otf` outlines are not yet supported.

### Subpixel Rasterizer and `GlyphAtlas`

- `LcdGlyphRasterizer.Rasterize(glyphPath, scale, fractionalX, rule)` quantizes horizontal subpixel shifts in `1/4`-pixel bins, supersamples `3x` horizontally, applies a 5-tap FIR filter, and applies gamma `2.2` correction to produce an `LcdGlyphBitmap`.
- `GlyphAtlas` packs the R8 luminance channel into shelves inside a dynamic buffer (default `2048x2048`) keyed by `(Typeface, FamilyName, Size, Bold, Italic, GlyphIndex, SubpixelBin)` with LRU eviction and hot-glyph compaction on capacity pressure. `CpuGraphicsCanvas.DrawText` composites this R8 coverage buffer onto the target `LinearFramebuffer`.

### Web Font Containers (`WoffDecoder`) and Adobe Glyph List (`AdobeGlyphList`)

`WoffDecoder` decodes WOFF 1.0 (zlib), WOFF 2.0 (Brotli plus transformed `glyf`/`loca` and `hmtx` reconstruction), and bare CFF font streams into standard SFNT bytes ready for `TrueTypeFont`:

```csharp
byte[] rawContainer = File.ReadAllBytes("Inter-Regular.woff2");
byte[] sfntBytes = WoffDecoder.NormalizeToSfnt(rawContainer);
var typeface = new TrueTypeFont(sfntBytes);
```

`WoffDecoder.EncodeWoff1(sfntBytes)` also packs raw SFNT fonts into WOFF 1.0 containers. `AdobeGlyphList.TryResolve(name, out string unicode)` (and `AdobeGlyphList.ResolveGlyphName(name)`) maps standard PostScript names, ligatures (`f_i`), variant suffixes (`A.sc`), and `uniXXXX` / `uXXXXX` codes into Unicode text.

---

## 6. Vector PDF 1.7 and Markdown Export (`Glacier.Graphics.Pdf`)

`Glacier.Graphics.Pdf` provides two complementary APIs over a shared `PooledBufferWriter` / `Pdf17Writer` serialization layer:

### Low-Level Drawing API (`PdfDocument` + `PdfGraphicsCanvas`)

`PdfDocument` manages PDF pages, Flate-compressed content streams, embedded raw `.ttf` fonts (or `/Helvetica` Standard 14 fallback when `font.Typeface` is null), `ExtGState` alpha opacity dictionaries (`ca`/`CA`), and 64-bit xref offsets:

```csharp
using var doc = new PdfDocument();
var ttf = new TrueTypeFont(File.ReadAllBytes("Inter-Regular.ttf"));
doc.EmbedFont(ttf);

var page = doc.AddPage(width: 595.28f, height: 841.89f); // A4 points
using (var pdf = new PdfGraphicsCanvas(doc, page))
{
    pdf.Save();
    pdf.Clear(Rgba32.White);
    pdf.FillPath(chartPath, new Paint(new Rgba32(0, 120, 215, 200)));
    pdf.DrawText("Quarterly Metrics", 48, 760, new Font(ttf, 18f), new Paint(Rgba32.Black));
    pdf.DrawImage(previewFramebuffer.AsReadOnlySpan2D(), 48, 500, 240, 160);
    pdf.Restore();
}

using var outStream = File.Create("output.pdf");
doc.Save(outStream);
```

Keep page lifetimes tied to `doc`—do not wrap `doc.AddPage(...)` in its own `using` block before `doc.Save()`, because `PdfDocument.Dispose()` disposes all registered `PdfPage` instances after saving.

### Fluent Builder and Markdown API (`TinyPdfCreate` / `PdfBuilder`)

`TinyPdfCreate` (aliased by `PdfBuilder`) provides page-by-page vector drawing, clickable URI annotations, inline JPEG XObjects, and direct Markdown conversion:

```csharp
byte[] quickPdf = PdfBuilder.FromMarkdown(
    "# Architecture Notes\n\n- Built with **pure C#** and _zero native DLLs_.\n- Uses `PooledBufferWriter`.\n",
    new TinyPdfCreate.MarkdownOptions(Width: 612, Height: 792, Margin: 54, Compress: true));

var builder = PdfBuilder.Create(compress: true);
builder.Page(612, 792, ctx =>
{
    ctx.Rect(50, 700, 512, 36, "#1E293B");
    ctx.Text("", "Glacier Invoice", 62, 712, 16, new TinyPdfCreate.TextOptions(Color: "#FFFFFF", Font: TinyPdfCreate.PdfFont.HelveticaBold));
    ctx.Line(50, 680, 562, 680, "#CBD5E1", lineWidth: 1);
    ctx.Circle(100, 620, 24, fill: "#38BDF8", stroke: "#0284C7", lineWidth: 1.5);
    ctx.Wedge(200, 620, 24, startAngle: 0, endAngle: 120, fill: "#F59E0B");
    ctx.Link("https://github.com/ian-cowley/Glacier.Graphics", 50, 560, 260, 18, new TinyPdfCreate.LinkOptions(Underline: "#2563EB"));
});
byte[] builtBytes = builder.Build();
```

### Credits

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
