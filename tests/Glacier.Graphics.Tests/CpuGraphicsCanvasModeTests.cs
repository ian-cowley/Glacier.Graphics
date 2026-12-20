namespace Glacier.Graphics.Tests;

using System;
using System.Reflection;
using Glacier.Graphics;
using Glacier.Graphics.Raster;
using Glacier.Graphics.Vector;
using Xunit;

public sealed class CpuGraphicsCanvasModeTests
{
    private static readonly CpuRasterizerMode[] AllModes =
    [
        CpuRasterizerMode.ScanlineSimd,
        CpuRasterizerMode.TileCompute,
        CpuRasterizerMode.SparseStripRle
    ];

    [Fact]
    public void DefaultConstructors_UseScanlineSimdMode()
    {
        using var c1 = new CpuGraphicsCanvas(32, 32);
        Assert.Equal(CpuRasterizerMode.ScanlineSimd, c1.RasterizerMode);

        using var fb = new LinearFramebuffer(32, 32);
        using var c2 = new CpuGraphicsCanvas(fb);
        Assert.Equal(CpuRasterizerMode.ScanlineSimd, c2.RasterizerMode);
    }

    [Fact]
    public void InvalidRasterizerMode_ThrowsArgumentOutOfRangeException()
    {
        var invalid = (CpuRasterizerMode)99;
        Assert.Throws<ArgumentOutOfRangeException>(() => new CpuGraphicsCanvas(16, 16, invalid));

        using var fb = new LinearFramebuffer(16, 16);
        Assert.Throws<ArgumentOutOfRangeException>(() => new CpuGraphicsCanvas(fb, invalid));

        using var canvas = new CpuGraphicsCanvas(16, 16);
        Assert.Throws<ArgumentOutOfRangeException>(() => canvas.RasterizerMode = invalid);
    }

    [Fact]
    public void AllModes_MatchOnFilledAndClippedPaths()
    {
        var outer = new VectorPath { FillRule = WindingRule.EvenOdd };
        outer.AddRect(8, 8, 64, 64);
        outer.AddRect(24, 24, 32, 32);

        var circle = new VectorPath();
        circle.AddCircle(52, 48, 22);

        var clip = new VectorPath();
        clip.AddRect(14, 14, 52, 50);

        using var baseline = RenderWithMode(CpuRasterizerMode.ScanlineSimd, c =>
        {
            c.Clear(Rgba32.White);
            c.Save();
            c.ClipPath(clip);
            c.FillPath(outer, new Paint(new Rgba32(25, 110, 220, 255)));
            c.FillPath(circle, new Paint(new Rgba32(230, 80, 40, 180)));
            c.Restore();
        });

        foreach (var mode in AllModes)
        {
            if (mode == CpuRasterizerMode.ScanlineSimd) continue;
            using var candidate = RenderWithMode(mode, c =>
            {
                c.Clear(Rgba32.White);
                c.Save();
                c.ClipPath(clip);
                c.FillPath(outer, new Paint(new Rgba32(25, 110, 220, 255)));
                c.FillPath(circle, new Paint(new Rgba32(230, 80, 40, 180)));
                c.Restore();
            });

            AssertFramebuffersMatch(baseline, candidate, maxChannelDiff: 2, maxDifferentPixels: 0, mode);
            Assert.Equal(Rgba32.White, candidate.GetPixel(4, 4));
            Assert.Equal(Rgba32.White, candidate.GetPixel(75, 75));
        }
    }

