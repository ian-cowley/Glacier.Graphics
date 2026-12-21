namespace Glacier.Graphics.Tests;

using System;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using Glacier.Graphics.Codecs.Jpeg;
using Glacier.Graphics.Codecs.Png;
using Glacier.Graphics.Compute;
using Xunit;
using Xunit.Abstractions;

public sealed class Arm64NeonParityTests(ITestOutputHelper output)
{
    private void LogParity(string message)
    {
        output.WriteLine(message);
        Console.WriteLine(message);
    }

    [Fact]
    public void Arm64_HardwareSupport_Check()
    {
        var arch = RuntimeInformation.ProcessArchitecture;
        bool advSimd = AdvSimd.IsSupported;
        bool advSimdArm64 = AdvSimd.Arm64.IsSupported;
        LogParity($"[PARITY] Glacier.Graphics arch={arch} AdvSimd={advSimd} AdvSimd.Arm64={advSimdArm64}");

        if (arch == Architecture.Arm64)
        {
            Assert.True(advSimd, "Expected AdvSimd.IsSupported on ARM64.");
            Assert.True(advSimdArm64, "Expected AdvSimd.Arm64.IsSupported on ARM64.");
        }
    }

    [Fact]
    public void JpegAanFdct_MatchesScalarReference()
    {
        var rng = new Random(1337);
        float maxAbs = 0f;
        float maxRel = 0f;
        double dot = 0, normA = 0, normB = 0;

        float[] blockSimd = new float[64];
        float[] blockRef = new float[64];

        for (int trial = 0; trial < 32; trial++)
        {
            for (int i = 0; i < 64; i++)
            {
                float v = trial switch
                {
                    0 => i == 0 ? 100f : 0f,
                    1 => 127f,
                    2 => ((i & 1) == 0) ? -128f : 127f,
                    3 => (i * 4) - 128f,
                    _ => (float)(rng.NextDouble() * 255.0 - 128.0)
                };
                blockSimd[i] = v;
                blockRef[i] = v;
            }

            JpegAanFdct.Transform8x8(blockSimd);
            ScalarAanFdct(blockRef);

            for (int i = 0; i < 64; i++)
            {
                float a = blockSimd[i];
                float b = blockRef[i];
                Assert.True(float.IsFinite(a), $"Non-finite FDCT output at trial {trial}, idx {i}");
                float abs = MathF.Abs(a - b);
                if (abs > maxAbs) maxAbs = abs;
                float denom = MathF.Max(MathF.Abs(b), 1e-3f);
                float rel = abs / denom;
                if (rel > maxRel) maxRel = rel;
                dot += (double)a * b;
                normA += (double)a * a;
                normB += (double)b * b;
            }
        }

        double cos = dot / (Math.Sqrt(normA) * Math.Sqrt(normB));
        LogParity($"[PARITY] JpegAanFdct maxAbsErr={maxAbs:E3} maxRelErr={maxRel:E3} cosSim={cos:F9} AdvSimd.Arm64={AdvSimd.Arm64.IsSupported}");
        Assert.True(maxAbs <= 1e-3f, $"FDCT maxAbsErr too high: {maxAbs}");
        Assert.True(cos >= 0.999999, $"FDCT cosSim too low: {cos}");
    }

