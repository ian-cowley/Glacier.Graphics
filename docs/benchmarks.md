# Glacier.Graphics Benchmarks (`v2.1.0`)

All benchmarks below were executed in Release configuration on physical hardware with the direct harness in `benchmarks/Glacier.Graphics.Benchmarks` and the Apple Silicon M6 Release suite.

## Test Environments

| Component | Workstation 1 (Windows 11 x64) | Workstation 2 (Apple Silicon M6) |
| :--- | :--- | :--- |
| CPU / SoC | AMD Ryzen AI 9 HX 370 (12C/24T Zen 5, AVX-512) | Apple M6 (12C: 2 Super + 4P + 6E, `AdvSimd`) |
| Discrete / SoC GPU | NVIDIA RTX 4060 Laptop (`sm_89`) + Radeon 890M (`gfx1150`) | Apple M6 (`MTLGPUFamilyApple11`) |
| Memory | 31 GB | `32 GiB` Unified Memory |
| Operating System | Windows 11 (`10.0.26300.0`) | `macOS 27.3.0` (`Arm64`) |
| .NET Runtime | .NET 10.0.15 (`.NET SDK 11.0.100`, Release x64) | .NET 10.0.16 (Release `Arm64`, `AdvSimd=True`) |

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

### 7. Apple Silicon M6 ARM64 NEON Kernels (`AdvSimd`, `v2.1.0`)

Measured in `Release` on Apple M6 (`macOS 27.3.0`, `.NET 10.0.16` `Arm64`):

| Benchmark | Shape | Warmup/Iters | Median (ms) | Mean (ms) | p95 (ms) | Throughput | vs Scalar |
| :--- | :--- | :---: | ---: | ---: | ---: | ---: | ---: |
| `jpeg_aan_fdct_8x8` | `16384 blocks` | `5/40` | `0.2282` | `0.2280` | `0.2374` | **71.80 M blocks/s** | — |
| `jpeg_aan_idct_8x8` | `16384 blocks` | `5/40` | `0.2452` | `0.2429` | `0.2462` | **66.81 M blocks/s** | — |
| `png_reconstruct_up` | `1920x1080 RGBA` | `5/30` | `0.2424` | `0.2431` | `0.2643` | **34.22 GB/s** | — |
| `png_apply_paeth` | `1920x1080 RGBA` | `5/30` | `1.0894` | `1.0885` | `1.1175` | **7.614 GB/s** | — |
| `subgroup_exclusive_add_32` | `4 MiB uint32` | `5/40` | `0.1096` | `0.1103` | `0.1228` | **38.25 GB/s** | `3.50x` |

### Credits

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
