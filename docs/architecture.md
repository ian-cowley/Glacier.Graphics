# Glacier.Graphics Architecture

![Glacier.Graphics Architecture](../assets/architecture.jpg)

`Glacier.Graphics` separates drawing state from target backends under `IGraphicsCanvas` while sharing vectorized curve flattening, outline stroking, TrueType/OpenType shaping, software & tile-compute rasterization, image codecs, and pooled-buffer SVG/PDF serialization across subsystems.

## Subsystem Topology

```
                                       IGraphicsCanvas
            ┌──────────────────────────────┼────────────────────────────────┐
            ▼                              ▼                                ▼
   CpuGraphicsCanvas              SvgGraphicsCanvas                PdfGraphicsCanvas
  ┌─────────────────┐            ┌─────────────────┐              ┌─────────────────┐
  │ LinearFramebuffer│◄── CpuRasterizer (SIMD)     │              │ PdfDocument     │
  │ (NativeMemory)  │◄── TileComputeRasterizer     │              │ PdfPage         │
  │                 │◄── GpuTileComputeRasterizer  │              │ Pdf17Writer     │
  │                 │    (VectorCommandBuffer +    │              │                 │
  │                 │     IGpuVectorRasterizerBackend)            │                 │
  │ GlyphAtlas (R8) │◄── LcdGlyphRasterizer        │              │                 │
  └────────┬────────┘            └────────┬────────┘              └────────┬────────┘
           │                              │                                │
           ▼                              ▼                                ▼
   Codecs (PngEncoder/Decoder · JpegEncoder/Decoder · WebpEncoder/Decoder) │
           ▲                                                               ▼
           └───── VectorPath · BezierKernels · TrueTypeFont · OpenTypeShaper ───────┘
```

## 1. Vector Geometry (`Glacier.Graphics.Vector`)

- **`BezierKernels`**: Evaluates quadratic and cubic Bézier polynomials in parallel batches over `ReadOnlySpan<float>` parameter arrays `t`. When `Vector512.IsHardwareAccelerated` and hardware AVX-512F (`Vector512<float>`) are available, cubic curves process 16 points per iteration; when AVX2 is available, `Vector256<float>` processes 8 points per iteration; otherwise scalar code executes cleanly.
- **`VectorPath.Flatten`**: Computes adaptive segment counts from second-difference control-point curvature bounds (clamped `1..256`), fills `stackalloc` `t` spans, and calls `BezierKernels.EvaluateQuadratic` / `EvaluateCubic`.
- **`LineStroker`**: Uses `[ThreadStatic]` scratch lists (`LeftOrOuter`, `RightOrInner`, `DashSegment`) so repeat strokes avoid per-contour list allocations. Closed contours emit counter-wound inner contours so fill rules preserve hollow interiors.
- **`PolygonClipper`**: Implements Sutherland-Hodgman edge clipping backed by `stackalloc` up to 256 vertices and `ArrayPool<PointF>.Shared` above that threshold.

## 2. Rasterizers, Unmanaged Framebuffer & Compute Bridge (`Glacier.Graphics.Raster`, `Glacier.Graphics.Compute`)

- **`LinearFramebuffer`**: Owns a raw `byte*` allocation obtained via `NativeMemory.AllocZeroed` (or wraps an external pointer + byte stride). Row spans (`GetRowSpan(y)`) map directly over `Rgba32` or `Bgra32` without GC pinning.
- **`CpuRasterizer`**: Divides the clip region vertically into 32-scanline bands processed via `Parallel.For`, computing running prefix sums with `Vector512<float>` / `Vector256<float>` shuffle masks and straight-alpha Porter-Duff `SRC_OVER` compositing (`ColorBlend`).
- **`TileComputeRasterizer`**: Bins path segments into `16x16` pixel tiles across CPU cores via `Parallel.For`, classifies tiles (`Empty`, `Full`, `Complex` with left-backdrop winding), and integrates signed trapezoidal coverage.
- **`VectorCommandBuffer` & `GpuTileComputeRasterizer`**:
  - Encodes `Clear`, `FillPath`, and `StrokePath` operations into flat GPU-aligned structs (`PathSegmentGpu` 32B, `VectorDrawCommandGpu` 48B, `TileWorkItemGpu` 32B, `TileComputeDispatchDescriptor` 32B) and CSR tile index buffers (`TileDispatchBatch`).
  - `VectorRasterizerShaders` provides WGSL compute kernels and `SpirvModuleBuilder`-assembled SPIR-V 1.3 binary modules (`stage1_bin`, `stage2_classify`, `stage3_evaluate`).
  - `IGpuVectorRasterizerBackend` lets external GPU drivers execute batches without adding package dependencies to core `Glacier.Graphics`. `CpuTileComputeBackend` serves as the default multi-core CPU implementation (`IsHardwareAccelerated => false`), and explicit hardware backend exceptions propagate directly without masking failures.