    [Fact]
    public void JpegAanIdct_MatchesScalarReference_AndRoundTrips()
    {
        var rng = new Random(4242);
        float maxAbs = 0f;
        float maxRel = 0f;
        float maxRtAbs = 0f;
        double dot = 0, normA = 0, normB = 0;

        float[] orig = new float[64];
        float[] blockSimd = new float[64];
        float[] blockRef = new float[64];

        for (int trial = 0; trial < 32; trial++)
        {
            for (int i = 0; i < 64; i++)
            {
                float v = trial switch
                {
                    0 => i == 0 ? 500f : 0f,
                    1 => i == 63 ? -250f : 0f,
                    2 => ((i & 7) - 3.5f) * 30f,
                    _ => (float)(rng.NextDouble() * 400.0 - 200.0)
                };
                blockSimd[i] = v;
                blockRef[i] = v;
            }

            JpegAanIdct.Transform8x8(blockSimd);
            ScalarAanIdct(blockRef);

            for (int i = 0; i < 64; i++)
            {
                float a = blockSimd[i];
                float b = blockRef[i];
                Assert.True(float.IsFinite(a), $"Non-finite IDCT output at trial {trial}, idx {i}");
                float abs = MathF.Abs(a - b);
                if (abs > maxAbs) maxAbs = abs;
                float denom = MathF.Max(MathF.Abs(b), 1e-3f);
                float rel = abs / denom;
                if (rel > maxRel) maxRel = rel;
                dot += (double)a * b;
                normA += (double)a * a;
                normB += (double)b * b;
            }

            // Full FDCT -> IDCT round-trip
            for (int i = 0; i < 64; i++)
            {
                orig[i] = (float)(rng.NextDouble() * 255.0 - 128.0);
                blockSimd[i] = orig[i];
            }
            JpegAanFdct.Transform8x8(blockSimd);
            JpegAanIdct.Transform8x8(blockSimd);
            for (int i = 0; i < 64; i++)
            {
                float err = MathF.Abs(blockSimd[i] - orig[i]);
                if (err > maxRtAbs) maxRtAbs = err;
            }
        }

        double cos = dot / (Math.Sqrt(normA) * Math.Sqrt(normB));
        LogParity($"[PARITY] JpegAanIdct maxAbsErr={maxAbs:E3} maxRelErr={maxRel:E3} cosSim={cos:F9} roundTripMaxAbs={maxRtAbs:E3} AdvSimd.Arm64={AdvSimd.Arm64.IsSupported}");
        Assert.True(maxAbs <= 1e-3f, $"IDCT maxAbsErr too high: {maxAbs}");
        Assert.True(cos >= 0.999999, $"IDCT cosSim too low: {cos}");
        Assert.True(maxRtAbs <= 1e-3f, $"FDCT->IDCT round-trip maxAbsErr too high: {maxRtAbs}");
    }

    [Fact]
    public void PngFilters_ApplyAndReconstruct_BitExactVsScalar()
    {
        var rng = new Random(9001);
        int[] lengths = [0, 1, 3, 4, 15, 16, 17, 19, 20, 31, 32, 33, 48, 63, 64, 65, 128, 257, 519];
        int[] bpps = [1, 3, 4];
        int casesChecked = 0;

        foreach (int bpp in bpps)
        {
            foreach (int len in lengths)
            {
                byte[] cur = new byte[len];
                byte[] prior = new byte[len];
                rng.NextBytes(cur);
                rng.NextBytes(prior);

                for (byte filter = 0; filter <= 4; filter++)
                {
                    foreach (bool hasPrior in new[] { false, true })
                    {
                        ReadOnlySpan<byte> priorSpan = hasPrior ? prior : ReadOnlySpan<byte>.Empty;

                        byte[] filteredSimd = new byte[len];
                        byte[] filteredRef = new byte[len];

                        PngFilters.ApplyFilter(filter, cur, priorSpan, filteredSimd, bpp);
                        ScalarApplyFilter(filter, cur, priorSpan, filteredRef, bpp);

                        Assert.Equal(filteredRef, filteredSimd);

                        byte[] reconSimd = (byte[])filteredSimd.Clone();
                        byte[] reconRef = (byte[])filteredRef.Clone();

                        PngFilters.ReconstructScanline(filter, reconSimd, priorSpan, bpp);
                        ScalarReconstructScanline(filter, reconRef, priorSpan, bpp);

                        Assert.Equal(reconRef, reconSimd);
                        Assert.Equal(cur, reconSimd);
                        casesChecked++;
                    }
                }
            }
        }

        LogParity($"[PARITY] PngFilters cases={casesChecked} maxByteDiff=0 (bit-exact) AdvSimd={AdvSimd.IsSupported}");
    }

