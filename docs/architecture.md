# Glacier.Graphics Architecture

![Glacier.Graphics Architecture](../assets/architecture.jpg)

`Glacier.Graphics` separates drawing state from target backends under `IGraphicsCanvas` while sharing vectorized curve flattening, outline stroking, TrueType parsing, software rasterization, and pooled-buffer PDF serialization across subsystems.

## Subsystem Topology

```
                                 IGraphicsCanvas
            ┌───────────────────────────┴───────────────────────────┐
            ▼                                                       ▼
   CpuGraphicsCanvas                                       PdfGraphicsCanvas
  ┌─────────────────┐                                     ┌─────────────────┐
  │ LinearFramebuffer│◄── CpuRasterizer (SIMD bands)     │ PdfDocument     │
  │ (NativeMemory)  │◄── TileComputeRasterizer (16x16)   │ PdfPage         │
  │ GlyphAtlas (R8) │◄── LcdGlyphRasterizer               │ Pdf17Writer     │
  └────────┬────────┘                                     └────────┬────────┘
           │                                                       │
           ▼                                                       │
   Codecs (PngEncoder / PngDecoder / JpegDecoder)                  │
           ▲                                                       ▼
           └────────────── VectorPath · BezierKernels · TrueTypeFont ───────┘
```

## 1. Vector Geometry (`Glacier.Graphics.Vector`)

- **`BezierKernels`**: Evaluates quadratic and cubic Bézier polynomials in parallel batches over `ReadOnlySpan<float>` parameter arrays `t`. When `Vector512.IsHardwareAccelerated` and hardware AVX-512F (`Vector512<float>`) are available, cubic curves process 16 points per iteration (`t * (3*p1 + ...)` via FMA/Horner form); when AVX2 is available, `Vector256<float>` processes 8 points per iteration; otherwise scalar code executes cleanly.
- **`VectorPath.Flatten`**: Computes adaptive segment counts from second-difference control-point curvature bounds (clamped `1..256`), fills `stackalloc` `t` spans, and calls `BezierKernels.EvaluateQuadratic` / `EvaluateCubic`.
- **`LineStroker`**: Uses `[ThreadStatic]` scratch lists (`LeftOrOuter`, `RightOrInner`, `DashSegment`) so repeat strokes avoid per-contour list allocations. Closed contours emit counter-wound inner contours so fill rules preserve hollow interiors.
- **`PolygonClipper`**: Implements Sutherland-Hodgman edge clipping backed by `stackalloc` up to 256 vertices and `ArrayPool<PointF>.Shared` above that threshold.

## 2. Rasterizers & Unmanaged Framebuffer (`Glacier.Graphics.Raster`)

- **`LinearFramebuffer`**: Owns a raw `byte*` allocation obtained via `NativeMemory.AllocZeroed` (or wraps an external pointer + byte stride). Row spans (`GetRowSpan(y)`) map directly over `Rgba32` or `Bgra32` without GC pinning.
- **`CpuRasterizer`**:
  - Divides the clip region vertically into 32-scanline bands and processes bands via `Parallel.For`.
  - Accumulates signed horizontal winding/area coverage deltas (`AnalyticalCoverage.AccumulateSegment`) per scanline in `stackalloc` (or pooled) float arrays.
  - Computes running prefix sums with `Vector512<float>` / `Vector256<float>` shuffle masks and composites onto `LinearFramebuffer` using straight-alpha Porter-Duff `SRC_OVER` blending (`ColorBlend`).
- **`TileComputeRasterizer`**:
  - Executes a 3-stage parallel pipeline on `16x16` pixel tiles using flat pooled arrays (`ArrayPool<T>.Shared`) rather than per-tile lists:
    1. **Binning**: Counts and scatters clipped path segments into per-tile slices plus left-of-tile backdrop segments for horizontal ray winding.
    2. **Coarse Classification**: Marks tiles `Empty` (0 winding, 0 segments), `Full` (non-zero left winding, 0 crossing segments), or `Complex`.
    3. **Fine Evaluation**: Shades `Full` tiles directly and integrates analytical trapezoidal coverage on `Complex` tiles.
  - Note: Despite the name, `TileComputeRasterizer` runs entirely on the CPU via `Parallel.For` and does not dispatch GPU compute shaders.

## 3. Text & Fonts (`Glacier.Graphics.Text`)

- **`TrueTypeFont`**: Indexes SFNT directory tags over an in-memory `byte[]` container using big-endian `BinaryPrimitives`. Reads `head`, `maxp`, `hhea`, `hmtx`, `loca` (short and long offsets), `glyf` (simple quadratic contours with off-curve midpoint synthesis plus recursive composite transforms capped at depth 10), and `cmap` formats 4 and 12.
- **`LcdGlyphRasterizer` & `GlyphAtlas`**: Rasterizes each glyph at `3x` horizontal resolution for 1/4-pixel horizontal subpixel phases (`SubpixelBin` `0..3`), applies a 5-tap FIR filter and sRGB gamma `2.2` LUT, and stores the green luminance channel in an R8 shelf-packed `GlyphAtlas` keyed by a value record struct with LRU eviction/compaction.

## 4. Codecs (`Glacier.Graphics.Codecs`)

- **PNG (`PngEncoder` / `PngDecoder`)**: `PngFilters` vectorizes `Sub`, `Up`, `Average`, and `Paeth` row filter encoding and `Sub`/`Up` decoding over 4-byte RGBA rows. `PngDecoder` verifies chunk CRC-32 checksums and enforces pixel (`128M`) and byte (`512 MB`) caps while decompressing `IDAT` ZLIB payloads.
- **JPEG (`JpegDecoder`)**: Parses baseline markers (`SOF0`, `DQT`, `DHT`, `DRI`/`RST`, `SOS`), decodes 8x8 DCT blocks with `Vector256<float>` AAN IDCT (`JpegAanIdct`), upsamples `4:4:4`, `4:2:2`, `4:4:0`, and `4:2:0` chroma planes bilinearly, and converts YCbCr to `Rgba32` via SIMD intrinsics (`JpegColorTransform`).

## 5. PDF 1.7 Pipeline (`Glacier.Graphics.Pdf`)

- **`PooledBufferWriter` & `Pdf17Writer`**: Streams Latin-1 PDF operators, ASCII headers, compact numbers (`Utf8Formatter`), and 64-bit xref tables into `ArrayPool<byte>` chunks without intermediate string concatenation.
- **`PdfDocument` / `PdfGraphicsCanvas`**: Compresses page content streams with `ZLibStream` (`/FlateDecode`), writes inline RGB images using `ASCIIHexDecode` (`/AHx` avoids `EI` token collisions in binary streams), registers per-page alpha blend dictionaries (`/ExtGState`), and embeds Standard 14 `/Helvetica` or full raw `.ttf` streams (`/FontFile2`).
- **`TinyPdfCreate` / `PdfBuilder`**: Shares `PooledBufferWriter` and `Pdf17Writer` to build fluent pages, URI link annotations, JPEG `/DCTDecode` XObjects, and word-wrapped Markdown PDFs.

### Credits

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
