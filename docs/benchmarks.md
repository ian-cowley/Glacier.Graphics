# Glacier.Graphics Benchmarks

All benchmarks below were executed in Release configuration on this machine with the direct harness in `benchmarks/Glacier.Graphics.Benchmarks`.

## Test Environment

| Component | Specification |
| :--- | :--- |
| CPU | AMD Ryzen AI 9 HX 370 (12C/24T Zen 5, AVX-512) |
| Discrete GPU | NVIDIA GeForce RTX 4060 Laptop GPU (8 GB GDDR6, `sm_89`) |
| Integrated GPU | AMD Radeon 890M Graphics (16 CUs, RDNA 3.5 `gfx1150`) |
| Memory | 31 GB |
| Operating System | Windows 11 (`10.0.26300.0`) |
| .NET Runtime | .NET 10.0.15 (`.NET SDK 11.0.100`, Release x64) |

## Reproducing Locally

Run the direct verification suite (default entrypoint):

```bash
dotnet run --project benchmarks/Glacier.Graphics.Benchmarks/Glacier.Graphics.Benchmarks.csproj -c Release -p:NuGetAudit=false
```

Run BenchmarkDotNet suites (`BezierBenchmarks`, `RasterizerBenchmarks`, `PngCodecBenchmarks`, `JpegBenchmarks`):

```bash
dotnet run --project benchmarks/Glacier.Graphics.Benchmarks/Glacier.Graphics.Benchmarks.csproj -c Release -- --bdn --filter *
```

## Executed Release Results (`DirectBenchmarkRunner`)

### 1. Cubic Bézier Evaluation (`100,000` points, `200` iterations after `100` warmup)

| Path | Mean Time | Throughput | Speedup vs Scalar |
| :--- | :--- | :--- | :--- |
| Scalar baseline (`EvaluateCubicScalar`) | `0.178 ms` | `560.9 M pts/s` | `1.00x` |
| AVX2 (`EvaluateCubicVector256`) | `0.021 ms` | `4,732.2 M pts/s` | `8.44x` |
| AVX-512 FMA (`EvaluateCubicAvx512`) | `0.021 ms` | `4,795.5 M pts/s` | `8.55x` |

### 2. Software & Tile-Compute Rasterizers (`800x600` LinearFramebuffer oval fill, `100` iterations after `50` warmup)

| Rasterizer | Mean Time | Frame Rate |
| :--- | :--- | :--- |
| `CpuRasterizer.FillPath` | `0.129 ms/frame` | `7,766.7 FPS` |
| `TileComputeRasterizer.Rasterize` | `0.886 ms/frame` | `1,128.8 FPS` |
| `GpuTileComputeRasterizer.Execute` (`CpuTileCompute`) | `0.361 ms/frame` | `2,768.5 FPS` |

### 3. Pure C# PNG Codec (`512x512` RGBA32 gradient, `50` iterations)

| Operation | Mean Time | Notes |
| :--- | :--- | :--- |
| `PngEncoder.Encode` | `0.33 ms/frame` | `13.9 KB` compressed PNG output |
| `PngDecoder.Decode` | `0.79 ms/frame` | `1,260.2 frames/sec` |

### 4. JPEG Baseline Kernels & Full Codec (`512x512` Q85 4:2:0 / `64`-sample 8x8 block)

| Kernel / Codec | Mean Time | Throughput / Output Size |
| :--- | :--- | :--- |
| `JpegAanIdct.Transform8x8` (`1,000,000` iters) | `24.0 ns/block` | `41.72 M blocks/sec` |
| `JpegColorTransform.ConvertBlock` (YCbCr -> RGBA) | `28.4 ns/block` | `35.26 M blocks/sec` |
| `JpegEncoder.Encode` (`512x512` Q85 4:2:0, `20` iters) | `6.23 ms/frame` | `17.9 KB` |
| `JpegDecoder.Decode` (`512x512` `ReadOnlyMemory<byte>`) | `10.59 ms/frame` | `94.5 FPS` |

### 5. Lossless WebP (`VP8L`) Codec (`512x512` gradient, `20` iterations)

| Operation | Mean Time | Throughput / Output Size |
| :--- | :--- | :--- |
| `WebpEncoder.EncodeLossless` (`WebpEncodeOptions.Fast`) | `7.93 ms/frame` | `768.1 KB` |
| `WebpDecoder.Decode` (`ReadOnlyMemory<byte>`) | `5.33 ms/frame` | `187.5 FPS` |

### 6. Vector PDF 1.7 & SVG Export (`100` / `200` iterations)

| Generator | Mean Time | Throughput | Output Size |
| :--- | :--- | :--- | :--- |
| `PdfDocument` (`10`-page A4 vector fill + text) | `0.100 ms/doc` | `9,971.0 docs/sec` | `5.18 KB` |
| `TinyPdfCreate.Markdown` (headings, list, inline styles) | `0.103 ms/doc` | `9,746.1 docs/sec` | `2.52 KB` |
| `SvgGraphicsCanvas` (`800x600` clear, fill, text) | `0.021 ms/doc` | `~47,600 docs/sec` | `460 bytes` |

### Credits

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