    [Fact]
    public void SubgroupPrefixSum_BitExactVsScalar()
    {
        var rng = new Random(777);
        int[] subgroupSizes = [1, 2, 4, 8, 16, 32, 64];
        int[] lengths = [0, 1, 2, 3, 4, 5, 7, 8, 9, 15, 16, 17, 31, 32, 33, 63, 64, 65, 100, 511, 1024];
        int casesChecked = 0;

        foreach (int sg in subgroupSizes)
        {
            foreach (int len in lengths)
            {
                uint[] input = new uint[len];
                for (int i = 0; i < len; i++)
                {
                    // Mix small values and huge values to exercise wrapping u32 arithmetic
                    input[i] = (i % 7 == 0) ? (uint.MaxValue - (uint)rng.Next(0, 1000)) : (uint)rng.Next(0, 50000);
                }

                uint[] excSimd = new uint[len];
                uint[] excRef = new uint[len];
                SubgroupPrefixSum.SubgroupExclusiveAdd(input, excSimd, sg);
                SubgroupPrefixSum.ScalarSubgroupExclusiveAdd(input, excRef, sg);
                Assert.Equal(excRef, excSimd);

                uint[] incSimd = new uint[len];
                uint[] incRef = new uint[len];
                SubgroupPrefixSum.SubgroupInclusiveAdd(input, incSimd, sg);
                SubgroupPrefixSum.ScalarSubgroupInclusiveAdd(input, incRef, sg);
                Assert.Equal(incRef, incSimd);

                // In-place aliasing check
                uint[] excInPlace = (uint[])input.Clone();
                SubgroupPrefixSum.SubgroupExclusiveAdd(excInPlace, excInPlace, sg);
                Assert.Equal(excRef, excInPlace);

                uint[] incInPlace = (uint[])input.Clone();
                SubgroupPrefixSum.SubgroupInclusiveAdd(incInPlace, incInPlace, sg);
                Assert.Equal(incRef, incInPlace);

                casesChecked++;
            }
        }

        LogParity($"[PARITY] SubgroupPrefixSum cases={casesChecked} maxDiff=0 (exact wrapping u32) AdvSimd={AdvSimd.IsSupported}");
    }

    // -------------------------------------------------------------------------
    // Scalar reference implementations
    // -------------------------------------------------------------------------

    private static float[] CreateAanScales()
    {
        float[] s = new float[8];
        s[0] = 1.0f;
        for (int k = 1; k < 8; k++)
            s[k] = MathF.Sqrt(2.0f) * MathF.Cos(k * MathF.PI / 16.0f);
        return s;
    }

    private static float[] CreateInvAanScales()
    {
        float[] s = new float[8];
        float norm = 1.0f / (2.0f * MathF.Sqrt(2.0f));
        s[0] = norm;
        for (int k = 1; k < 8; k++)
            s[k] = norm / (MathF.Sqrt(2.0f) * MathF.Cos(k * MathF.PI / 16.0f));
        return s;
    }

    private static void ScalarAanFdct(Span<float> block)
    {
        float[] inv = CreateInvAanScales();
        for (int row = 0; row < 8; row++) ScalarFdct1D(block.Slice(row * 8, 8));
        ScalarTranspose8x8(block);
        for (int col = 0; col < 8; col++) ScalarFdct1D(block.Slice(col * 8, 8));
        ScalarTranspose8x8(block);
        for (int r = 0; r < 8; r++)
            for (int c = 0; c < 8; c++)
                block[r * 8 + c] *= inv[r] * inv[c];
    }

    private static void ScalarFdct1D(Span<float> d)
    {
        float tmp0 = d[0] + d[7], tmp7 = d[0] - d[7];
        float tmp1 = d[1] + d[6], tmp6 = d[1] - d[6];
        float tmp2 = d[2] + d[5], tmp5 = d[2] - d[5];
        float tmp3 = d[3] + d[4], tmp4 = d[3] - d[4];

        float tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3;
        float tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;

        d[0] = tmp10 + tmp11;
        d[4] = tmp10 - tmp11;

        float z1 = (tmp12 + tmp13) * 0.707106781f;
        d[2] = tmp13 + z1;
        d[6] = tmp13 - z1;

        float o10 = tmp4 + tmp5, o11 = tmp5 + tmp6, o12 = tmp6 + tmp7;
        float z5 = (o10 - o12) * 0.382683433f;
        float z2 = 0.541196100f * o10 + z5;
        float z4 = 1.306562965f * o12 + z5;
        float z3 = o11 * 0.707106781f;

        float z11 = tmp7 + z3, z13 = tmp7 - z3;
        d[5] = z13 + z2;
        d[3] = z13 - z2;
        d[1] = z11 + z4;
        d[7] = z11 - z4;
    }

