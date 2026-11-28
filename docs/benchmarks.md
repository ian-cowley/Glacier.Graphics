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
dotnet run --project benchmarks/Glacier.Graphics.Benchmarks/Glacier.Graphics.Benchmarks.csproj -c Release
```

Run BenchmarkDotNet suites (`BezierBenchmarks`, `RasterizerBenchmarks`, `PngCodecBenchmarks`, `JpegBenchmarks`):

```bash
dotnet run --project benchmarks/Glacier.Graphics.Benchmarks/Glacier.Graphics.Benchmarks.csproj -c Release -- --bdn --filter *
```

## Executed Release Results (`DirectBenchmarkRunner`)

### 1. Cubic Bézier Evaluation (`100,000` points, `200` iterations after `100` warmup)

| Path | Mean Time | Throughput | Speedup vs Scalar |
| :--- | :--- | :--- | :--- |
| Scalar baseline (`EvaluateCubicScalar`) | `0.172 ms` | `580.1 M pts/s` | `1.00x` |
| AVX2 (`EvaluateCubicVector256`) | `0.025 ms` | `3,942.3 M pts/s` | `6.80x` |
| AVX-512 FMA (`EvaluateCubicAvx512`) | `0.021 ms` | `4,681.1 M pts/s` | `8.07x` |

### 2. Software Rasterizers (`800x600` LinearFramebuffer oval fill, `100` iterations after `50` warmup)

| Rasterizer | Mean Time | Frame Rate |
| :--- | :--- | :--- |
| `CpuRasterizer.FillPath` | `0.124 ms/frame` | `8,086.0 FPS` |
| `TileComputeRasterizer.Rasterize` | `0.872 ms/frame` | `1,147.1 FPS` |

### 3. Pure C# PNG Codec (`512x512` RGBA32 gradient, `50` iterations)

| Operation | Mean Time | Notes |
| :--- | :--- | :--- |
| `PngEncoder.Encode` | `0.31 ms/frame` | `13.9 KB` compressed PNG output |
| `PngDecoder.Decode` | `1.00 ms/frame` | `1,000.9 frames/sec` |

### 4. JPEG Baseline Kernels (`64`-sample 8x8 block, `1,000,000` iterations)

| Kernel | Mean Time | Throughput |
| :--- | :--- | :--- |
| `JpegAanIdct.Transform8x8` | `22.8 ns/block` | `43.89 M blocks/sec` |
| `JpegColorTransform.ConvertBlock` (YCbCr -> RGBA) | `28.0 ns/block` | `35.70 M blocks/sec` |

### 5. Vector PDF 1.7 Generation (`100` iterations after `5` warmup)

| Generator | Mean Time | Throughput | Output Size |
| :--- | :--- | :--- | :--- |
| `PdfDocument` (`10`-page A4 vector fill + text) | `0.095 ms/doc` | `10,485.8 docs/sec` | `5.18 KB` |
| `TinyPdfCreate.Markdown` (headings, list, inline styles) | `0.080 ms/doc` | `12,576.1 docs/sec` | `2.52 KB` |

### Credits

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
