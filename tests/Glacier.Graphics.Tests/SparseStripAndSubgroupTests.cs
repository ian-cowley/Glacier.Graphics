namespace Glacier.Graphics.Tests;

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Glacier.Graphics.Compute;
using Glacier.Graphics.Raster;
using Glacier.Graphics.Vector;
using Xunit;

public sealed class SparseStripAndSubgroupTests
{
    private static readonly int[] SubgroupSizes = [1, 2, 4, 8, 16, 32, 64];
    private static readonly int[] TestLengths = [0, 1, 2, 3, 7, 8, 9, 15, 16, 17, 31, 32, 33, 63, 64, 65, 127, 257, 1021];

    [Fact]
    public void SparseStripIr_StructLayouts_And_BitPacking_AreExact()
    {
        Assert.Equal(16, Marshal.SizeOf<SparseStripGpu>());
        Assert.Equal(16, Marshal.SizeOf<SparseRleRunGpu>());
        Assert.Equal(32, Marshal.SizeOf<SparseTileSegmentGpu>());

        var strip = SparseStripGpu.Create(x: 12, y: 16, alphaOffset: 42, width: 20, fillGapBefore: true);
        Assert.Equal(12u, strip.X);
        Assert.Equal(16u, strip.Y);
        Assert.Equal(42u, strip.AlphaOffset);
        Assert.Equal(20u, strip.Width);
        Assert.True(strip.FillGapBefore);

        var solid = SparseRleRunGpu.CreateSolid(x: 8, y: 4, length: 400, rowMask: 0b1010u);
        Assert.Equal(SparseRleOpKind.SolidFill, solid.Kind);
        Assert.Equal(0b1010u, solid.SolidRowMask);
        Assert.Equal(0u, solid.AlphaOffset);

        var alpha = SparseRleRunGpu.CreateAlphaStrip(x: 4, y: 8, length: 16, alphaOffset: 123456u);
        Assert.Equal(SparseRleOpKind.AlphaStrip, alpha.Kind);
        Assert.Equal(123456u, alpha.AlphaOffset);
        Assert.Equal(0u, alpha.SolidRowMask);

        uint packed = SparseStripScene.PackColumn(0x11, 0x22, 0x33, 0x44);
        Assert.Equal(0x44332211u, packed);

        Assert.Throws<ArgumentOutOfRangeException>(() => SparseStripGpu.Create(0, 0, 0, 0, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => SparseStripGpu.Create(0, 0, 0, SparseStripGpu.WidthMask + 1, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => SparseRleRunGpu.CreateSolid(0, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => SparseRleRunGpu.CreateSolid(0, 0, 4, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => SparseRleRunGpu.CreateAlphaStrip(0, 0, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => SparseRleRunGpu.CreateAlphaStrip(0, 0, 4, SparseRleRunGpu.OffsetMask + 1));
    }

    [Fact]
    public void SubgroupPrefixSum_MatchesScalarReference_AcrossWidthsAndPrimeLengths()
    {
        var rng = new Random(20261220);

        foreach (int sgSize in SubgroupSizes)
        {
            foreach (int len in TestLengths)
            {
                uint[] input = new uint[len];
                for (int i = 0; i < len; i++)
                {
                    input[i] = i % 13 == 0 ? 0u : (uint)rng.Next(0, 5000);
                }

                uint[] excSimd = new uint[len];
                uint[] excScalar = new uint[len];
                SubgroupPrefixSum.SubgroupExclusiveAdd(input, excSimd, sgSize);
                SubgroupPrefixSum.ScalarSubgroupExclusiveAdd(input, excScalar, sgSize);
                Assert.Equal(excScalar, excSimd);

                uint[] incSimd = new uint[len];
                uint[] incScalar = new uint[len];
                SubgroupPrefixSum.SubgroupInclusiveAdd(input, incSimd, sgSize);
                SubgroupPrefixSum.ScalarSubgroupInclusiveAdd(input, incScalar, sgSize);
                Assert.Equal(incScalar, incSimd);
            }
        }
    }

    [Fact]
    public void SubgroupPrefixSum_WrappingOverflow_Overlap_And_HierarchicalAllWidths_MatchReference()
    {
        uint[] input = [uint.MaxValue, 10u, 20u, uint.MaxValue - 5u, 7u, 3u, 100u, 200u, 55u,
                        uint.MaxValue - 1u, 2u, 3u, 4u, 5u, 6u, 7u, 8u, 9u, uint.MaxValue, 1u];
        uint[] expectedExc = new uint[input.Length];
        uint[] expectedInc = new uint[input.Length];
        uint acc = 0;
        for (int i = 0; i < input.Length; i++)
        {
            expectedExc[i] = acc;
            acc = unchecked(acc + input[i]);
            expectedInc[i] = acc;
        }

        // Sweep Hierarchical scans across ALL subgroup widths including subgroupSize == 1 (regression for infinite recursion).
        foreach (int sgSize in SubgroupSizes)
        {
            uint[] actualExc = (uint[])input.Clone();
            uint totalExc = SubgroupPrefixSum.HierarchicalExclusiveScan(actualExc, actualExc, subgroupSize: sgSize);
            Assert.Equal(acc, totalExc);
            Assert.Equal(expectedExc, actualExc);

            uint[] actualInc = (uint[])input.Clone();
            uint totalInc = SubgroupPrefixSum.HierarchicalInclusiveScan(actualInc, actualInc, subgroupSize: sgSize);
            Assert.Equal(acc, totalInc);
            Assert.Equal(expectedInc, actualInc);

            // AVX2 wrapping overflow parity vs scalar reference
            uint[] sgExcSimd = new uint[input.Length];
            uint[] sgExcScalar = new uint[input.Length];
            SubgroupPrefixSum.SubgroupExclusiveAdd(input, sgExcSimd, sgSize);
            SubgroupPrefixSum.ScalarSubgroupExclusiveAdd(input, sgExcScalar, sgSize);
            Assert.Equal(sgExcScalar, sgExcSimd);

            uint[] sgIncSimd = new uint[input.Length];
            uint[] sgIncScalar = new uint[input.Length];
            SubgroupPrefixSum.SubgroupInclusiveAdd(input, sgIncSimd, sgSize);
            SubgroupPrefixSum.ScalarSubgroupInclusiveAdd(input, sgIncScalar, sgSize);
            Assert.Equal(sgIncScalar, sgIncSimd);
        }

        // Forward-overlapping spans (both SIMD and scalar paths) must match non-overlapping execution.
        uint[] baseBuf = [1u, 2u, 3u, 4u, 5u, 6u, 7u, 8u, 9u, 10u, 11u];
        uint[] nonOverlap = new uint[10];
        SubgroupPrefixSum.SubgroupExclusiveAdd(baseBuf.AsSpan(0, 10), nonOverlap, subgroupSize: 8);
        uint[] overlapSimd = (uint[])baseBuf.Clone();
        SubgroupPrefixSum.SubgroupExclusiveAdd(overlapSimd.AsSpan(0, 10), overlapSimd.AsSpan(1, 10), subgroupSize: 8);
        Assert.Equal(nonOverlap, overlapSimd.AsSpan(1, 10).ToArray());

        uint[] nonOverlapInc = new uint[10];
        SubgroupPrefixSum.SubgroupInclusiveAdd(baseBuf.AsSpan(0, 10), nonOverlapInc, subgroupSize: 4);
        uint[] overlapScalar = (uint[])baseBuf.Clone();
        SubgroupPrefixSum.SubgroupInclusiveAdd(overlapScalar.AsSpan(0, 10), overlapScalar.AsSpan(1, 10), subgroupSize: 4);
        Assert.Equal(nonOverlapInc, overlapScalar.AsSpan(1, 10).ToArray());

        // CompactStripOffsets with subgroupSize == 1 and checked overflow guard
        uint[] smallOffsets = new uint[4];
        Assert.Equal(10u, SubgroupPrefixSum.CompactStripOffsets([1u, 2u, 3u, 4u], smallOffsets, subgroupSize: 1));
        Assert.Equal([0u, 1u, 3u, 6u], smallOffsets);

        Assert.Throws<OverflowException>(() =>
            SubgroupPrefixSum.CompactStripOffsets([uint.MaxValue, 1u], new uint[2]));

        Assert.Throws<ArgumentOutOfRangeException>(() => SubgroupPrefixSum.ValidateSubgroupSize(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => SubgroupPrefixSum.ValidateSubgroupSize(3));
        Assert.Throws<ArgumentOutOfRangeException>(() => SubgroupPrefixSum.ValidateSubgroupSize(128));
    }

    [Fact]
    public void SubgroupPrefixSumShaders_GenerateValidVulkanSpirv13Modules()
    {
        uint[][] modules =
        [
            SubgroupPrefixSumShaders.GetExclusiveScanSpirv().ToArray(),
            SubgroupPrefixSumShaders.GetInclusiveScanSpirv().ToArray()
        ];

        string? spirvVal = FindExecutable("spirv-val.exe") ?? FindExecutable("spirv-val");

        for (int m = 0; m < modules.Length; m++)
        {
            ReadOnlySpan<uint> words = modules[m];
            Assert.True(words.Length >= 5);
            Assert.Equal(0x07230203u, words[0]); // SPIR-V magic
            Assert.Equal(0x00010300u, words[1]); // SPIR-V 1.3
            Assert.True(words[3] > 1);

            if (spirvVal != null)
            {
                string tmp = Path.Combine(Path.GetTempPath(), $"glacier_sg_scan_{m}_{Guid.NewGuid():N}.spv");
                try
                {
                    File.WriteAllBytes(tmp, MemoryMarshal.AsBytes(words).ToArray());

                    foreach (string env in new[] { "vulkan1.1", "vulkan1.3" })
                    {
                        var psi = new ProcessStartInfo(spirvVal, $"--target-env {env} \"{tmp}\"")
                        {
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false
                        };
                        using var proc = Process.Start(psi)!;
                        string err = proc.StandardError.ReadToEnd();
                        proc.WaitForExit();
                        Assert.True(proc.ExitCode == 0, $"spirv-val ({env}) failed on subgroup scan module {m}: {err}");
                    }
                }
                finally
                {
                    if (File.Exists(tmp)) File.Delete(tmp);
                }
            }
        }

        Assert.Contains("enable subgroups;", SubgroupPrefixSumShaders.WgslSource);
        Assert.Contains("array<u32, 64>", SubgroupPrefixSumShaders.WgslSource);
        Assert.Contains("subgroupExclusiveAdd", SubgroupPrefixSumShaders.WgslSource);
        Assert.Contains("subgroupInclusiveAdd", SubgroupPrefixSumShaders.WgslSource);
        Assert.Contains("subgroupAdd", SubgroupPrefixSumShaders.WgslSource);
        Assert.DoesNotContain("select(", SubgroupPrefixSumShaders.WgslSource);
        Assert.DoesNotContain("local_invocation_id", SubgroupPrefixSumShaders.WgslSource);
    }

    [Fact]
    public void SparseStripRasterizer_CompressesLargeSolidRectangle_WithExactParity()
    {
        var rect = new VectorPath();
        rect.AddRect(20f, 20f, 460f, 300f);

        var sparse = new SparseStripRasterizer();
        SparseStripScene scene = sparse.BuildScene(rect, 512, 360);

        Assert.True(scene.Metrics.SolidRunCount > 0);
        Assert.True(scene.Metrics.SolidPixels > 100_000);
        Assert.True(scene.Metrics.SkippedPixels > 0);
        AssertStripSceneInvariants(scene);
        Assert.True(scene.Metrics.DenseToSparseByteRatio > 20.0,
            $"Expected >20x RGBA32 sparse-strip byte compression on 460x300 rect, got {scene.Metrics.DenseToSparseByteRatio:F2}x.");

        using var sparseFb = new LinearFramebuffer(512, 360);
        using var tileFb = new LinearFramebuffer(512, 360);
        var color = new Rgba32(16, 185, 129, 255);

        sparse.ExecuteScene(sparseFb, scene, color);
        new TileComputeRasterizer().Rasterize(tileFb, rect, color);

        AssertFramebuffersClose(tileFb, sparseFb, maxChannelDelta: 1);
    }

    [Fact]
    public void SparseStripRasterizer_PreservesPartialAlphaBackdropGaps_OnFractionalBorders()
    {
        var sparse = new SparseStripRasterizer();
        var tile = new TileComputeRasterizer();
        var borderColor = new Rgba32(148, 163, 184, 255);
        var bg = new Rgba32(36, 44, 62, 255);

        // 1a. 1px-stroked horizontal rectangle at fractional Y (y = 27.5f, width = 200px):
        //     matches TileComputeRasterizer within <= 2 premultiplied RGBA with zero dropped border pixels.
        var strokedRect = new VectorPath();
        strokedRect.AddRect(20f, 27.5f, 200f, 28f);
        var strokedPath = LineStroker.Stroke(strokedRect, 1f);

        SparseStripScene strokeScene = sparse.BuildScene(strokedPath, 260, 80);
        AssertStripSceneInvariants(strokeScene);

        using var sparseStrokeFb = new LinearFramebuffer(260, 80);
        using var tileStrokeFb = new LinearFramebuffer(260, 80);
        sparseStrokeFb.Clear(bg);
        tileStrokeFb.Clear(bg);

        sparse.ExecuteScene(sparseStrokeFb, strokeScene, borderColor);
        tile.Rasterize(tileStrokeFb, strokedPath, borderColor);
        AssertFramebuffersClose(tileStrokeFb, sparseStrokeFb, maxChannelDelta: 2);
        Assert.NotEqual(bg, sparseStrokeFb.GetPixel(120, 27));
        Assert.NotEqual(bg, sparseStrokeFb.GetPixel(120, 55));

        // 1b. 1px-stroked horizontal rectangle at integer Y (y = 27.0f, width = 200px):
        //     stroke spans [26.5, 27.5] and [54.5, 55.5], producing 0.5-coverage empty gaps where active.Count == 0.
        var halfCovRect = new VectorPath();
        halfCovRect.AddRect(20f, 27.0f, 200f, 28f);
        var halfCovPath = LineStroker.Stroke(halfCovRect, 1f);

        SparseStripScene halfCovScene = sparse.BuildScene(halfCovPath, 260, 80);
        AssertStripSceneInvariants(halfCovScene);
        Assert.True(halfCovScene.Metrics.AlphaRunCount > 0);

        using var sparseHalfFb = new LinearFramebuffer(260, 80);
        using var tileHalfFb = new LinearFramebuffer(260, 80);
        sparseHalfFb.Clear(bg);
        tileHalfFb.Clear(bg);

        sparse.ExecuteScene(sparseHalfFb, halfCovScene, borderColor);
        tile.Rasterize(tileHalfFb, halfCovPath, borderColor);
        AssertFramebuffersClose(tileHalfFb, sparseHalfFb, maxChannelDelta: 2);

        // Confirm mid-span top/bottom 0.5-coverage borders blended strictly between bg and borderColor.
        foreach (int y in new[] { 26, 27, 54, 55 })
        {
            Rgba32 px = sparseHalfFb.GetPixel(120, y);
            Assert.NotEqual(bg, px);
            Assert.NotEqual(borderColor, px);
        }

        // 2. Partial-alpha row adjacent to full-255 solid rows in the SAME 4-row strip band
        //    (strip Y=28..31: y=28 has 0.5 coverage, y=29..31 have 1.0 coverage — like a DesktopButton top edge + fill).
        var buttonFill = new VectorPath();
        buttonFill.AddRect(20f, 28.5f, 200f, 18f); // Top edge splits y=28 at 0.5; y=29..31 solid; bottom edge splits y=46 at 0.5.

        SparseStripScene buttonScene = sparse.BuildScene(buttonFill, 260, 64);
        AssertStripSceneInvariants(buttonScene);
        Assert.True(buttonScene.Metrics.AlphaRunCount > 0);
        Assert.True(buttonScene.Metrics.SolidRunCount > 0);

        var buttonColor = new Rgba32(46, 128, 232, 255);
        using var sparseBtnFb = new LinearFramebuffer(260, 64);
        using var tileBtnFb = new LinearFramebuffer(260, 64);
        sparseBtnFb.Clear(bg);
        tileBtnFb.Clear(bg);

        sparse.ExecuteScene(sparseBtnFb, buttonScene, buttonColor);
        tile.Rasterize(tileBtnFb, buttonFill, buttonColor);
        AssertFramebuffersClose(tileBtnFb, sparseBtnFb, maxChannelDelta: 2);

        // Verify mid-span partial edge (y=28), solid neighbor in same band (y=29..31), and bottom partial edge (y=46).
        Rgba32 midTop = sparseBtnFb.GetPixel(120, 28);
        Rgba32 midSolid = sparseBtnFb.GetPixel(120, 29);
        Rgba32 midBottom = sparseBtnFb.GetPixel(120, 46);
        Assert.NotEqual(bg, midTop);
        Assert.NotEqual(buttonColor, midTop);
        Assert.Equal(buttonColor, midSolid);
        Assert.Equal(buttonColor, sparseBtnFb.GetPixel(120, 30));
        Assert.Equal(buttonColor, sparseBtnFb.GetPixel(120, 31));
        Assert.NotEqual(bg, midBottom);
        Assert.NotEqual(buttonColor, midBottom);

        // 3. EvenOdd winding rule with partial-alpha gap across a double-wound region (27.5..28.5 is covered by outer+inner? Test half-row overlap).
        var evenOddRect = new VectorPath();
        evenOddRect.AddRect(16f, 12.25f, 180f, 10.5f);
        SparseStripScene eoScene = sparse.BuildScene(evenOddRect, 220, 40, WindingRule.EvenOdd);
        AssertStripSceneInvariants(eoScene);
        using var sparseEoFb = new LinearFramebuffer(220, 40);
        using var tileEoFb = new LinearFramebuffer(220, 40);
        sparseEoFb.Clear(bg);
        tileEoFb.Clear(bg);
        sparse.ExecuteScene(sparseEoFb, eoScene, buttonColor);
        tile.Rasterize(tileEoFb, evenOddRect, buttonColor, WindingRule.EvenOdd);
        AssertFramebuffersClose(tileEoFb, sparseEoFb, maxChannelDelta: 2);

        // 4. Prime height where bottom strip has rowsInStrip < 4 and a partial-alpha backdrop row.
        var bottomEdge = new VectorPath();
        bottomEdge.AddRect(12f, 21.5f, 150f, 10f);
        SparseStripScene bottomScene = sparse.BuildScene(bottomEdge, 180, 23);
        AssertStripSceneInvariants(bottomScene);
        using var sparseBotFb = new LinearFramebuffer(180, 23);
        using var tileBotFb = new LinearFramebuffer(180, 23);
        sparseBotFb.Clear(bg);
        tileBotFb.Clear(bg);
        sparse.ExecuteScene(sparseBotFb, bottomScene, buttonColor);
        tile.Rasterize(tileBotFb, bottomEdge, buttonColor);
        AssertFramebuffersClose(tileBotFb, sparseBotFb, maxChannelDelta: 2);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 5)]
    [InlineData(17, 19)]
    [InlineData(127, 97)]
    [InlineData(257, 193)]
    public void SparseStripRasterizer_MatchesTileCompute_AcrossPrimeDimensionsAndRules(int width, int height)
    {
        var star = BuildFivePointStar(width * 0.5f, height * 0.5f, MathF.Min(width, height) * 0.42f, MathF.Min(width, height) * 0.18f);
        var color = new Rgba32(59, 130, 246, 200);
        var bg = new Rgba32(15, 23, 42, 255);

        foreach (WindingRule rule in new[] { WindingRule.NonZero, WindingRule.EvenOdd })
        {
            using var sparseFb = new LinearFramebuffer(width, height);
            using var tileFb = new LinearFramebuffer(width, height);
            sparseFb.Clear(bg);
            tileFb.Clear(bg);

            new SparseStripRasterizer().Rasterize(sparseFb, star, color, rule);
            new TileComputeRasterizer().Rasterize(tileFb, star, color, rule);

            AssertFramebuffersClose(tileFb, sparseFb, maxChannelDelta: 2);
        }
    }

    [Fact]
    public void SparseStripRasterizer_HandlesHoles_OffViewport_And_ClipRect()
    {
        // Outer CW square + inner CCW hole
        var ring = new VectorPath();
        ring.AddRect(20, 20, 80, 80);
        ring.MoveTo(40, 40);
        ring.LineTo(40, 80);
        ring.LineTo(80, 80);
        ring.LineTo(80, 40);
        ring.Close();

        using var sparseFb = new LinearFramebuffer(128, 128);
        using var tileFb = new LinearFramebuffer(128, 128);
        new SparseStripRasterizer().Rasterize(sparseFb, ring, Rgba32.Red, WindingRule.NonZero);
        new TileComputeRasterizer().Rasterize(tileFb, ring, Rgba32.Red, WindingRule.NonZero);
        AssertFramebuffersClose(tileFb, sparseFb, maxChannelDelta: 1);
        Assert.Equal(Rgba32.Transparent, sparseFb.GetPixel(60, 60)); // Hole interior empty
        Assert.Equal(Rgba32.Red, sparseFb.GetPixel(30, 30));         // Ring solid

        // Off-viewport rectangle crossing left (x < 0), right (x > width), top (y < 0), bottom (y > height)
        var spanning = new VectorPath();
        spanning.AddRect(-50f, -30f, 220f, 180f);
        using var spanSparse = new LinearFramebuffer(128, 128);
        using var spanTile = new LinearFramebuffer(128, 128);
        new SparseStripRasterizer().Rasterize(spanSparse, spanning, Rgba32.Green);
        new TileComputeRasterizer().Rasterize(spanTile, spanning, Rgba32.Green);
        AssertFramebuffersClose(spanTile, spanSparse, maxChannelDelta: 1);
        Assert.Equal(Rgba32.Green, spanSparse.GetPixel(0, 0));
        Assert.Equal(Rgba32.Green, spanSparse.GetPixel(127, 127));

        // Partial crossing left edge only (x = -40 .. 60) -> exercises pure left-backdrop seed AND x=0 split
        var leftEdge = new VectorPath();
        leftEdge.AddRect(-40f, 10f, 100f, 50f);
        using var leftSparse = new LinearFramebuffer(128, 96);
        using var leftTile = new LinearFramebuffer(128, 96);
        new SparseStripRasterizer().Rasterize(leftSparse, leftEdge, Rgba32.Blue);
        new TileComputeRasterizer().Rasterize(leftTile, leftEdge, Rgba32.Blue);
        AssertFramebuffersClose(leftTile, leftSparse, maxChannelDelta: 1);

        // Clip rect restricts output strictly
        var full = new VectorPath();
        full.AddRect(0, 0, 128, 128);
        using var clippedFb = new LinearFramebuffer(128, 128);
        var scene = new SparseStripRasterizer().BuildScene(full, 128, 128);
        new SparseStripRasterizer().ExecuteScene(clippedFb, scene, Rgba32.White, RectF.FromLTRB(32, 24, 64, 48));
        Assert.Equal(Rgba32.Transparent, clippedFb.GetPixel(10, 10));
        Assert.Equal(Rgba32.White, clippedFb.GetPixel(40, 30));
        Assert.Equal(Rgba32.Transparent, clippedFb.GetPixel(70, 30));

        // NaN clip rect safely skips drawing
        using var nanClipFb = new LinearFramebuffer(64, 64);
        new SparseStripRasterizer().ExecuteScene(nanClipFb, scene, Rgba32.White, RectF.FromLTRB(float.NaN, 0, 64, 64));
        Assert.Equal(Rgba32.Transparent, nanClipFb.GetPixel(32, 32));

        // Infinite / huge clip rects behave as unclipped (avoid (-Inf) + (+Inf) = NaN in RectF.Right)
        using var infClipFb = new LinearFramebuffer(64, 64);
        new SparseStripRasterizer().ExecuteScene(infClipFb, scene, Rgba32.White, new RectF(0f, 0f, float.PositiveInfinity, float.PositiveInfinity));
        Assert.Equal(Rgba32.White, infClipFb.GetPixel(32, 32));
        using var hugeClipFb = new LinearFramebuffer(64, 64);
        new SparseStripRasterizer().ExecuteScene(hugeClipFb, scene, Rgba32.White, RectF.FromLTRB(-1e30f, -1e30f, 1e30f, 1e30f));
        Assert.Equal(Rgba32.White, hugeClipFb.GetPixel(32, 32));

        // Clipping an AlphaStrip run horizontally exercises startSkip = clampedStartX - runX
        var diagCircle = new VectorPath();
        diagCircle.AddCircle(64f, 64f, 40f);
        var circleScene = new SparseStripRasterizer().BuildScene(diagCircle, 128, 128);
        AssertStripSceneInvariants(circleScene);
        using var unclippedCircle = new LinearFramebuffer(128, 128);
        using var clippedCircle = new LinearFramebuffer(128, 128);
        var alphaClip = RectF.FromLTRB(33, 41, 79, 89);
        new SparseStripRasterizer().ExecuteScene(unclippedCircle, circleScene, Rgba32.Green);
        new SparseStripRasterizer().ExecuteScene(clippedCircle, circleScene, Rgba32.Green, alphaClip);
        for (int y = 0; y < 128; y++)
        {
            for (int x = 0; x < 128; x++)
            {
                bool insideClip = x >= 33 && x < 79 && y >= 41 && y < 89;
                Assert.Equal(insideClip ? unclippedCircle.GetPixel(x, y) : Rgba32.Transparent, clippedCircle.GetPixel(x, y));
            }
        }

        // Negative-coordinate diagonal crossing across x = 0
        var negDiag = new VectorPath();
        negDiag.MoveTo(-15f, 5f);
        negDiag.LineTo(35f, 25f);
        negDiag.LineTo(15f, 60f);
        negDiag.LineTo(-25f, 40f);
        negDiag.Close();
        using var negSparse = new LinearFramebuffer(96, 80);
        using var negTile = new LinearFramebuffer(96, 80);
        new SparseStripRasterizer().Rasterize(negSparse, negDiag, Rgba32.Red);
        new TileComputeRasterizer().Rasterize(negTile, negDiag, Rgba32.Red);
        AssertFramebuffersClose(negTile, negSparse, maxChannelDelta: 2);

        // Multi-strip row (two disjoint rectangles sharing the same Y strip band)
        var twoRects = new VectorPath();
        twoRects.AddRect(8, 16, 20, 20);
        twoRects.AddRect(72, 16, 20, 20);
        var twoScene = new SparseStripRasterizer().BuildScene(twoRects, 128, 64);
        AssertStripSceneInvariants(twoScene);
        Assert.True(twoScene.Metrics.StripCount >= 2 || twoScene.Metrics.SolidRunCount >= 2);
        using var twoSparse = new LinearFramebuffer(128, 64);
        using var twoTile = new LinearFramebuffer(128, 64);
        new SparseStripRasterizer().ExecuteScene(twoSparse, twoScene, Rgba32.Blue);
        new TileComputeRasterizer().Rasterize(twoTile, twoRects, Rgba32.Blue);
        AssertFramebuffersClose(twoTile, twoSparse, maxChannelDelta: 1);
    }

    [Fact]
    public void SparseStripTileComputeBackend_PlugsIntoGpuTileComputeRasterizer_Honestly()
    {
        var cmd = new VectorCommandBuffer();
        cmd.RecordClear(Rgba32.White);

        var circle = new VectorPath();
        circle.AddCircle(64f, 64f, 40f);
        cmd.RecordFillPath(circle, new Rgba32(15, 130, 220, 220));

        var rect = new VectorPath();
        rect.AddRect(30f, 30f, 68f, 68f);
        cmd.RecordStrokePath(rect, new Paint(Rgba32.Red, PaintStyle.Stroke, StrokeWidth: 4f, Cap: StrokeCap.Round));

        var sparseRaster = new GpuTileComputeRasterizer(SparseStripTileComputeBackend.Instance);
        var cpuTileRaster = new GpuTileComputeRasterizer(CpuTileComputeBackend.Instance);

        Assert.False(sparseRaster.IsHardwareAccelerated);
        Assert.Equal("SparseStripTileCompute", sparseRaster.Backend.BackendName);

        using var sparseFb = new LinearFramebuffer(128, 128);
        using var tileFb = new LinearFramebuffer(128, 128);
        sparseRaster.Execute(cmd, sparseFb);
        cpuTileRaster.Execute(cmd, tileFb);

        AssertFramebuffersClose(tileFb, sparseFb, maxChannelDelta: 2);
    }

    [Fact]
    public void SparseStripRasterizer_AdversarialDegenerateAndNonFiniteInputs_DoNotCrashOrHang()
    {
        var raster = new SparseStripRasterizer();
        using var fb = new LinearFramebuffer(64, 64);

        // Empty / 2-point path
        var empty = new VectorPath();
        raster.Rasterize(fb, empty, Rgba32.Red);

        var line = new VectorPath();
        line.MoveTo(0, 0);
        line.LineTo(32, 32);
        raster.Rasterize(fb, line, Rgba32.Red);

        // Non-finite and extreme finite float segments MUST NOT poison valid geometry on the same scanline.
        PathSegmentGpu[] badSegs =
        [
            new(float.NaN, 0, 10, 10, 0, 0, 10, 10),
            new(float.PositiveInfinity, 0, 10, 10, 0, 0, 10, 10),
            new(0, float.NegativeInfinity, 10, 10, 0, 0, 10, 10),
            new(-2e38f, -2e38f, 2e38f, 2e38f, -2e38f, -2e38f, 2e38f, 2e38f),
            new(5f, 10f, 50f, 10f, 5f, 10f, 50f, 10f), // horizontal only
            // Valid CW square at [4..16] x [24..44] (strictly left of y = x so its winding is uncancelled)
            new(4f, 24f, 16f, 24f, 4f, 24f, 16f, 24f),
            new(16f, 24f, 16f, 44f, 16f, 24f, 16f, 44f),
            new(16f, 44f, 4f, 44f, 4f, 44f, 16f, 44f),
            new(4f, 44f, 4f, 24f, 4f, 24f, 4f, 44f),
        ];
        SparseStripScene badScene = raster.BuildScene(badSegs, 64, 64);
        AssertStripSceneInvariants(badScene);
        raster.ExecuteScene(fb, badScene, Rgba32.Red);
        // (-2e38, -2e38) -> (2e38, 2e38) crosses y=34 at x=0 in double precision (+1 winding across row),
        // canceling the CW square [-1 winding] inside [4..16] with zero NaN poisoning across the scanline.
        Assert.Equal(Rgba32.Red, fb.GetPixel(2, 34));
        Assert.Equal(Rgba32.Transparent, fb.GetPixel(10, 34));
        Assert.Equal(Rgba32.Red, fb.GetPixel(50, 34));

        // Backend validation guards: out-of-range segment slice, invalid winding rule, unknown op skipped
        var badDesc = new TileComputeDispatchDescriptor(32, 32, 16, 2, 2, 0, 1, 4);
        var oobBatch = new TileDispatchBatch(
            badDesc,
            [],
            [new VectorDrawCommandGpu((uint)VectorCommandOp.FillPath, 5, 10, Rgba32.Red.ToRgbaUint(), (uint)WindingRule.NonZero, 0, 0, 32, 32)],
            [], [], []);
        Assert.Throws<InvalidOperationException>(() => SparseStripTileComputeBackend.Instance.Execute(oobBatch, fb));

        var badRuleBatch = new TileDispatchBatch(
            badDesc,
            [new PathSegmentGpu(0, 0, 10, 10, 0, 0, 10, 10)],
            [new VectorDrawCommandGpu((uint)VectorCommandOp.FillPath, 0, 1, Rgba32.Red.ToRgbaUint(), 99u, 0, 0, 32, 32)],
            [], [], []);
        Assert.Throws<ArgumentOutOfRangeException>(() => SparseStripTileComputeBackend.Instance.Execute(badRuleBatch, fb));

        using var noopFb = new LinearFramebuffer(32, 32);
        var unknownOpBatch = new TileDispatchBatch(
            badDesc,
            [new PathSegmentGpu(0, 0, 10, 10, 0, 0, 10, 10)],
            [new VectorDrawCommandGpu(99u, 0, 1, Rgba32.Red.ToRgbaUint(), (uint)WindingRule.NonZero, 0, 0, 32, 32)],
            [], [], []);
        SparseStripTileComputeBackend.Instance.Execute(unknownOpBatch, noopFb);
        Assert.Equal(Rgba32.Transparent, noopFb.GetPixel(5, 5));

        // Deterministic randomized multi-triangle parity sweep (incl. double-wound NonZero vs EvenOdd)
        var rng = new Random(1337);
        for (int trial = 0; trial < 8; trial++)
        {
            var poly = new VectorPath();
            for (int t = 0; t < 3; t++)
            {
                poly.MoveTo((float)(rng.NextDouble() * 110 - 15), (float)(rng.NextDouble() * 90 - 10));
                poly.LineTo((float)(rng.NextDouble() * 110 - 15), (float)(rng.NextDouble() * 90 - 10));
                poly.LineTo((float)(rng.NextDouble() * 110 - 15), (float)(rng.NextDouble() * 90 - 10));
                poly.Close();
            }

            using var sFb = new LinearFramebuffer(96, 80);
            using var tFb = new LinearFramebuffer(96, 80);
            raster.Rasterize(sFb, poly, new Rgba32(234, 88, 12, 220), trial % 2 == 0 ? WindingRule.NonZero : WindingRule.EvenOdd);
            new TileComputeRasterizer().Rasterize(tFb, poly, new Rgba32(234, 88, 12, 220), trial % 2 == 0 ? WindingRule.NonZero : WindingRule.EvenOdd);
            AssertFramebuffersClose(tFb, sFb, maxChannelDelta: 2);
        }
    }

    private static void AssertStripSceneInvariants(SparseStripScene scene)
    {
        long totalPixels = (long)scene.Width * scene.Height;
        Assert.Equal(totalPixels, scene.Metrics.SolidPixels + scene.Metrics.AlphaPixels + scene.Metrics.SkippedPixels);

        for (int i = 0; i < scene.Strips.Length; i++)
        {
            SparseStripGpu s = scene.Strips[i];
            Assert.True(s.Width > 0);
            Assert.True((ulong)s.X + s.Width <= (ulong)scene.Width);
            Assert.True(s.Y < (uint)scene.Height);
            Assert.True((ulong)s.AlphaOffset + s.Width <= (ulong)scene.AlphaColumns.Length);

            if (i > 0 && scene.Strips[i - 1].Y == s.Y)
            {
                SparseStripGpu prev = scene.Strips[i - 1];
                Assert.True((ulong)prev.X + prev.Width <= s.X, "Strips on the same row must not overlap.");
            }
        }
    }

    private static VectorPath BuildFivePointStar(float cx, float cy, float outerR, float innerR)
    {
        var path = new VectorPath();
        for (int i = 0; i < 10; i++)
        {
            float angle = -MathF.PI * 0.5f + i * MathF.PI / 5f;
            float r = (i & 1) == 0 ? outerR : innerR;
            float x = cx + MathF.Cos(angle) * r;
            float y = cy + MathF.Sin(angle) * r;
            if (i == 0) path.MoveTo(x, y);
            else path.LineTo(x, y);
        }
        path.Close();
        return path;
    }

    private static void AssertFramebuffersClose(LinearFramebuffer expected, LinearFramebuffer actual, int maxChannelDelta)
    {
        Assert.Equal(expected.Width, actual.Width);
        Assert.Equal(expected.Height, actual.Height);

        int maxSeen = 0;
        int worstX = 0, worstY = 0;
        Rgba32 worstE = default, worstA = default;

        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
            {
                Rgba32 e = expected.GetPixel(x, y);
                Rgba32 a = actual.GetPixel(x, y);

                int da = Math.Abs(e.A - a.A);
                // Compare premultiplied channels universally (avoids undefined straight-RGB jumps at A=0 vs A=1),
                // and also compare straight RGB whenever both pixels are materially opaque.
                int dPr = Math.Abs((e.R * e.A + 127) / 255 - (a.R * a.A + 127) / 255);
                int dPg = Math.Abs((e.G * e.A + 127) / 255 - (a.G * a.A + 127) / 255);
                int dPb = Math.Abs((e.B * e.A + 127) / 255 - (a.B * a.A + 127) / 255);
                int d = Math.Max(Math.Max(da, dPr), Math.Max(dPg, dPb));

                if (e.A >= 16 && a.A >= 16)
                {
                    int dStraight = Math.Max(
                        Math.Max(Math.Abs(e.R - a.R), Math.Abs(e.G - a.G)),
                        Math.Abs(e.B - a.B));
                    d = Math.Max(d, dStraight);
                }

                if (d > maxSeen)
                {
                    maxSeen = d;
                    worstX = x;
                    worstY = y;
                    worstE = e;
                    worstA = a;
                }
            }
        }

        Assert.True(maxSeen <= maxChannelDelta,
            $"Max channel delta {maxSeen} > {maxChannelDelta} at ({worstX},{worstY}): expected {worstE}, actual {worstA}.");
    }

    private static string? FindExecutable(string name)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string full = Path.Combine(dir.Trim(), name);
            if (File.Exists(full)) return full;
        }
        return null;
    }
}