    private static void ScalarAanIdct(Span<float> block)
    {
        float[] sc = CreateAanScales();
        for (int r = 0; r < 8; r++)
            for (int c = 0; c < 8; c++)
                block[r * 8 + c] *= sc[r] * sc[c];
        for (int row = 0; row < 8; row++) ScalarIdct1D(block.Slice(row * 8, 8), 1.0f);
        ScalarTranspose8x8(block);
        for (int col = 0; col < 8; col++) ScalarIdct1D(block.Slice(col * 8, 8), 0.125f);
        ScalarTranspose8x8(block);
    }

    private static void ScalarIdct1D(Span<float> d, float scale)
    {
        float tmp0 = d[0], tmp1 = d[2], tmp2 = d[4], tmp3 = d[6];
        float tmp10 = tmp0 + tmp2, tmp11 = tmp0 - tmp2;
        float tmp13 = tmp1 + tmp3;
        float tmp12 = (tmp1 - tmp3) * 1.41421356f - tmp13;

        float tmp0e = tmp10 + tmp13, tmp3e = tmp10 - tmp13;
        float tmp1e = tmp11 + tmp12, tmp2e = tmp11 - tmp12;

        float tmp4 = d[1], tmp5 = d[3], tmp6 = d[5], tmp7 = d[7];
        float z13 = tmp6 + tmp5, z10 = tmp6 - tmp5;
        float z11 = tmp4 + tmp7, z12 = tmp4 - tmp7;

        float tmp7o = z11 + z13;
        float tmp11o = (z11 - z13) * 1.41421356f;
        float z5 = (z10 + z12) * 1.847759065f;
        float tmp10o = 1.0823922f * z12 - z5;
        float tmp12o = -2.61312593f * z10 + z5;
        float tmp6o = tmp12o - tmp7o;
        float tmp5o = tmp11o - tmp6o;
        float tmp4o = -(tmp10o + tmp5o);

        d[0] = (tmp0e + tmp7o) * scale;
        d[7] = (tmp0e - tmp7o) * scale;
        d[1] = (tmp1e + tmp6o) * scale;
        d[6] = (tmp1e - tmp6o) * scale;
        d[2] = (tmp2e + tmp5o) * scale;
        d[5] = (tmp2e - tmp5o) * scale;
        d[3] = (tmp3e + tmp4o) * scale;
        d[4] = (tmp3e - tmp4o) * scale;
    }

    private static void ScalarTranspose8x8(Span<float> block)
    {
        for (int i = 0; i < 8; i++)
            for (int j = i + 1; j < 8; j++)
                (block[i * 8 + j], block[j * 8 + i]) = (block[j * 8 + i], block[i * 8 + j]);
    }

    private static void ScalarApplyFilter(byte filter, ReadOnlySpan<byte> cur, ReadOnlySpan<byte> prior, Span<byte> dst, int bpp)
    {
        for (int i = 0; i < cur.Length; i++)
        {
            byte a = i >= bpp ? cur[i - bpp] : (byte)0;
            byte b = !prior.IsEmpty ? prior[i] : (byte)0;
            byte c = (!prior.IsEmpty && i >= bpp) ? prior[i - bpp] : (byte)0;
            dst[i] = filter switch
            {
                0 => cur[i],
                1 => (byte)(cur[i] - a),
                2 => (byte)(cur[i] - b),
                3 => (byte)(cur[i] - ((a + b) >> 1)),
                _ => (byte)(cur[i] - PngFilters.PaethPredictor(a, b, c))
            };
        }
    }

    private static void ScalarReconstructScanline(byte filter, Span<byte> cur, ReadOnlySpan<byte> prior, int bpp)
    {
        for (int i = 0; i < cur.Length; i++)
        {
            byte a = i >= bpp ? cur[i - bpp] : (byte)0;
            byte b = !prior.IsEmpty ? prior[i] : (byte)0;
            byte c = (!prior.IsEmpty && i >= bpp) ? prior[i - bpp] : (byte)0;
            cur[i] = filter switch
            {
                0 => cur[i],
                1 => (byte)(cur[i] + a),
                2 => (byte)(cur[i] + b),
                3 => (byte)(cur[i] + ((a + b) >> 1)),
                _ => (byte)(cur[i] + PngFilters.PaethPredictor(a, b, c))
            };
        }
    }
}
