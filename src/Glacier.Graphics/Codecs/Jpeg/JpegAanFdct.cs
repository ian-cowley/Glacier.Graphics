namespace Glacier.Graphics.Codecs.Jpeg;

using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

/// <summary>
/// Arai-Agne-Barrowes (AAN) 8-point forward DCT algorithm.
/// SIMD-vectorized across 8 parallel lanes using Vector256&lt;float&gt; with in-register AVX 8x8 transpose,
/// 4-lane ARM64 NEON (AdvSimd) quadrant butterflies, and exact scalar fallback.
/// Matches <see cref="JpegAanIdct"/> normalization.
/// </summary>
public static class JpegAanFdct
{
    private static readonly float[] InvAanScales = CreateInvAanScales();

    private static float[] CreateInvAanScales()
    {
        float[] s = new float[8];
        float norm = 1.0f / (2.0f * MathF.Sqrt(2.0f));
        s[0] = norm;
        for (int k = 1; k < 8; k++)
        {
            s[k] = norm / (MathF.Sqrt(2.0f) * MathF.Cos(k * MathF.PI / 16.0f));
        }
        return s;
    }

    /// <summary>
    /// Performs 2D 8x8 forward discrete cosine transform using the AAN algorithm.
    /// Input is 64 spatial samples centered at 0 (i.e. sample - 128); output is 64 DCT coefficients.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Transform8x8(Span<float> block)
    {
        if (block.Length < 64) throw new ArgumentException("Block must contain 64 samples.");

        if (Vector256.IsHardwareAccelerated && Avx.IsSupported)
        {
            Transform8x8Vector256(block);
            return;
        }

        if (AdvSimd.Arm64.IsSupported)
        {
            Transform8x8AdvSimd(block);
            return;
        }

        Transform8x8Scalar(block);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Transform8x8AdvSimd(Span<float> block)
    {
        var tl0 = Vector128.Create(block.Slice(0, 4));
        var tr0 = Vector128.Create(block.Slice(4, 4));
        var tl1 = Vector128.Create(block.Slice(8, 4));
        var tr1 = Vector128.Create(block.Slice(12, 4));
        var tl2 = Vector128.Create(block.Slice(16, 4));
        var tr2 = Vector128.Create(block.Slice(20, 4));
        var tl3 = Vector128.Create(block.Slice(24, 4));
        var tr3 = Vector128.Create(block.Slice(28, 4));
        var bl0 = Vector128.Create(block.Slice(32, 4));
        var br0 = Vector128.Create(block.Slice(36, 4));
        var bl1 = Vector128.Create(block.Slice(40, 4));
        var br1 = Vector128.Create(block.Slice(44, 4));
        var bl2 = Vector128.Create(block.Slice(48, 4));
        var br2 = Vector128.Create(block.Slice(52, 4));
        var bl3 = Vector128.Create(block.Slice(56, 4));
        var br3 = Vector128.Create(block.Slice(60, 4));

        // Transpose each 4x4 quadrant so rows transform across 4 parallel NEON lanes.
        Transpose4x4AdvSimd(ref tl0, ref tl1, ref tl2, ref tl3);
        Transpose4x4AdvSimd(ref tr0, ref tr1, ref tr2, ref tr3);
        Transpose4x4AdvSimd(ref bl0, ref bl1, ref bl2, ref bl3);
        Transpose4x4AdvSimd(ref br0, ref br1, ref br2, ref br3);

        Fdct1DAdvSimd(ref tl0, ref tl1, ref tl2, ref tl3, ref tr0, ref tr1, ref tr2, ref tr3);
        Fdct1DAdvSimd(ref bl0, ref bl1, ref bl2, ref bl3, ref br0, ref br1, ref br2, ref br3);

        // Transpose quadrants back so columns align vertically with no further shuffle.
        Transpose4x4AdvSimd(ref tl0, ref tl1, ref tl2, ref tl3);
        Transpose4x4AdvSimd(ref tr0, ref tr1, ref tr2, ref tr3);
        Transpose4x4AdvSimd(ref bl0, ref bl1, ref bl2, ref bl3);
        Transpose4x4AdvSimd(ref br0, ref br1, ref br2, ref br3);

        Fdct1DAdvSimd(ref tl0, ref tl1, ref tl2, ref tl3, ref bl0, ref bl1, ref bl2, ref bl3);
        Fdct1DAdvSimd(ref tr0, ref tr1, ref tr2, ref tr3, ref br0, ref br1, ref br2, ref br3);

        var vColLo = Vector128.Create(InvAanScales.AsSpan(0, 4));
        var vColHi = Vector128.Create(InvAanScales.AsSpan(4, 4));

        var s0 = Vector128.Create(InvAanScales[0]);
        var s1 = Vector128.Create(InvAanScales[1]);
        var s2 = Vector128.Create(InvAanScales[2]);
        var s3 = Vector128.Create(InvAanScales[3]);
        var s4 = Vector128.Create(InvAanScales[4]);
        var s5 = Vector128.Create(InvAanScales[5]);
        var s6 = Vector128.Create(InvAanScales[6]);
        var s7 = Vector128.Create(InvAanScales[7]);

        AdvSimd.Multiply(tl0, AdvSimd.Multiply(vColLo, s0)).CopyTo(block.Slice(0, 4));
        AdvSimd.Multiply(tr0, AdvSimd.Multiply(vColHi, s0)).CopyTo(block.Slice(4, 4));
        AdvSimd.Multiply(tl1, AdvSimd.Multiply(vColLo, s1)).CopyTo(block.Slice(8, 4));
        AdvSimd.Multiply(tr1, AdvSimd.Multiply(vColHi, s1)).CopyTo(block.Slice(12, 4));
        AdvSimd.Multiply(tl2, AdvSimd.Multiply(vColLo, s2)).CopyTo(block.Slice(16, 4));
        AdvSimd.Multiply(tr2, AdvSimd.Multiply(vColHi, s2)).CopyTo(block.Slice(20, 4));
        AdvSimd.Multiply(tl3, AdvSimd.Multiply(vColLo, s3)).CopyTo(block.Slice(24, 4));
        AdvSimd.Multiply(tr3, AdvSimd.Multiply(vColHi, s3)).CopyTo(block.Slice(28, 4));
        AdvSimd.Multiply(bl0, AdvSimd.Multiply(vColLo, s4)).CopyTo(block.Slice(32, 4));
        AdvSimd.Multiply(br0, AdvSimd.Multiply(vColHi, s4)).CopyTo(block.Slice(36, 4));
        AdvSimd.Multiply(bl1, AdvSimd.Multiply(vColLo, s5)).CopyTo(block.Slice(40, 4));
        AdvSimd.Multiply(br1, AdvSimd.Multiply(vColHi, s5)).CopyTo(block.Slice(44, 4));
        AdvSimd.Multiply(bl2, AdvSimd.Multiply(vColLo, s6)).CopyTo(block.Slice(48, 4));
        AdvSimd.Multiply(br2, AdvSimd.Multiply(vColHi, s6)).CopyTo(block.Slice(52, 4));
        AdvSimd.Multiply(bl3, AdvSimd.Multiply(vColLo, s7)).CopyTo(block.Slice(56, 4));
        AdvSimd.Multiply(br3, AdvSimd.Multiply(vColHi, s7)).CopyTo(block.Slice(60, 4));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fdct1DAdvSimd(
        ref Vector128<float> d0, ref Vector128<float> d1, ref Vector128<float> d2, ref Vector128<float> d3,
        ref Vector128<float> d4, ref Vector128<float> d5, ref Vector128<float> d6, ref Vector128<float> d7)
    {
        var vC4 = Vector128.Create(0.707106781f);
        var vC6 = Vector128.Create(0.382683433f);
        var vC2MinusC6 = Vector128.Create(0.541196100f);
        var vC2PlusC6 = Vector128.Create(1.306562965f);

        var tmp0 = AdvSimd.Add(d0, d7);
        var tmp7 = AdvSimd.Subtract(d0, d7);
        var tmp1 = AdvSimd.Add(d1, d6);
        var tmp6 = AdvSimd.Subtract(d1, d6);
        var tmp2 = AdvSimd.Add(d2, d5);
        var tmp5 = AdvSimd.Subtract(d2, d5);
        var tmp3 = AdvSimd.Add(d3, d4);
        var tmp4 = AdvSimd.Subtract(d3, d4);

        var tmp10 = AdvSimd.Add(tmp0, tmp3);
        var tmp13 = AdvSimd.Subtract(tmp0, tmp3);
        var tmp11 = AdvSimd.Add(tmp1, tmp2);
        var tmp12 = AdvSimd.Subtract(tmp1, tmp2);

        d0 = AdvSimd.Add(tmp10, tmp11);
        d4 = AdvSimd.Subtract(tmp10, tmp11);

        var z1 = AdvSimd.Multiply(AdvSimd.Add(tmp12, tmp13), vC4);
        d2 = AdvSimd.Add(tmp13, z1);
        d6 = AdvSimd.Subtract(tmp13, z1);

        var o10 = AdvSimd.Add(tmp4, tmp5);
        var o11 = AdvSimd.Add(tmp5, tmp6);
        var o12 = AdvSimd.Add(tmp6, tmp7);

        var z5 = AdvSimd.Multiply(AdvSimd.Subtract(o10, o12), vC6);
        var z2 = AdvSimd.FusedMultiplyAdd(z5, vC2MinusC6, o10);
        var z4 = AdvSimd.FusedMultiplyAdd(z5, vC2PlusC6, o12);
        var z3 = AdvSimd.Multiply(o11, vC4);

        var z11 = AdvSimd.Add(tmp7, z3);
        var z13 = AdvSimd.Subtract(tmp7, z3);

        d5 = AdvSimd.Add(z13, z2);
        d3 = AdvSimd.Subtract(z13, z2);
        d1 = AdvSimd.Add(z11, z4);
        d7 = AdvSimd.Subtract(z11, z4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4x4AdvSimd(
        ref Vector128<float> r0, ref Vector128<float> r1, ref Vector128<float> r2, ref Vector128<float> r3)
    {
        var t0 = AdvSimd.Arm64.TransposeEven(r0, r1);
        var t1 = AdvSimd.Arm64.TransposeOdd(r0, r1);
        var t2 = AdvSimd.Arm64.TransposeEven(r2, r3);
        var t3 = AdvSimd.Arm64.TransposeOdd(r2, r3);

        r0 = AdvSimd.Arm64.ZipLow(t0.AsUInt64(), t2.AsUInt64()).AsSingle();
        r1 = AdvSimd.Arm64.ZipLow(t1.AsUInt64(), t3.AsUInt64()).AsSingle();
        r2 = AdvSimd.Arm64.ZipHigh(t0.AsUInt64(), t2.AsUInt64()).AsSingle();
        r3 = AdvSimd.Arm64.ZipHigh(t1.AsUInt64(), t3.AsUInt64()).AsSingle();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Transform8x8Vector256(Span<float> block)
    {
        var r0 = Vector256.Create(block.Slice(0, 8));
        var r1 = Vector256.Create(block.Slice(8, 8));
        var r2 = Vector256.Create(block.Slice(16, 8));
        var r3 = Vector256.Create(block.Slice(24, 8));
        var r4 = Vector256.Create(block.Slice(32, 8));
        var r5 = Vector256.Create(block.Slice(40, 8));
        var r6 = Vector256.Create(block.Slice(48, 8));
        var r7 = Vector256.Create(block.Slice(56, 8));

        // Transpose rows -> columns so all 8 rows transform in parallel
        Transpose8x8Vector256(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Fdct1DVector256(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);

        // Transpose back -> rows so all 8 columns transform in parallel
        Transpose8x8Vector256(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Fdct1DVector256(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);

        var vColScale = Vector256.Create(InvAanScales);
        (r0 * (vColScale * Vector256.Create(InvAanScales[0]))).CopyTo(block.Slice(0, 8));
        (r1 * (vColScale * Vector256.Create(InvAanScales[1]))).CopyTo(block.Slice(8, 8));
        (r2 * (vColScale * Vector256.Create(InvAanScales[2]))).CopyTo(block.Slice(16, 8));
        (r3 * (vColScale * Vector256.Create(InvAanScales[3]))).CopyTo(block.Slice(24, 8));
        (r4 * (vColScale * Vector256.Create(InvAanScales[4]))).CopyTo(block.Slice(32, 8));
        (r5 * (vColScale * Vector256.Create(InvAanScales[5]))).CopyTo(block.Slice(40, 8));
        (r6 * (vColScale * Vector256.Create(InvAanScales[6]))).CopyTo(block.Slice(48, 8));
        (r7 * (vColScale * Vector256.Create(InvAanScales[7]))).CopyTo(block.Slice(56, 8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fdct1DVector256(
        ref Vector256<float> d0, ref Vector256<float> d1, ref Vector256<float> d2, ref Vector256<float> d3,
        ref Vector256<float> d4, ref Vector256<float> d5, ref Vector256<float> d6, ref Vector256<float> d7)
    {
        var vC4 = Vector256.Create(0.707106781f);
        var vC6 = Vector256.Create(0.382683433f);
        var vC2MinusC6 = Vector256.Create(0.541196100f);
        var vC2PlusC6 = Vector256.Create(1.306562965f);

        var tmp0 = d0 + d7;
        var tmp7 = d0 - d7;
        var tmp1 = d1 + d6;
        var tmp6 = d1 - d6;
        var tmp2 = d2 + d5;
        var tmp5 = d2 - d5;
        var tmp3 = d3 + d4;
        var tmp4 = d3 - d4;

        var tmp10 = tmp0 + tmp3;
        var tmp13 = tmp0 - tmp3;
        var tmp11 = tmp1 + tmp2;
        var tmp12 = tmp1 - tmp2;

        d0 = tmp10 + tmp11;
        d4 = tmp10 - tmp11;

        var z1 = (tmp12 + tmp13) * vC4;
        d2 = tmp13 + z1;
        d6 = tmp13 - z1;

        var o10 = tmp4 + tmp5;
        var o11 = tmp5 + tmp6;
        var o12 = tmp6 + tmp7;

        var z5 = (o10 - o12) * vC6;
        var z2 = vC2MinusC6 * o10 + z5;
        var z4 = vC2PlusC6 * o12 + z5;
        var z3 = o11 * vC4;

        var z11 = tmp7 + z3;
        var z13 = tmp7 - z3;

        d5 = z13 + z2;
        d3 = z13 - z2;
        d1 = z11 + z4;
        d7 = z11 - z4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose8x8Vector256(
        ref Vector256<float> r0, ref Vector256<float> r1, ref Vector256<float> r2, ref Vector256<float> r3,
        ref Vector256<float> r4, ref Vector256<float> r5, ref Vector256<float> r6, ref Vector256<float> r7)
    {
        var t0 = Avx.UnpackLow(r0, r1);
        var t1 = Avx.UnpackHigh(r0, r1);
        var t2 = Avx.UnpackLow(r2, r3);
        var t3 = Avx.UnpackHigh(r2, r3);
        var t4 = Avx.UnpackLow(r4, r5);
        var t5 = Avx.UnpackHigh(r4, r5);
        var t6 = Avx.UnpackLow(r6, r7);
        var t7 = Avx.UnpackHigh(r6, r7);

        var u0 = Avx.Shuffle(t0, t2, 0x44);
        var u1 = Avx.Shuffle(t0, t2, 0xEE);
        var u2 = Avx.Shuffle(t1, t3, 0x44);
        var u3 = Avx.Shuffle(t1, t3, 0xEE);
        var u4 = Avx.Shuffle(t4, t6, 0x44);
        var u5 = Avx.Shuffle(t4, t6, 0xEE);
        var u6 = Avx.Shuffle(t5, t7, 0x44);
        var u7 = Avx.Shuffle(t5, t7, 0xEE);

        r0 = Avx.Permute2x128(u0, u4, 0x20);
        r1 = Avx.Permute2x128(u1, u5, 0x20);
        r2 = Avx.Permute2x128(u2, u6, 0x20);
        r3 = Avx.Permute2x128(u3, u7, 0x20);
        r4 = Avx.Permute2x128(u0, u4, 0x31);
        r5 = Avx.Permute2x128(u1, u5, 0x31);
        r6 = Avx.Permute2x128(u2, u6, 0x31);
        r7 = Avx.Permute2x128(u3, u7, 0x31);
    }

    private static void Transform8x8Scalar(Span<float> block)
    {
        for (int row = 0; row < 8; row++)
        {
            Fdct1DScalar(block.Slice(row * 8, 8));
        }

        Transpose8x8Scalar(block);

        for (int col = 0; col < 8; col++)
        {
            Fdct1DScalar(block.Slice(col * 8, 8));
        }

        Transpose8x8Scalar(block);

        for (int r = 0; r < 8; r++)
        {
            float sr = InvAanScales[r];
            int rowBase = r * 8;
            for (int c = 0; c < 8; c++)
            {
                block[rowBase + c] *= sr * InvAanScales[c];
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fdct1DScalar(Span<float> d)
    {
        float tmp0 = d[0] + d[7];
        float tmp7 = d[0] - d[7];
        float tmp1 = d[1] + d[6];
        float tmp6 = d[1] - d[6];
        float tmp2 = d[2] + d[5];
        float tmp5 = d[2] - d[5];
        float tmp3 = d[3] + d[4];
        float tmp4 = d[3] - d[4];

        float tmp10 = tmp0 + tmp3;
        float tmp13 = tmp0 - tmp3;
        float tmp11 = tmp1 + tmp2;
        float tmp12 = tmp1 - tmp2;

        d[0] = tmp10 + tmp11;
        d[4] = tmp10 - tmp11;

        float z1 = (tmp12 + tmp13) * 0.707106781f;
        d[2] = tmp13 + z1;
        d[6] = tmp13 - z1;

        float o10 = tmp4 + tmp5;
        float o11 = tmp5 + tmp6;
        float o12 = tmp6 + tmp7;

        float z5 = (o10 - o12) * 0.382683433f;
        float z2 = 0.541196100f * o10 + z5;
        float z4 = 1.306562965f * o12 + z5;
        float z3 = o11 * 0.707106781f;

        float z11 = tmp7 + z3;
        float z13 = tmp7 - z3;

        d[5] = z13 + z2;
        d[3] = z13 - z2;
        d[1] = z11 + z4;
        d[7] = z11 - z4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose8x8Scalar(Span<float> block)
    {
        for (int i = 0; i < 8; i++)
        {
            for (int j = i + 1; j < 8; j++)
            {
                int idx1 = i * 8 + j;
                int idx2 = j * 8 + i;
                (block[idx1], block[idx2]) = (block[idx2], block[idx1]);
            }
        }
    }
}