    [Fact]
    public void AllModes_MatchOnTransformedFilledAndStrokedPaths_WithEvenOddWinding()
    {
        // Rapidly oscillating self-intersecting polyline verifies EvenOdd stroke handling identically across modes.
        var wave = new VectorPath();
        wave.MoveTo(10, 40);
        for (int i = 1; i <= 12; i++)
        {
            float x = 10 + i * 5f;
            float y = (i % 2 == 0) ? 22f : 58f;
            wave.LineTo(x, y);
        }

        var transform = Matrix3x2.Multiply(Matrix3x2.CreateRotation(0.25f), Matrix3x2.CreateTranslation(18f, -4f));

        var rect = new VectorPath();
        rect.AddRect(16, 16, 28, 20);
        rect.Transform(Matrix3x2.Multiply(Matrix3x2.CreateScale(1.1f, 0.9f), Matrix3x2.CreateTranslation(6f, 8f)));

        var clip = new VectorPath();
        clip.AddRect(12, 12, 72, 60);

        var strokePaint = new Paint(new Rgba32(20, 160, 70, 220), Style: PaintStyle.Stroke, StrokeWidth: 4.5f, Join: StrokeJoin.Round, Cap: StrokeCap.Round);
        var fillPaint = new Paint(new Rgba32(90, 40, 190, 200));

        using var baseline = RenderWithMode(CpuRasterizerMode.ScanlineSimd, c =>
        {
            c.Clear(new Rgba32(245, 245, 248, 255));
            SetCanvasTransform(c, transform);
            c.ClipPath(clip);
            c.FillPath(rect, fillPaint);
            c.DrawPath(wave, strokePaint);
        });

        foreach (var mode in AllModes)
        {
            if (mode == CpuRasterizerMode.ScanlineSimd) continue;
            using var candidate = RenderWithMode(mode, c =>
            {
                c.Clear(new Rgba32(245, 245, 248, 255));
                SetCanvasTransform(c, transform);
                c.ClipPath(clip);
                c.FillPath(rect, fillPaint);
                c.DrawPath(wave, strokePaint);
            });

            AssertFramebuffersMatch(baseline, candidate, maxChannelDiff: 3, maxDifferentPixels: 0, mode);
            Assert.Equal(new Rgba32(245, 245, 248, 255), candidate.GetPixel(4, 4));
            Assert.Equal(new Rgba32(245, 245, 248, 255), candidate.GetPixel(90, 78));
        }
    }

    [Fact]
    public void RasterizerMode_CanBeSwitchedMidCanvas()
    {
        using var canvas = new CpuGraphicsCanvas(64, 64, CpuRasterizerMode.TileCompute);
        canvas.Clear(Rgba32.White);

        var r1 = new VectorPath();
        r1.AddRect(8, 8, 20, 20);
        canvas.FillPath(r1, new Paint(Rgba32.Red));

        canvas.RasterizerMode = CpuRasterizerMode.SparseStripRle;
        var r2 = new VectorPath();
        r2.AddRect(34, 34, 20, 20);
        canvas.FillPath(r2, new Paint(Rgba32.Blue));

        Assert.Equal(Rgba32.Red, canvas.Framebuffer.GetPixel(16, 16));
        Assert.Equal(Rgba32.Blue, canvas.Framebuffer.GetPixel(44, 44));
        Assert.Equal(Rgba32.White, canvas.Framebuffer.GetPixel(2, 2));
    }

    private static LinearFramebuffer RenderWithMode(CpuRasterizerMode mode, Action<CpuGraphicsCanvas> draw)
    {
        var fb = new LinearFramebuffer(96, 84);
        using var canvas = new CpuGraphicsCanvas(fb, mode);
        draw(canvas);
        return fb;
    }

    private static void SetCanvasTransform(CpuGraphicsCanvas canvas, Matrix3x2 transform)
    {
        var field = typeof(CpuGraphicsCanvas).GetField("_currentState", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        object boxed = field!.GetValue(canvas)!;
        var txField = boxed.GetType().GetField("Transform", BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(txField);
        txField!.SetValue(boxed, transform);
        field.SetValue(canvas, boxed);
    }

    private static void AssertFramebuffersMatch(
        LinearFramebuffer expected,
        LinearFramebuffer actual,
        int maxChannelDiff,
        int maxDifferentPixels,
        CpuRasterizerMode mode)
    {
        Assert.Equal(expected.Width, actual.Width);
        Assert.Equal(expected.Height, actual.Height);

        int different = 0;
        int worstDiff = 0;
        int worstX = -1, worstY = -1;
        Rgba32 expPx = default, actPx = default;

        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
            {
                Rgba32 e = expected.GetPixel(x, y);
                Rgba32 a = actual.GetPixel(x, y);

                int diff = Math.Max(
                    Math.Max(Math.Abs(e.R - a.R), Math.Abs(e.G - a.G)),
                    Math.Max(Math.Abs(e.B - a.B), Math.Abs(e.A - a.A)));

                if (diff > maxChannelDiff)
                {
                    different++;
                    if (diff > worstDiff)
                    {
                        worstDiff = diff;
                        worstX = x;
                        worstY = y;
                        expPx = e;
                        actPx = a;
                    }
                }
            }
        }

        Assert.True(
            different <= maxDifferentPixels,
            $"Mode {mode} diverged on {different} pixels (max allowed {maxDifferentPixels}). Worst at ({worstX},{worstY}): expected {expPx}, actual {actPx}, diff={worstDiff}.");
    }
}
