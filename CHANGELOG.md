# Changelog

All notable changes to `Glacier.Graphics` are documented here.

## v2.1.0 (2026-12-21)

- Added ARM64 NEON (`AdvSimd`) SIMD hot paths in `JpegAanFdct` (`Transform8x8AdvSimd`, `Fdct1DAdvSimd`), `JpegAanIdct` (`Transform8x8AdvSimd`, `Idct1DAdvSimd`), `PngFilters` (`PaethPredict16Arm64`), and `SubgroupPrefixSum` (`InclusiveScan4AdvSimd`), with Apple M6 parity tests (`Arm64NeonParityTests.cs`).
- Added `/System/Library/Fonts/Supplemental/Arial.ttf` ahead of `Helvetica.ttc` in the macOS font fallback list in `Font.cs`.
- Apple M6 NEON benchmarks (`.NET 10.0.16`, `macOS 27.3.0`): `jpeg_aan_fdct_8x8` (`16,384` blocks) at `0.2253 ms` median (`72.72 M blocks/s`), `jpeg_aan_idct_8x8` at `0.2401 ms` (`68.24 M blocks/s`), `png_apply_paeth` (`1920x1080` RGBA) at `1.0406 ms` (`7.971 GB/s`), `png_reconstruct_up` at `0.2335 ms` (`35.52 GB/s`), and `subgroup_exclusive_add_32` (`4 MiB` uint32) at `0.1053 ms` (`39.83 GB/s`, `3.56x` vs scalar).

## v2.0.0 (2026-12-15)

- **Full RFC 2083 PNG Codec (`PngDecoder`, `PngEncoder`, `PngEncodeOptions`)**: Added support for color types `0` (Grayscale), `2` (RGB), `3` (Indexed `PLTE` + `tRNS`), `4` (Grayscale+Alpha), and `6` (RGBA), bit depths `1, 2, 4, 8, 16`, `tRNS` key/palette transparency, Adam7 interlacing (encode & decode), adaptive minimum-SAD row filtering, and `ReadOnlyMemory<byte>` / `Stream` / `ReadOnlySpan2D<Rgba32>` overloads.
- **Baseline JPEG Encoder (`JpegEncoder`, `JpegAanFdct`) & Zero-Copy Paths**: Added pure-managed baseline DCT JPEG encoding (`4:4:4`, `4:2:2`, `4:2:0` subsampling, quality `1..100`, SIMD `RgbToYCbCrBlockCentered`, forward 8x8 AAN DCT, Annex K quantization & Huffman tables) plus `ReadOnlyMemory<byte>` / `ReadOnlySpan<byte>` / `Stream` decode overloads on `JpegDecoder` and zero-copy `TrueTypeFont(ReadOnlyMemory<byte>)`.
- **Lossless WebP (`VP8L`) Codec (`WebpDecoder`, `WebpEncoder`)**: Added pure-managed RIFF/`WEBP`/`VP8L` lossless decoding and encoding with Predictor (`0..13`), Cross-Color, Subtract-Green, Color-Indexing (`1/2/4/8`-bit palette packing), LZ77 backward references with 2D distance mapping, color cache, and canonical prefix codes.
- **Tile-Compute Vector Command Buffer & GPU Bridge (`Glacier.Graphics.Compute`)**: Added `VectorCommandBuffer`, 32/48-byte aligned GPU storage structs (`PathSegmentGpu`, `VectorDrawCommandGpu`, `TileWorkItemGpu`, `TileComputeDispatchDescriptor`), `IGpuVectorRasterizerBackend`, `CpuTileComputeBackend`, `GpuTileComputeRasterizer`, and embedded WGSL + SPIR-V 1.3 compute modules (`SpirvModuleBuilder`, `VectorRasterizerShaders`).
- **OpenType Shaping (`OpenTypeShaper`) & SVG Export (`SvgGraphicsCanvas`)**: Added `kern` (Format 0), `GSUB` (Lookups 1, 4, 7 for single & ligature substitutions), and `GPOS` (Lookups 1, 2, 9 for single & pair positioning) shaping helpers, `Font.MeasureText(text, OpenTypeFeatures)` / `CpuGraphicsCanvas.DrawShapedText`, and `SvgGraphicsCanvas : IGraphicsCanvas` for vector SVG 1.1/2.0 export.
- **Native AOT & Analyzer Enforcement**: Enabled `EnableTrimAnalyzer=true` and `EnableAotAnalyzer=true` alongside `IsAotCompatible=true` with zero external dependencies; added comprehensive `V2UpgradeTests` and v2.0.0 benchmarks.

