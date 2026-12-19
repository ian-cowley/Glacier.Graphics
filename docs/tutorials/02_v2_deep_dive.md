# Tutorial: Glacier.Graphics v2.0.0 Deep Dive

`Glacier.Graphics` v2.0.0 ships five new managed subsystems without adding a single NuGet dependency or native `.dll`: tile-compute vector dispatch, OpenType shaping, SVG export, full RFC 2083 PNG, baseline JPEG encoding, and lossless WebP (`VP8L`).

Native C graphics stacks solve portability by shipping 15 MB of C++ glue and hoping your linker agrees. Managed C# avoids that conversation altogether.

```mermaid
flowchart LR
    classDef canvas fill:#181a20,stroke:#06b6d4,color:#e5e7eb,stroke-width:1.5px;
    classDef engine fill:#0f1014,stroke:#06b6d4,color:#e5e7eb,stroke-width:1.5px;
    classDef output fill:#181a20,stroke:#22d3ee,color:#e5e7eb,stroke-width:1.5px;

    Path["VectorPath / Text"]:::canvas --> VCB["VectorCommandBuffer"]:::engine
    Path --> Shaper["OpenTypeShaper"]:::engine
    VCB --> GPU["GpuTileComputeRasterizer"]:::engine
    Shaper --> Cpu["CpuGraphicsCanvas"]:::canvas
    Shaper --> Svg["SvgGraphicsCanvas"]:::canvas
    GPU --> FB["LinearFramebuffer"]:::engine
    Cpu --> FB
    FB --> Codecs["PNG / JPEG / WebP Codecs"]:::output
```

## 1. Tile-Compute Vector Dispatch (`VectorCommandBuffer` and `GpuTileComputeRasterizer`)

`VectorCommandBuffer` flattens paths once into 32-byte `PathSegmentGpu` structs and 48-byte `VectorDrawCommandGpu` records. Calling `BuildTileDispatch` bins every segment into `16x16` tiles using flat CSR index arrays (`SegmentIndices` and `BackdropIndices`).

`GpuTileComputeRasterizer` accepts any `IGpuVectorRasterizerBackend`. Without an explicit hardware plugin, it runs `CpuTileComputeBackend.Instance`, which honestly reports `IsHardwareAccelerated == false` instead of pretending your CPU is a discrete GPU.

```csharp
using Glacier.Graphics;
using Glacier.Graphics.Compute;
using Glacier.Graphics.Raster;
using Glacier.Graphics.Vector;

var cmd = new VectorCommandBuffer();
cmd.RecordClear(new Rgba32(15, 16, 20, 255));

var ring = new VectorPath { FillRule = WindingRule.EvenOdd };
ring.AddCircle(128f, 128f, 80f);
ring.AddCircle(128f, 128f, 36f);
cmd.RecordFillPath(ring, new Rgba32(6, 182, 212, 255), WindingRule.EvenOdd);

var border = new VectorPath();
border.AddRect(24f, 24f, 208f, 208f);
cmd.RecordStrokePath(border, new Paint(Rgba32.White, PaintStyle.Stroke, StrokeWidth: 3f));

using var fb = new LinearFramebuffer(256, 256);
var rasterizer = new GpuTileComputeRasterizer(); // CpuTileComputeBackend.Instance
rasterizer.Execute(cmd, fb);

// Inspect embedded WGSL or SPIR-V 1.3 compute modules for hardware backends.
ReadOnlySpan<uint> stage1Spirv = VectorRasterizerShaders.GetStage1BinSpirv();
string wgsl = VectorRasterizerShaders.WgslSource;
```

Two trade-offs matter in practice:

- `CpuTileComputeBackend` allocates per-dispatch CSR index arrays on the managed heap, so reserve tight frame loops for `CpuRasterizer` unless you plug in a real GPU backend.
- Explicit hardware backends propagate exceptions straight out of `Execute` without silent fallback, because hiding a lost Vulkan device behind CPU rendering makes bugs look like driver benchmarks.

## 2. OpenType Shaping (`TrueTypeFont` and `OpenTypeShaper`)

`TrueTypeFont` accepts `ReadOnlyMemory<byte>` directly, so mapped font files stay uncopied. `OpenTypeShaper.Shape` reads `GSUB` (Lookups 1, 4, 7 for single and ligature substitutions), `GPOS` (Lookups 1, 2, 9 including class-based PairPos Format 2), and `kern` Format 0.