## 3. Text, Fonts & OpenType Shaping (`Glacier.Graphics.Text`)

- **`TrueTypeFont` & `WoffDecoder`**: Parses SFNT tables (`head`, `maxp`, `hhea`, `hmtx`, `loca`, `glyf`, `cmap` 4/12, `kern`, `GPOS`, `GSUB`) directly over `ReadOnlyMemory<byte>` zero-copy backing storage or `byte[]`. `WoffDecoder` normalizes WOFF 1.0, WOFF 2.0, and bare CFF containers into SFNT bytes, and `AdobeGlyphList` maps PostScript glyph names to Unicode.
- **`OpenTypeShaper`**: Applies `GSUB` (Lookups 1, 4, 7 for single & ligature substitutions), `GPOS` (Lookups 1, 2, 9 for single & pair adjustments across Formats 1 and 2), and `kern` Format 0 binary-searched pair kerning into `ShapedRun` / `ShapedGlyph`.
- **`LcdGlyphRasterizer` & `GlyphAtlas`**: Rasterizes glyphs at `3x` horizontal supersampling for 1/4-pixel subpixel phases, applies a 5-tap FIR filter and sRGB gamma `2.2` LUT, and caches R8 luminance coverage in an LRU shelf-packed `GlyphAtlas`.

## 4. Image Codecs (`Glacier.Graphics.Codecs`)

- **PNG (`PngEncoder` / `PngDecoder`)**: Full RFC 2083 support across color types `0` (Grayscale), `2` (RGB), `3` (Indexed `PLTE` + `tRNS`), `4` (Grayscale+Alpha), and `6` (RGBA), bit depths `1, 2, 4, 8, 16`, Adam7 interlacing, adaptive minimum-SAD filter selection, vectorized `PngFilters`, CRC-32 validation, and `ReadOnlyMemory<byte>` / `Stream` / `ReadOnlySpan2D<Rgba32>` paths.
- **JPEG (`JpegEncoder` / `JpegDecoder`)**: Baseline DCT encoder and decoder with `4:4:4`, `4:2:2`, `4:4:0`, and `4:2:0` chroma sampling, SIMD `JpegColorTransform`, `Vector256<float>` AAN 8x8 forward/inverse DCT (`JpegAanFdct` / `JpegAanIdct`), Annex K quantization and Huffman tables, DRI/RST restart intervals, and zero-copy `ReadOnlyMemory<byte>` decode.
- **Lossless WebP (`WebpEncoder` / `WebpDecoder`)**: RIFF/`WEBP`/`VP8L` lossless codec supporting Predictor (`0..13`), Cross-Color, Subtract-Green, and Color-Indexing (`1/2/4/8`-bit palette packing) transforms, LZ77 backward references with 2D distance map, color cache (`1..11` bits), and canonical prefix codes.

## 5. SVG & PDF 1.7 Export (`Glacier.Graphics.Svg`, `Glacier.Graphics.Pdf`)

- **`SvgGraphicsCanvas`**: Implements `IGraphicsCanvas` to emit SVG 1.1/2.0 documents (`<path>`, `<text>` or outlined glyph `<path>`s, base64 PNG `<image>`, `<clipPath>` definitions, and `<g>` state stacks).
- **`PdfDocument` / `PdfGraphicsCanvas` / `TinyPdfCreate`**: Streams PDF 1.7 operators, Flate-compressed content streams (`/FlateDecode`), `/AHx` inline RGB images, `/ExtGState` alpha transparency, embedded TrueType `/FontFile2` streams, and Markdown PDFs via `PooledBufferWriter` and `Pdf17Writer`.

### Credits

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