## v1.3.0 (2026-12-13)

- Added pure-managed font container normalization and encoding (`WoffDecoder.NormalizeToSfnt`, `EncodeWoff1`, `DecodeWoff1`, `DecodeWoff2` with transformed `glyf`/`loca` and `hmtx` reconstruction, and `WrapBareCffAsOpenType`).
- Added PostScript / Adobe Glyph List Unicode name resolution (`AdobeGlyphList.TryResolve` and `ResolveGlyphName`), supporting standard AGL entries, ligatures, variant suffixes, and `uniXXXX` / `uXXXXX` sequences.
- Added unit tests in `WoffAndAdobeGlyphListTests`.

## v1.2.2 (2026-11-28)

- Applied adversarial review hardening across PDF, codecs, rasterizers, text, and vector geometry (`Pdf17Writer`, `PooledBufferWriter` / `PooledBufferStream`, `ColorBlend`, `JpegAanIdct`, `PngFilters`, `CpuRasterizer`, `TileComputeRasterizer`, `GlyphAtlas`, `TrueTypeFont`, `LineStroker`, `PolygonClipper`, `LinearFramebuffer`).
- Remediated build warnings and resolved Linux/CPU CI test failures and `NU1507` multi-source CPM restore issues (`ecd8d78`, `5cd6e51`, `bd130e4`).
- Standardized `README.md`, `docs/manual.md`, `docs/architecture.md`, and `docs/benchmarks.md` with executed Release telemetry (`1a2cd66`).

## v1.2.1 (2026-11-27)

- Applied adversarial audit fixes and SIMD optimizations across `JpegAanIdct`, `TinyPdfCreate.PooledBufferWriter`, and `VectorPath`, backed by new unit tests in `JpegCodecTests`, `TinyPdfTests`, and `VectorPathAndStrokingTests` (`9e767af`).

## v1.2.0 (2026-11-07)

- Consolidated the vector PDF generation engine into `Glacier.Graphics.Pdf` (`PdfBuilder`, `TinyPdfCreate`, `AfmMetrics`, `PageContextExtensions`) and added `TinyPdfTests` (`4ccc80c`).

## v1.1.0 (2026-11-07)

- Added 4:2:0 JPEG chroma upsampling (`JpegDecoder`, `JpegHuffman`), multi-tile `TileComputeRasterizer` winding fixes (`AnalyticalCoverage`, `CpuRasterizer`), and lossless Flate PDF streams (`PdfDocument`, `PdfGraphicsCanvas`), plus Native AOT and NuGet Trusted Publishing OIDC workflows (`7852390`).

## v1.0.2 (2026-10-02)

- Added system font fallback, `EvenOdd` winding support, reverse inner contour stroking (`6502271`, `a6fc04f`), subpixel LCD glyph rasterization (`Canvas_DrawText`), and `DirectBenchmarkRunner` suites (`cceb399`).

## v1.0.0 (2026-09-30)

- Initial release of `Glacier.Graphics` with pure C# vector paths, TrueType font parsing, SIMD scanline and `16x16` tile compute rasterizers, PNG/JPEG codecs, and PDF 1.7 document export (`cfb24ac`).
