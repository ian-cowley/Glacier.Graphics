# Glacier.Graphics v2.0.0 Upgrade Plan

**Target Branch:** `feat/v2-major-upgrade` (off `main`)  
**Current Version:** `1.3.0` → **Target Version:** `2.0.0`  
**Target Framework & Constraints:** `.NET 10.0+` (`net10.0`), zero external NuGet dependencies in `Glacier.Graphics`, `IsAotCompatible=true`, `EnableTrimAnalyzer=true`, `EnableAotAnalyzer=true`, `TreatWarningsAsErrors=true`, zero `System.Reflection` in `src/`.

---

## 1. Current State Audit (`v1.3.0`)

An audit of `src/`, `tests/`, `benchmarks/`, `docs/`, and `.github/workflows/publish-nuget.yml` identified the following gaps and baseline invariants:

| Subsystem | v1.3.0 State | Gaps Addressed in v2.0.0 |
| :--- | :--- | :--- |
| **Project & Packaging** | `Glacier.Graphics.csproj` (`1.3.0`), `IsAotCompatible=true`, zero dependencies. `tests/` has 98 passing tests; `benchmarks/` has `DirectBenchmarkRunner` + BenchmarkDotNet suites. | Bump to `2.0.0`, add `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>` and `<EnableAotAnalyzer>true</EnableAotAnalyzer>`, keep zero external package dependencies in `src/Glacier.Graphics`. |
| **PNG Codec** (`Codecs/Png/`) | `PngDecoder` only accepts 8-bit RGB (type 2) and RGBA (type 6), non-interlaced. `PngEncoder` only writes 8-bit RGBA with Sub filter. | Add full RFC 2083 decode (color types `0, 2, 3, 4, 6`; bit depths `1, 2, 4, 8, 16`; `PLTE` + `tRNS`; Adam7 interlacing) and flexible `PngEncoder` (`PngEncodeOptions`: adaptive row filtering, RGB/RGBA/Grayscale/GrayscaleAlpha/Indexed, 8/16-bit, Adam7). |
| **JPEG & WebP Codecs** (`Codecs/Jpeg/`, `Codecs/Webp/`) | `JpegDecoder` supports baseline DCT (`4:4:4`, `4:2:2`, `4:4:0`, `4:2:0`, grayscale, restart markers). No `JpegEncoder`. No WebP codec. | Add baseline `JpegEncoder` (`4:4:4`/`4:2:2`/`4:2:0`, quality `1..100`, forward AAN DCT, Annex K Huffman). Add `ReadOnlyMemory<byte>` zero-copy overloads across PNG/JPEG/WebP/`TrueTypeFont`. Add lossless WebP (`VP8L`) `WebpDecoder` + `WebpEncoder`. |
| **Tile-Compute & GPU Bridge** (`Raster/`, `Compute/`) | `TileComputeRasterizer` runs `16x16` tile binning/classification/coverage on CPU via `Parallel.For`. No reusable command buffer or GPU compute shader bridge. | Add zero-dependency `VectorCommandBuffer` (flat 32-byte aligned GPU segment/tile structs), `IGpuVectorRasterizerBackend`, `GpuTileComputeRasterizer`, default `CpuTileComputeBackend`, and embedded SPIR-V / WGSL compute shaders (`VectorRasterizerShaders`). |
| **OpenType Shaping** (`Text/`) | `TrueTypeFont` parses `head`, `maxp`, `hhea`, `hmtx`, `loca`, `glyf`, `cmap` (4/12), plus `WoffDecoder` & `AdobeGlyphList`. `TrueTypeFont(ReadOnlySpan<byte>)` copies via `.ToArray()`. No `kern`/`GPOS`/`GSUB`. | Add `TrueTypeFont(ReadOnlyMemory<byte>)` zero-copy constructor (keeping `byte[]` & `ReadOnlySpan<byte>` intact), `kern` (Format 0), `GPOS` (Lookups 1, 2, 9), `GSUB` (Lookups 1, 4, 7), and `OpenTypeShaper` (`Shape`, `ShapedRun`, `ShapedGlyph`). |
| **SVG Canvas** (`Svg/`) | `IGraphicsCanvas` implemented by `CpuGraphicsCanvas` and `PdfGraphicsCanvas`. No SVG backend. | Add `SvgGraphicsCanvas : IGraphicsCanvas` exporting resolution-independent SVG 1.1/2.0 documents (`<path>`, `<text>`, `<image>`, `<clipPath>`, `<g>` state stack). |

---