```csharp
using System;
using System.IO;
using Glacier.Graphics;
using Glacier.Graphics.Text;

byte[] fontBytes = File.ReadAllBytes("YourFont.ttf");
var typeface = new TrueTypeFont(fontBytes.AsMemory());

ShapedRun run = OpenTypeShaper.Shape(
    typeface,
    "AV fi",
    fontSize: 24f,
    OpenTypeFeatures.Standard);

var font = new Font(typeface, 24f);
float widthPoints = font.MeasureText("AV fi", OpenTypeFeatures.Standard);

using var canvas = new CpuGraphicsCanvas(320, 96);
canvas.Clear(new Rgba32(15, 16, 20, 255));
canvas.DrawShapedText("AV fi", 20f, 64f, font, new Paint(Rgba32.White), OpenTypeFeatures.Standard);
```

Keep `Font.MeasureText(ReadOnlySpan<char>)` and `DrawText` around when you want unshaped legacy widths. Shaping changes advance widths and glyph counts, which surprises UI layout snapshots written before ligatures existed.

## 3. Resolution-Independent Export with `SvgGraphicsCanvas`

`SvgGraphicsCanvas` implements `IGraphicsCanvas` and writes SVG 1.1/2.0 XML without external XML DOM allocations during drawing. It supports nested `Save`/`Restore` groups, `ClipPath`, base64-encoded PNG `<image>` elements, and optional glyph outline conversion.

```csharp
using Glacier.Graphics;
using Glacier.Graphics.Svg;
using Glacier.Graphics.Text;
using Glacier.Graphics.Vector;

var options = new SvgExportOptions(
    IncludeXmlDeclaration: true,
    OutlineText: true,
    PrettyPrint: true);

using var svg = new SvgGraphicsCanvas(400, 200, options);
svg.Clear(new Rgba32(15, 16, 20, 255));

var clip = new VectorPath();
clip.AddRect(16, 16, 368, 168);
svg.Save();
svg.ClipPath(clip);

var font = new Font(typeface, 28f);
svg.DrawShapedText("AV fi", 32f, 110f, font, new Paint(new Rgba32(6, 182, 212, 255)));
svg.Restore();

string xml = svg.ToSvgString();
```

If `OutlineText` is `true` on a font without a `glyf` table, `SvgGraphicsCanvas` emits `<text>` instead of crashing. That saves you from discovering CFF-only fonts at export time.

## 4. RFC 2083 PNG, Baseline JPEG, and Lossless WebP (`VP8L`)

All three image codecs expose `ReadOnlySpan2D<Rgba32>` and `ReadOnlyMemory<byte>` entry points so you can encode or decode slices without extra copies.

| Codec | Supported Modes | Verified Trade-Offs |
| :--- | :--- | :--- |
| **PNG** (`PngEncoder` / `PngDecoder`) | Color types `0, 2, 3, 4, 6`; `1/2/4/8/16` bpp; `PLTE`+`tRNS`; Adam7; `Adaptive` SAD filter | 16-bit decoding scales down to 8-bit `Rgba32` (`sample >> 8`) |
| **JPEG** (`JpegEncoder` / `JpegDecoder`) | Baseline DCT; `YCbCr444`, `YCbCr422`, `YCbCr420`; quality `1..100` | Baseline sequential only; progressive multi-scan streams remain unsupported |
| **WebP** (`WebpEncoder` / `WebpDecoder`) | Lossless `VP8L`: `1/2/4/8`-bit palette packing, `SubtractGreen`, `Predictor`, LZ77 + color cache | Rejects lossy `VP8 ` bitstreams explicitly with `NotSupportedException` |

```csharp
using System.IO.Compression;
using Glacier.Graphics.Codecs.Jpeg;
using Glacier.Graphics.Codecs.Png;
using Glacier.Graphics.Codecs.Webp;

// 1. Indexed Adam7 PNG with adaptive row filtering
byte[] png = PngEncoder.Encode(fb, new PngEncodeOptions(
    ColorType: PngColorType.Indexed,
    BitDepth: 8,
    CompressionLevel: CompressionLevel.Optimal,
    Interlaced: true,
    FilterMode: PngFilterMode.Adaptive));
using var pngRoundTrip = PngDecoder.Decode(png.AsMemory());

// 2. Baseline JPEG with explicit chroma subsampling
byte[] jpg = JpegEncoder.Encode(fb, new JpegEncodeOptions(
    Quality: 90,
    Subsampling: JpegSubsampling.YCbCr444));
using var jpgRoundTrip = JpegDecoder.Decode(jpg.AsMemory());

// 3. Bit-exact lossless WebP (VP8L)
byte[] webp = WebpEncoder.EncodeLossless(fb, WebpEncodeOptions.Default);
using var webpRoundTrip = WebpDecoder.Decode(webp.AsMemory());
```

## 5. Run the v2.0.0 Verification Suite

Run the managed test suite and the hardware-filtered gate from the repository root:

```powershell
dotnet test Glacier.Graphics.slnx -c Release -p:NuGetAudit=false --filter "Hardware!=Gpu"
```

Read [`docs/benchmarks.md`](../benchmarks.md) next for measured SIMD, tile-compute, and codec throughput on this stack.
