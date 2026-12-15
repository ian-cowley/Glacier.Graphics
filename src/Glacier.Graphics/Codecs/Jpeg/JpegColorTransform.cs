namespace Glacier.Graphics.Codecs.Jpeg;

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

/// <summary>
/// Hardware-accelerated SIMD YCbCr to RGB color space conversion.
/// </summary>
public static class JpegColorTransform
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Rgba32 ConvertPixel(float y, float cb, float cr)
    {
        float cbShift = cb - 128.0f;
        float crShift = cr - 128.0f;

        float r = y + 1.402f * crShift;
        float g = y - 0.344136f * cbShift - 0.714136f * crShift;
        float b = y + 1.772f * cbShift;

        byte byteR = (byte)Math.Clamp((int)MathF.Round(r), 0, 255);
        byte byteG = (byte)Math.Clamp((int)MathF.Round(g), 0, 255);
        byte byteB = (byte)Math.Clamp((int)MathF.Round(b), 0, 255);

        return new Rgba32(byteR, byteG, byteB, 255);
    }

    /// <summary>
    /// Vectorized conversion of 64 spatial samples (8x8 block) from Y, Cb, Cr planes to RGBA32.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void ConvertBlock(
        ReadOnlySpan<float> yBlock,
        ReadOnlySpan<float> cbBlock,
        ReadOnlySpan<float> crBlock,
        Span<Rgba32> outputBlock)
    {
        if (yBlock.Length < 64 || cbBlock.Length < 64 || crBlock.Length < 64 || outputBlock.Length < 64)
            throw new ArgumentException("Blocks must contain 64 samples.");

        int i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var v128 = Vector256.Create(128.0f);
            var vR_Cr = Vector256.Create(1.402f);
            var vG_Cb = Vector256.Create(-0.344136f);
            var vG_Cr = Vector256.Create(-0.714136f);
            var vB_Cb = Vector256.Create(1.772f);
            var vZero = Vector256<float>.Zero;
            var v255 = Vector256.Create(255.0f);
            var vAlpha = Vector256.Create(0xFF000000u);

            Span<uint> dstUint = MemoryMarshal.Cast<Rgba32, uint>(outputBlock);
            int step = Vector256<float>.Count; // 8 floats

            for (; i <= 64 - step; i += step)
            {
                var vy = Vector256.Create(yBlock.Slice(i, step));
                var vcb = Vector256.Create(cbBlock.Slice(i, step)) - v128;
                var vcr = Vector256.Create(crBlock.Slice(i, step)) - v128;

                var vr = Vector256.Min(v255, Vector256.Max(vZero, vy + vcr * vR_Cr));
                var vg = Vector256.Min(v255, Vector256.Max(vZero, vy + vcb * vG_Cb + vcr * vG_Cr));
                var vb = Vector256.Min(v255, Vector256.Max(vZero, vy + vcb * vB_Cb));

                var ir = Vector256.ConvertToInt32(vr).AsUInt32();
                var ig = Vector256.ConvertToInt32(vg).AsUInt32();
                var ib = Vector256.ConvertToInt32(vb).AsUInt32();

                var packed = ir | (ig << 8) | (ib << 16) | vAlpha;
                packed.CopyTo(dstUint.Slice(i, step));
            }
        }

        for (; i < 64; i++)
        {
            outputBlock[i] = ConvertPixel(yBlock[i], cbBlock[i], crBlock[i]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RgbToYCbCrPixel(Rgba32 px, out float y, out float cb, out float cr)
    {
        y = 0.299f * px.R + 0.587f * px.G + 0.114f * px.B;
        cb = -0.168736f * px.R - 0.331264f * px.G + 0.5f * px.B + 128.0f;
        cr = 0.5f * px.R - 0.418688f * px.G - 0.081312f * px.B + 128.0f;
    }

    /// <summary>
    /// Vectorized conversion of 64 RGBA32 pixels (8x8 block) into centered [-128, 127] Y, Cb, Cr blocks.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void RgbToYCbCrBlockCentered(
        ReadOnlySpan<Rgba32> rgbaBlock,
        Span<float> yBlock,
        Span<float> cbBlock,
        Span<float> crBlock)
    {
        if (rgbaBlock.Length < 64 || yBlock.Length < 64 || cbBlock.Length < 64 || crBlock.Length < 64)
            throw new ArgumentException("Blocks must contain 64 samples.");

        int i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            ReadOnlySpan<uint> srcUint = MemoryMarshal.Cast<Rgba32, uint>(rgbaBlock);
            var vMaskFF = Vector256.Create(0xFFu);
            var v128 = Vector256.Create(128.0f);
            var vYr = Vector256.Create(0.299f);
            var vYg = Vector256.Create(0.587f);
            var vYb = Vector256.Create(0.114f);
            var vCbr = Vector256.Create(-0.168736f);
            var vCbg = Vector256.Create(-0.331264f);
            var vCbb = Vector256.Create(0.5f);
            var vCrr = Vector256.Create(0.5f);
            var vCrg = Vector256.Create(-0.418688f);
            var vCrb = Vector256.Create(-0.081312f);

            const int step = 8;
            for (; i <= 64 - step; i += step)
            {
                var px = Vector256.Create(srcUint.Slice(i, step));
                var r = Vector256.ConvertToSingle((px & vMaskFF).AsInt32());
                var g = Vector256.ConvertToSingle(((px >>> 8) & vMaskFF).AsInt32());
                var b = Vector256.ConvertToSingle(((px >>> 16) & vMaskFF).AsInt32());

                var y = r * vYr + g * vYg + b * vYb - v128;
                var cb = r * vCbr + g * vCbg + b * vCbb;
                var cr = r * vCrr + g * vCrg + b * vCrb;

                y.CopyTo(yBlock.Slice(i, step));
                cb.CopyTo(cbBlock.Slice(i, step));
                cr.CopyTo(crBlock.Slice(i, step));
            }
        }

        for (; i < 64; i++)
        {
            Rgba32 px = rgbaBlock[i];
            yBlock[i] = 0.299f * px.R + 0.587f * px.G + 0.114f * px.B - 128.0f;
            cbBlock[i] = -0.168736f * px.R - 0.331264f * px.G + 0.5f * px.B;
            crBlock[i] = 0.5f * px.R - 0.418688f * px.G - 0.081312f * px.B;
        }
    }
}