## 2. Backward Compatibility & Cross-Repo Contracts

1. **100% v1.3.0 API Compatibility:** All existing public types, constructors, methods, properties, and namespaces (`CpuGraphicsCanvas`, `PdfGraphicsCanvas`, `IGraphicsCanvas`, `PngDecoder`, `PngEncoder`, `PngFilters`, `JpegDecoder`, `JpegAanIdct`, `JpegColorTransform`, `JpegHuffmanTable`, `JpegBitReader`, `TrueTypeFont`, `WoffDecoder`, `AdobeGlyphList`, `Font`, `GlyphAtlas`, `LcdGlyphRasterizer`, `TinyPdfCreate`, `PdfBuilder`, `PdfDocument`, `PdfPage`, `CpuRasterizer`, `TileComputeRasterizer`, `AnalyticalCoverage`, `LinearFramebuffer`, `VectorPath`, `LineStroker`, `PolygonClipper`, `BezierKernels`, `Rgba32`, `Bgra32`, `PointF`, `RectF`, `Matrix3x2`, `Paint`, `ReadOnlySpan2D<T>`) retain exact signatures and default behavior.
2. **Downstream Consumers (`Glacier.Plot`, `Glacier.Pdf`, `Glacier.Notebook`, etc.):**
   - `IGraphicsCanvas` remains unchanged (no breaking new abstract members; any convenience helpers sit on concrete canvases or extension methods).
   - `Font.MeasureText(ReadOnlySpan<char>)` and `CpuGraphicsCanvas.DrawText` remain identical for existing calls; OpenType shaping is exposed through `OpenTypeShaper` and opt-in `Font` / `MeasureText` / `DrawShapedText` overloads so existing unshaped glyph layout tests stay deterministic.
   - `Glacier.Graphics` stays **zero external NuGet dependencies**. The GPU compute rasterizer bridge (`IGpuVectorRasterizerBackend` + `VectorCommandBuffer` + `VectorRasterizerShaders`) lives inside `Glacier.Graphics` with no dependency on `Glacier.Gpu`, allowing `Glacier.Gpu` or `Glacier.Plot` to plug in a Vulkan/D3D12/HIP backend without introducing cross-repo package cycles or breaking GPU-less CI runners.

---

## 3. Detailed Design

### 3.1 Full RFC 2083 PNG Codec (`Glacier.Graphics.Codecs.Png`)

- **`PngDecoder`**
  - Keep `Decode(byte[])` and `Decode(ReadOnlySpan<byte>)`.
  - Add `Decode(ReadOnlyMemory<byte>)` and `Decode(Stream)`.
  - Support all standard PNG color types and bit depths:
    - **Type 0 (Grayscale):** `1, 2, 4, 8, 16` bpp; optional `tRNS` (2-byte sample key -> alpha `0`).
    - **Type 2 (RGB):** `8, 16` bpp; optional `tRNS` (6-byte RGB key -> alpha `0`).
    - **Type 3 (Indexed / Palette):** `1, 2, 4, 8` bpp; requires `PLTE` (`3 * N` bytes, `1 <= N <= 256`); optional `tRNS` (`<= N` alpha entries, default `255`).
    - **Type 4 (Grayscale + Alpha):** `8, 16` bpp.
    - **Type 6 (RGBA):** `8, 16` bpp.
  - **16-bit conversion:** Big-endian 16-bit channel samples scaled cleanly to 8-bit (`sample >> 8`).
  - **Interlace method `1` (Adam7):** Implement all 7 Adam7 passes (`x0, dx, y0, dy` tables), computing per-pass sub-image width/height, skipping empty passes when dimensions are small, reconstructing per-pass scanlines with the proper filter stride (`max(1, bitsPerPixel / 8)`), and scattering pixels into the target `LinearFramebuffer`.
  - **Filter reconstruction (`PngFilters`):** Keep existing vectorized `ReconstructScanline` and ensure sub-byte bit depths (`1, 2, 4` bpp) pass `bytesPerPixel = 1` per RFC 2083 §9.

