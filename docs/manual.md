# Glacier.Graphics User Manual

This manual covers all public APIs in `Glacier.Graphics` across its subsystems: canvas rendering, vector geometry, software & tile-compute rasterization, PNG/JPEG/WebP codecs, TrueType/OpenType text shaping, SVG export, and PDF 1.7 generation.

## Table of Contents

1. [Colors, Geometry, and Canvas State (`IGraphicsCanvas`)](#1-colors-geometry-and-canvas-state-igraphicscanvas)
2. [Vector Paths, Stroking, and Clipping (`Glacier.Graphics.Vector`)](#2-vector-paths-stroking-and-clipping-glaciergraphicsvector)
3. [Framebuffers, Rasterizers, and Tile-Compute GPU Bridge (`Glacier.Graphics.Raster`, `Compute`)](#3-framebuffers-rasterizers-and-tile-compute-gpu-bridge-glaciergraphicsraster-compute)
4. [PNG, JPEG, and Lossless WebP Codecs (`Glacier.Graphics.Codecs`)](#4-png-jpeg-and-lossless-webp-codecs-glaciergraphicscodecs)
5. [TrueType Fonts, OpenType Shaping, and Glyph Atlas (`Glacier.Graphics.Text`)](#5-truetype-fonts-opentype-shaping-and-glyph-atlas-glaciergraphicstext)
6. [Vector SVG Export (`Glacier.Graphics.Svg`)](#6-vector-svg-export-glaciergraphicssvg)
7. [Vector PDF 1.7 and Markdown Export (`Glacier.Graphics.Pdf`)](#7-vector-pdf-17-and-markdown-export-glaciergraphicspdf)

---

## 1. Colors, Geometry, and Canvas State (`IGraphicsCanvas`)

Core value types live in the `Glacier.Graphics` namespace (`Models.cs`):

- `Rgba32` and `Bgra32`: 32-bit packed pixel structs with named constants (`Rgba32.Black`, `White`, `Red`, `Green`, `Blue`, `Yellow`, `Cyan`, `Magenta`, `Gray`, `Transparent`), factories (`FromRgb`, `FromRgba`, `FromFloat`), and conversions (`ToBgra32()`, `ToRgbaUint()`).
- `PointF`, `RectF`, and `Matrix3x2`: 2D coordinates, rectangles, and affine 2D transforms.
- `Paint`: Immutable `readonly record struct` controlling `Color`, `Style` (`PaintStyle.Fill`, `Stroke`, `StrokeAndFill`), `StrokeWidth`, `Join`, `Cap`, `AntiAlias`, and `MiterLimit`.
- `ReadOnlySpan2D<T>`: Non-allocating 2D view (`Width`, `Height`, `Stride`, `GetRowSpan(y)`, `[x, y]`) used across `DrawImage` and image encoders.

### `CpuGraphicsCanvas`

```csharp
using var canvas = new CpuGraphicsCanvas(width: 1024, height: 768);
canvas.Clear(Rgba32.White);

canvas.Save();
canvas.ClipPath(clipRegionPath);
canvas.FillPath(shapePath, new Paint(Rgba32.Blue));
canvas.DrawPath(shapePath, new Paint(Rgba32.Black, PaintStyle.Stroke, StrokeWidth: 2f));
canvas.DrawShapedText("AVATAR fi", 40, 120, new Font(typeface, 24f), new Paint(Rgba32.Black));
canvas.Restore();

canvas.DrawImage(spriteFramebuffer.AsReadOnlySpan2D(), x: 10, y: 10, width: 128, height: 128);
```

You can wrap an externally owned `LinearFramebuffer` via `new CpuGraphicsCanvas(existingFramebuffer)` without transferring unmanaged memory ownership.

---

## 2. Vector Paths, Stroking, and Clipping (`Glacier.Graphics.Vector`)

- `VectorPath`: Builds paths with `MoveTo`, `LineTo`, `QuadTo`, `CubicTo`, `Close`, `AddLine`, `AddRect`, `AddOval`, `AddCircle`, `AddPath`, `Transform`, `ComputeBounds`, and `Flatten(tolerance)` (dispatched to `BezierKernels` AVX-512 / AVX2 / scalar kernels).
- `LineStroker.Stroke`: Converts open or closed paths into filled stroke polygons with `StrokeCap`, `StrokeJoin`, `MiterLimit`, and optional `dashPattern` / `dashPhase`.
- `PolygonClipper`: Sutherland-Hodgman `ClipToRect`, `ClipConvex`, `ComputeWindingNumber`, and `IsPointInPolygon`.

---

## 3. Framebuffers, Rasterizers, and Tile-Compute GPU Bridge (`Glacier.Graphics.Raster`, `Compute`)

### `LinearFramebuffer`, `CpuRasterizer`, and `TileComputeRasterizer`

```csharp
using var fb = new LinearFramebuffer(1920, 1080);
new CpuRasterizer().FillPath(fb, path, Rgba32.Blue, WindingRule.NonZero);
new TileComputeRasterizer().Rasterize(fb, path, Rgba32.Green, WindingRule.EvenOdd);
```

### Tile-Compute Command Buffer & GPU Bridge (`Glacier.Graphics.Compute`)

`VectorCommandBuffer` records vector operations into flat GPU-aligned structs (`PathSegmentGpu`, `VectorDrawCommandGpu`, `TileWorkItemGpu`, `TileComputeDispatchDescriptor`) and CSR tile index buffers (`BuildTileDispatch`), executed via `GpuTileComputeRasterizer`:

```csharp
var cmd = new VectorCommandBuffer();
cmd.RecordClear(Rgba32.White);
cmd.RecordFillPath(path, new Rgba32(6, 182, 212, 220));
cmd.RecordStrokePath(path, new Paint(Rgba32.Black, PaintStyle.Stroke, StrokeWidth: 2f));

var rasterizer = new GpuTileComputeRasterizer(); // Uses CpuTileComputeBackend (IsHardwareAccelerated == false)
rasterizer.Execute(cmd, fb);

// Or plug in a hardware IGpuVectorRasterizerBackend using VectorRasterizerShaders:
ReadOnlySpan<uint> spirvStage1 = VectorRasterizerShaders.GetStage1BinSpirv();
string wgsl = VectorRasterizerShaders.WgslSource;
```

---

## 4. PNG, JPEG, and Lossless WebP Codecs (`Glacier.Graphics.Codecs`)

### PNG (`Glacier.Graphics.Codecs.Png`)

`PngDecoder` decodes color types `0` (Grayscale), `2` (RGB), `3` (Indexed `PLTE` + `tRNS`), `4` (Grayscale+Alpha), and `6` (RGBA) across `1, 2, 4, 8, 16` bit depths and Adam7 interlacing via `byte[]`, `ReadOnlySpan<byte>`, `ReadOnlyMemory<byte>`, or `Stream`:

```csharp
byte[] pngBytes = PngEncoder.Encode(fb, new PngEncodeOptions(
    ColorType: PngColorType.Indexed,
    BitDepth: 8,
    CompressionLevel: CompressionLevel.Optimal,
    Interlaced: true,
    FilterMode: PngFilterMode.Adaptive));

using var decoded = PngDecoder.Decode(pngBytes.AsMemory());
```

### JPEG (`Glacier.Graphics.Codecs.Jpeg`)

```csharp
byte[] jpgBytes = JpegEncoder.Encode(fb, quality: 88, JpegSubsampling.YCbCr420);
using var decoded = JpegDecoder.Decode(jpgBytes.AsMemory());
```

Supports `YCbCr444`, `YCbCr422`, and `YCbCr420` chroma sampling, quality `1..100`, SIMD `JpegColorTransform`, and `Vector256<float>` AAN forward/inverse 8x8 DCT (`JpegAanFdct`, `JpegAanIdct`).

### Lossless WebP (`Glacier.Graphics.Codecs.Webp`)

```csharp
byte[] webpBytes = WebpEncoder.EncodeLossless(fb, WebpEncodeOptions.Default);
using var decoded = WebpDecoder.Decode(webpBytes.AsMemory());
```

Supports `VP8L` Predictor, Cross-Color, Subtract-Green, Color-Indexing (`1/2/4/8`-bit palettes), LZ77, color cache, and canonical Huffman prefix codes with bit-exact round-trips.

---

## 5. TrueType Fonts, OpenType Shaping, and Glyph Atlas (`Glacier.Graphics.Text`)

- **`TrueTypeFont`**: Accepts `byte[]`, `ReadOnlyMemory<byte>` (zero-copy), or `ReadOnlySpan<byte>`. Parses SFNT outlines (`glyf`/`loca`), `cmap` 4/12, `kern`, `GPOS`, and `GSUB`.
- **`OpenTypeShaper`**:

```csharp
var ttf = new TrueTypeFont(File.ReadAllBytes("Inter-Regular.ttf").AsMemory());
ShapedRun run = OpenTypeShaper.Shape(ttf, "AVATAR fi", fontSize: 18f, OpenTypeFeatures.Standard);
float widthPts = new Font(ttf, 18f).MeasureText("AVATAR fi", OpenTypeFeatures.Standard);
short kernUnits = ttf.GetKerning(ttf.GetGlyphIndex('A'), ttf.GetGlyphIndex('V'));
```

- **`WoffDecoder` & `AdobeGlyphList`**: Decodes WOFF 1.0, WOFF 2.0, and bare CFF streams into SFNT (`WoffDecoder.NormalizeToSfnt`), encodes WOFF 1.0 (`EncodeWoff1`), and resolves PostScript glyph names (`AdobeGlyphList.TryResolve`).
- **`LcdGlyphRasterizer` & `GlyphAtlas`**: 3x horizontal subpixel rasterization and LRU R8 glyph atlas caching.

---

## 6. Vector SVG Export (`Glacier.Graphics.Svg`)

`SvgGraphicsCanvas` implements `IGraphicsCanvas` for resolution-independent SVG output:

```csharp
using var svg = new SvgGraphicsCanvas(800, 600, new SvgExportOptions(IncludeXmlDeclaration: true));
svg.Clear(Rgba32.White);
svg.Save();
svg.ClipPath(clipPath);
svg.FillPath(chartPath, new Paint(new Rgba32(6, 182, 212, 220)));
svg.DrawText("Quarterly Metrics", 48, 80, new Font(18f, "Sans-Serif", bold: true), new Paint(Rgba32.Black));
svg.DrawImage(fb.AsReadOnlySpan2D(), 48, 120, 240, 160);
svg.Restore();
svg.Save("chart.svg");
```

Set `OutlineText: true` in `SvgExportOptions` to emit OpenType-shaped glyph `<path>` outlines instead of `<text>` elements when an explicit `TrueTypeFont` is supplied.

---

## 7. Vector PDF 1.7 and Markdown Export (`Glacier.Graphics.Pdf`)

`PdfDocument` + `PdfGraphicsCanvas` and `TinyPdfCreate` / `PdfBuilder` share `PooledBufferWriter` and `Pdf17Writer` to stream Flate-compressed PDF 1.7 documents, embedded TrueType `/FontFile2` fonts, `/ExtGState` alpha opacity, URI annotations, JPEG XObjects, and Markdown reports (`PdfBuilder.FromMarkdown`).

### Credits

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
