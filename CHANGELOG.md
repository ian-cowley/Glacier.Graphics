# Changelog

All notable changes to `Glacier.Graphics` are documented here.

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