- **`PngEncoder` & `PngEncodeOptions`**
  - Keep `Encode(LinearFramebuffer)` and `Encode(LinearFramebuffer, Stream)` unchanged in signature (defaulting to 8-bit RGBA).
  - Add `PngColorType` (`Rgba`, `Rgb`, `Grayscale`, `GrayscaleAlpha`, `Indexed`), `PngFilterMode` (`Adaptive`, `None`, `Sub`, `Up`, `Average`, `Paeth`), and `PngEncodeOptions` (`ColorType`, `BitDepth` `8`/`16`, `CompressionLevel`, `Interlaced`, `FilterMode`).
  - Add `Encode(LinearFramebuffer, PngEncodeOptions)` and `Encode(LinearFramebuffer, Stream, PngEncodeOptions)` plus `Encode(in ReadOnlySpan2D<Rgba32>, ...)`.
  - Adaptive row filtering computes minimum-SAD across filters `0..4` per scanline; Indexed encoding builds an exact palette up to 256 colors (or quantized fallback if >256 colors) with `PLTE` and optional `tRNS`.

### 3.2 Baseline JPEG Encoder, Zero-Copy Memory Paths & Lossless WebP (`VP8L`)

- **Baseline `JpegEncoder` (`Glacier.Graphics.Codecs.Jpeg`)**
  - Add `JpegSubsampling` (`YCbCr444`, `YCbCr422`, `YCbCr420`) and `JpegEncodeOptions` (`Quality` `1..100`, `Subsampling`).
  - Public API:
    - `JpegEncoder.Encode(LinearFramebuffer framebuffer, int quality = 85, JpegSubsampling subsampling = JpegSubsampling.YCbCr420)`
    - `JpegEncoder.Encode(LinearFramebuffer framebuffer, Stream output, int quality = 85, JpegSubsampling subsampling = JpegSubsampling.YCbCr420)`
    - `JpegEncoder.Encode(in ReadOnlySpan2D<Rgba32> image, Stream output, int quality = 85, JpegSubsampling subsampling = JpegSubsampling.YCbCr420)`
  - Pipeline:
    - SIMD-assisted `JpegColorTransform.RgbToYCbCr` + chroma downsampling (`4:4:4`, `4:2:2`, `4:2:0` box filter) with edge clamping for non-multiple-of-8/16 dimensions.
    - `JpegAanFdct.Transform8x8` (forward 8x8 AAN DCT matching `JpegAanIdct`).
    - ITU-T T.81 Annex K luminance & chrominance quantization tables scaled by quality (`1..100`) and standard Annex K DC/AC Huffman tables.
    - Writes JFIF `APP0`, `DQT`, `SOF0`, `DHT`, `SOS`, byte-stuffed entropy stream (`0xFF` -> `0xFF 0x00`), and `EOI` via pooled buffer writer.
  - Also add `JpegDecoder.Decode(ReadOnlySpan<byte>)` and `JpegDecoder.Decode(Stream)` alongside existing `Decode(byte[])` and zero-copy `Decode(ReadOnlyMemory<byte>)`.

- **Zero-Copy `ReadOnlyMemory<byte>` Paths**
  - `PngDecoder.Decode(ReadOnlyMemory<byte>)` slices directly over `ReadOnlyMemory<byte>` without copying into intermediate arrays.
  - `JpegDecoder.Decode(ReadOnlyMemory<byte>)` already reads via `JpegBitReader(ReadOnlyMemory<byte>, int)`; add zero-copy `ReadOnlyMemory<byte>` overload to `WebpDecoder` and `TrueTypeFont(ReadOnlyMemory<byte>)` (storing `ReadOnlyMemory<byte>` directly instead of copying via `ToArray()`, preserving `FontData` property).

- **Lossless WebP (`VP8L`) Codec (`Glacier.Graphics.Codecs.Webp`)**
  - **`WebpDecoder`**:
    - `Decode(byte[])`, `Decode(ReadOnlySpan<byte>)`, `Decode(ReadOnlyMemory<byte>)`, `Decode(Stream)`.
    - Parses RIFF container (`"RIFF"`, size, `"WEBP"`, `"VP8L"` chunk; skips ancillary `"ICCP"`/`"EXIF"`/`"XMP "` chunks if `"VP8X"` header precedes `"VP8L"`).
    - Full RFC/WebP `VP8L` lossless bitstream decoder:
      - Bitstream LSB-first bit reader (`Vp8lBitReader`) over `ReadOnlyMemory<byte>`.
      - Signature `0x2F`, 14-bit `width-1`, 14-bit `height-1`, `alpha_is_used`, `version_number == 0`.
      - Spatial transforms (applied in reverse decode order): `Predictor` (modes `0..13` across block tiles), `CrossColor` (`ColorTransform`), `SubtractGreen`, `ColorIndexing` (1/2/4/8-bit palette unpacking).
      - Canonical Huffman prefix codes (normal + code-length-code, 5-tree meta-prefix groups for green+length/cache, R, B, A, distance).
      - LZ77 backward references with 120-entry 2D distance map + color cache (`1..11` bits).
      - Bounded pixel/allocation guards (`MaxImagePixels = 128_000_000L`) against malformed bitstreams.
  - **`WebpEncoder`**:
    - `EncodeLossless(LinearFramebuffer)`, `EncodeLossless(LinearFramebuffer, Stream)`, `EncodeLossless(in ReadOnlySpan2D<Rgba32>)`, `EncodeLossless(in ReadOnlySpan2D<Rgba32>, Stream)`, plus `WebpEncodeOptions` (`CompressionLevel` / `UsePalette` / `UseSubtractGreen` / `UsePredictor` / `UseLz77`).
    - Emits valid RIFF/`WEBP`/`VP8L` lossless streams supporting SubtractGreen + optional Predictor / ColorIndexing / LZ77+ColorCache + canonical Huffman coding, verified bit-exact (`0` channel error) on `WebpEncoder -> WebpDecoder` round-trips.

### 3.3 Zero-Dependency Tile-Compute Vector Command Buffer & GPU Compute Bridge (`Glacier.Graphics.Compute`)

- **Aligned Binary Command Buffer (`VectorCommandBuffer`)**
  - `[StructLayout(LayoutKind.Sequential, Pack = 4)]` blittable structs for direct upload to GPU storage buffers:
    - `PathSegmentGpu` (`X0, Y0, X1, Y1, MinX, MinY, MaxX, MaxY` — 32 bytes)
    - `VectorDrawCommandGpu` (`SegmentOffset, SegmentCount, ColorRgba, WindingRule, OpType, Pad0, Pad1, Pad2` — 32 bytes)
    - `TileWorkItemGpu` (`TileX, TileY, SegStart, SegCount, BackdropStart, BackdropCount, Classification, WindingRule` — 32 bytes)
    - `TileComputeDispatchDescriptor` (`CanvasWidth, CanvasHeight, TileSize=16, TilesX, TilesY, SegmentCount, CommandCount, TileCount`)
  - `VectorCommandBuffer` records `Clear(Rgba32)`, `FillPath(VectorPath, Rgba32, WindingRule, RectF?)`, `StrokePath(VectorPath, Paint, RectF?)` into pooled flat buffers (`ArrayPool<T>.Shared`) with `BuildTileDispatch(...)` producing flat CSR tile segment + backdrop index arrays ready for GPU compute dispatch.
- **Compute Shader Sources & SPIR-V (`VectorRasterizerShaders`)**
  - Embedded pure-managed WGSL source (`WgslSource`) and valid SPIR-V 1.0 `uint[]` compute shader binaries (`BuildStage1BinSpirv()`, `BuildStage2ClassifySpirv()`, `BuildStage3EvaluateSpirv()`) generated via a compact zero-dependency `SpirvModuleBuilder` (proper SPIR-V magic `0x07230203`, `OpCapability Shader`, `OpMemoryModel Logical GLSL450`, `OpEntryPoint GLCompute`, `LocalSize 16 16 1`, storage buffer descriptors).
- **GPU Compute Bridge (`IGpuVectorRasterizerBackend` & `GpuTileComputeRasterizer`)**
  - `IGpuVectorRasterizerBackend`: interface accepting `TileComputeDispatchDescriptor`, `ReadOnlySpan<PathSegmentGpu>`, `ReadOnlySpan<TileWorkItemGpu>`, `ReadOnlySpan<int> segIndices`, `ReadOnlySpan<int> backdropIndices`, and target `LinearFramebuffer` (plus `string BackendName`, `bool IsHardwareAccelerated`).
  - `CpuTileComputeBackend`: default zero-dependency implementation executing the command buffer through the exact 3-stage `16x16` analytical tile kernel (`Parallel.For`), guaranteeing deterministic output on CPU-only / GPU-less CI environments.
  - `GpuTileComputeRasterizer`: executes a `VectorCommandBuffer` against a supplied `IGpuVectorRasterizerBackend` (defaulting to `CpuTileComputeBackend.Instance` if none provided or if a backend reports unavailable).

### 3.4 OpenType `kern` / `GPOS` / `GSUB` Shaping (`Glacier.Graphics.Text`)

- **`TrueTypeFont` Enhancements**
  - Add `TrueTypeFont(ReadOnlyMemory<byte> data)` zero-copy constructor (shares backing `_memory` with `byte[]` constructor; `FontData` returns `ReadOnlyMemory<byte>`).
  - Keep all v1.3.0 properties/methods unchanged. Add `HasKernTable`, `HasGposTable`, `HasGsubTable`, and `GetKerning(int leftGlyphId, int rightGlyphId)` (reading `kern` Format 0 or `GPOS` PairPos).
- **OpenType Table Parsers & `OpenTypeShaper`**
  - `OpenTypeFeatures` flags (`Kerning = 1 << 0`, `Ligatures = 1 << 1`, `GposPairAdjust = 1 << 2`, `Standard = Kerning | Ligatures | GposPairAdjust`).
  - `ShapedGlyph` (`readonly record struct` containing `GlyphId`, `CodePoint`, `Cluster`, `AdvanceX`, `AdvanceY`, `OffsetX`, `OffsetY` in font units).
  - `ShapedRun` (containing `Glyphs`, `UnitsPerEm`, `FontSize`, `TotalAdvanceUnits`, `TotalAdvancePoints`).
  - `OpenTypeShaper.Shape(TrueTypeFont typeface, ReadOnlySpan<char> text, float fontSize = 16f, OpenTypeFeatures features = OpenTypeFeatures.Standard)`:
    1. Maps UTF-16 `ReadOnlySpan<char>` to glyph IDs via `cmap` (handling surrogate pairs and tracking UTF-16 `Cluster` indices).
    2. Applies **`GSUB`** (`ScriptList` -> `FeatureList` `liga`/`clig`/`dlig`/`smcp` -> `LookupList`): LookupType 1 (Single Substitution Formats 1 & 2), LookupType 4 (Ligature Substitution, greedy longest match), LookupType 7 (Extension Substitution), Coverage Formats 1 & 2.
    3. Applies **`GPOS`** (`ScriptList` -> `FeatureList` `kern` -> `LookupList`): LookupType 1 (Single Adjustment Formats 1 & 2), LookupType 2 (Pair Adjustment Format 1 explicit pairs & Format 2 class-based pairs via `ClassDef` Formats 1 & 2), LookupType 9 (Extension Positioning).
    4. Falls back to **`kern`** Format 0 binary-search pair kerning when `GPOS` has no `kern` adjustments (or combines cleanly without double-applying).
  - Add non-breaking `Font.MeasureText(ReadOnlySpan<char> text, OpenTypeFeatures features)` and `CpuGraphicsCanvas.DrawShapedText(...)` / `PdfGraphicsCanvas.DrawShapedText(...)` / `SvgGraphicsCanvas.DrawShapedText(...)` helpers.

### 3.5 `SvgGraphicsCanvas` (`Glacier.Graphics.Svg`)

- Implements `IGraphicsCanvas` with zero external dependencies (`PooledBufferWriter` / `StringBuilder` + UTF-8 `Stream` export).
- Constructors: `SvgGraphicsCanvas(int width, int height)` and `SvgGraphicsCanvas(float width, float height, SvgExportOptions? options = null)`.
- Full `IGraphicsCanvas` mapping:
  - `Clear(Rgba32)`: emits full-canvas background `<rect width="100%" height="100%" fill="..." fill-opacity="..." />`.
  - `DrawPath` / `FillPath`: formats `VectorPath` verbs (`M`, `L`, `Q`, `C`, `Z`) using `CultureInfo.InvariantCulture`; maps `StrokeWidth`, `StrokeCap` (`butt`/`round`/`square`), `StrokeJoin` (`miter`/`round`/`bevel`), `MiterLimit`, `WindingRule` (`nonzero`/`evenodd`), and alpha opacity (`stroke-opacity`/`fill-opacity`).
  - `DrawText` (+ `DrawShapedText`): XML-escaped `<text x="..." y="..." font-family="..." font-size="..." font-weight="..." font-style="..." fill="...">...</text>`, plus optional glyph-outline-as-`<path>` mode in `SvgExportOptions`.
  - `DrawImage`: encodes `ReadOnlySpan2D<Rgba32>` via `PngEncoder` to base64 data URI `<image x="..." y="..." width="..." height="..." preserveAspectRatio="none" href="data:image/png;base64,..." />`.
  - `Save()` / `Restore()` / `ClipPath()`: maintains nested `<g>` groups and `<defs><clipPath id="clip_N">...</clipPath></defs>` definitions.
  - `Flush()`, `ToSvgString()`, `ToUtf8Bytes()`, `Save(Stream)`, `Save(string path)`.

---

## 4. Verification, Benchmarks & Documentation Plan

1. **Unit & Integration Tests (`tests/Glacier.Graphics.Tests/V2UpgradeTests.cs`)**:
   - PNG: round-trip tests for Color Types `0, 2, 3, 4, 6`, bit depths `1, 2, 4, 8, 16`, `tRNS` transparency, and Adam7 interlaced PNGs + adaptive filter encoding.
   - JPEG: `JpegEncoder` -> `JpegDecoder` round-trips across `4:4:4`, `4:2:2`, `4:2:0`, odd non-multiple-of-8 dimensions, quality `25`/`85`/`98`, PSNR/color accuracy assertions.
   - WebP: `WebpEncoder.EncodeLossless` -> `WebpDecoder.Decode` bit-exact pixel round-trips (gradients, solid, alpha, >256 colors, <=256 palette colors, odd dimensions).
   - Zero-copy `ReadOnlyMemory<byte>` codec & `TrueTypeFont` paths.
   - Tile-compute `VectorCommandBuffer` + `GpuTileComputeRasterizer` parity vs `CpuRasterizer` / `TileComputeRasterizer`, SPIR-V header/instruction validity checks, and `IGpuVectorRasterizerBackend` mock dispatch verification (100% CI-safe without requiring GPU hardware).
   - OpenType shaping: synthetic SFNT fonts with `kern` Format 0, `GPOS` PairPos Formats 1 & 2, `GSUB` Single & Ligature substitutions (`fi`, `fl`), verifying glyph IDs, clusters, and adjusted advances, plus system font test if present.
   - `SvgGraphicsCanvas`: `IGraphicsCanvas` parity test (`Clear`, `FillPath`, `DrawPath`, `DrawText`, `DrawImage`, `Save`/`Restore`/`ClipPath`), XML well-formedness validation via `System.Xml.Linq.XDocument.Parse`.
2. **Release Benchmarks (`benchmarks/Glacier.Graphics.Benchmarks/`)**:
   - Extend `DirectBenchmarkRunner` with v2.0.0 metrics: `JpegEncoder`, `WebpEncoder`/`WebpDecoder`, `PngEncoder` (adaptive), `VectorCommandBuffer` + `GpuTileComputeRasterizer`, `OpenTypeShaper`, and `SvgGraphicsCanvas`.
   - Execute `dotnet run --project benchmarks/Glacier.Graphics.Benchmarks/Glacier.Graphics.Benchmarks.csproj -c Release -p:NuGetAudit=false`.
3. **Native AOT & Analyzer Gates**:
   - Build & test with `dotnet build Glacier.Graphics.slnx -c Release --no-incremental -p:NuGetAudit=false` (`0` warnings, `0` errors) and `dotnet test Glacier.Graphics.slnx -c Release --no-build -p:NuGetAudit=false`.
   - Run a Native AOT smoke publish (`PublishAot=true`, `EnableTrimAnalyzer=true`, `EnableAotAnalyzer=true`) verifying zero Glacier IL/trim/AOT warnings.
   - Run `python ..\scripts\security_check.py .` verifying exit code `0`.
4. **Documentation Updates**:
   - Update `README.md`, `CHANGELOG.md`, `docs/benchmarks.md`, `docs/architecture.md`, `docs/manual.md`, `docs/tutorials/01_getting_started.md`, and `docs/V2_UPGRADE_PLAN.md` with actual executed v2.0.0 metrics and usage examples.

---

## 5. Implementation Status (`v2.0.0`)

- **Branch:** `feat/v2-major-upgrade`
- **Implemented:** Full RFC 2083 PNG codec (`PngDecoder`/`PngEncoder`), baseline `JpegEncoder` + `JpegAanFdct` + `ReadOnlyMemory<byte>` zero-copy paths, lossless WebP (`VP8L`) `WebpDecoder` + `WebpEncoder`, `VectorCommandBuffer` + `IGpuVectorRasterizerBackend` + `CpuTileComputeBackend` + `GpuTileComputeRasterizer` + `SpirvModuleBuilder`/`VectorRasterizerShaders`, `OpenTypeShaper` (`kern`/`GPOS`/`GSUB`) + `TrueTypeFont(ReadOnlyMemory<byte>)`, and `SvgGraphicsCanvas : IGraphicsCanvas`.
- **Verified:** All unit and integration tests in `Glacier.Graphics.Tests` (including `V2UpgradeTests` and `spirv-val` validation), Release `DirectBenchmarkRunner`, Native AOT (`PublishAot=true`) native binary execution, and `scripts/security_check.py` pass cleanly.

