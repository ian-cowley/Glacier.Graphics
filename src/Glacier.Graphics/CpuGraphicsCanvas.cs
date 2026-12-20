namespace Glacier.Graphics;

using System;
using System.Collections.Generic;
using Glacier.Graphics.Raster;
using Glacier.Graphics.Text;
using Glacier.Graphics.Vector;

/// <summary>
/// Selects the software rasterizer backend used by <see cref="CpuGraphicsCanvas"/>.
/// </summary>
public enum CpuRasterizerMode
{
    /// <summary>Multi-threaded SIMD scanline prefix-sum rasterizer (default).</summary>
    ScanlineSimd = 0,

    /// <summary>16x16 analytical tile-compute CPU rasterizer.</summary>
    TileCompute = 1,

    /// <summary>4x4 Vello-style sparse-strip RLE rasterizer with subgroup prefix-sum compaction.</summary>
    SparseStripRle = 2
}

/// <summary>
/// High-throughput software rasterization canvas implementing IGraphicsCanvas.
/// Backed by LinearFramebuffer, multi-core SIMD rasterizer, and dynamic font atlas.
/// </summary>
public sealed class CpuGraphicsCanvas : IGraphicsCanvas
{
    private readonly LinearFramebuffer _framebuffer;
    private readonly bool _ownsFramebuffer;
    private readonly CpuRasterizer _rasterizer = new();
    private TileComputeRasterizer? _tileRasterizer;
    private SparseStripRasterizer? _sparseStripRasterizer;
    private CpuRasterizerMode _rasterizerMode;
    private readonly GlyphAtlas _atlas = new();

    private readonly Stack<CanvasState> _stateStack = new();
    private CanvasState _currentState;
    private bool _disposed;

    private struct CanvasState
    {
        public Matrix3x2 Transform;
        public RectF Clip;
    }

    public int Width => _framebuffer.Width;
    public int Height => _framebuffer.Height;
    public LinearFramebuffer Framebuffer => _framebuffer;

    /// <summary>
    /// Gets or sets the software rasterizer backend used for <see cref="FillPath"/> and <see cref="DrawPath"/>.
    /// Defaults to <see cref="CpuRasterizerMode.ScanlineSimd"/>.
    /// </summary>
    public CpuRasterizerMode RasterizerMode
    {
        get => _rasterizerMode;
        set => _rasterizerMode = ValidateRasterizerMode(value);
    }

    public CpuGraphicsCanvas(int width, int height)
        : this(width, height, CpuRasterizerMode.ScanlineSimd)
    {
    }

    public CpuGraphicsCanvas(int width, int height, CpuRasterizerMode rasterizerMode)
    {
        _rasterizerMode = ValidateRasterizerMode(rasterizerMode);
        _framebuffer = new LinearFramebuffer(width, height);
        _ownsFramebuffer = true;
        _currentState = new CanvasState
        {
            Transform = Matrix3x2.Identity,
            Clip = RectF.FromLTRB(0, 0, width, height)
        };
    }

    public CpuGraphicsCanvas(LinearFramebuffer framebuffer)
        : this(framebuffer, CpuRasterizerMode.ScanlineSimd)
    {
    }

    public CpuGraphicsCanvas(LinearFramebuffer framebuffer, CpuRasterizerMode rasterizerMode)
    {
        _rasterizerMode = ValidateRasterizerMode(rasterizerMode);
        _framebuffer = framebuffer ?? throw new ArgumentNullException(nameof(framebuffer));
        _ownsFramebuffer = false;
        _currentState = new CanvasState
        {
            Transform = Matrix3x2.Identity,
            Clip = RectF.FromLTRB(0, 0, framebuffer.Width, framebuffer.Height)
        };
    }

    public void Clear(Rgba32 color)
    {
        _framebuffer.Clear(color);
    }

    public void DrawPath(in VectorPath path, in Paint paint)
    {
        if (path == null || path.VerbCount == 0 || paint.Color.A == 0) return;
        if (!(_currentState.Clip.Width > 0f && _currentState.Clip.Height > 0f)) return;

        VectorPath effectivePath = path;
        if (_currentState.Transform != Matrix3x2.Identity)
        {
            effectivePath = new VectorPath(path);
            effectivePath.Transform(_currentState.Transform);
        }

        VectorPath stroked = LineStroker.Stroke(
            effectivePath,
            paint.StrokeWidth,
            paint.Cap,
            paint.Join,
            paint.MiterLimit);

        // Use EvenOdd winding so self-intersecting stroke polygons (e.g. fast-oscillating
        // signal lines) render as thin strokes rather than solid filled regions.
        RasterizePath(stroked, paint.Color, WindingRule.EvenOdd);
    }

    public void FillPath(in VectorPath path, in Paint paint)
    {
        if (path == null || path.VerbCount == 0 || paint.Color.A == 0) return;
        if (!(_currentState.Clip.Width > 0f && _currentState.Clip.Height > 0f)) return;

        VectorPath effectivePath = path;
        if (_currentState.Transform != Matrix3x2.Identity)
        {
            effectivePath = new VectorPath(path);
            effectivePath.Transform(_currentState.Transform);
        }

        RasterizePath(effectivePath, paint.Color, effectivePath.FillRule);
    }

    private void RasterizePath(VectorPath path, Rgba32 color, WindingRule rule)
    {
        switch (_rasterizerMode)
        {
            case CpuRasterizerMode.ScanlineSimd:
                _rasterizer.FillPath(_framebuffer, path, color, rule, (RectF?)_currentState.Clip);
                break;
            case CpuRasterizerMode.TileCompute:
                (_tileRasterizer ??= new TileComputeRasterizer())
                    .Rasterize(_framebuffer, path, color, rule, (RectF?)_currentState.Clip);
                break;
            case CpuRasterizerMode.SparseStripRle:
                (_sparseStripRasterizer ??= new SparseStripRasterizer())
                    .Rasterize(_framebuffer, path, color, rule, 0.25f, (RectF?)_currentState.Clip);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(RasterizerMode), _rasterizerMode, "Unsupported CPU rasterizer mode.");
        }
    }

    private static CpuRasterizerMode ValidateRasterizerMode(CpuRasterizerMode mode)
    {
        if (mode is not (CpuRasterizerMode.ScanlineSimd or CpuRasterizerMode.TileCompute or CpuRasterizerMode.SparseStripRle))
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported CPU rasterizer mode.");
        return mode;
    }

    public void DrawText(ReadOnlySpan<char> text, float x, float y, in Font font, in Paint paint)
    {
        if (text.IsEmpty || paint.Color.A == 0) return;
        if (!(_currentState.Clip.Width > 0f && _currentState.Clip.Height > 0f)) return;

        float curX = x;
        for (int i = 0; i < text.Length; i++)
        {
            int codePoint = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])
                ? char.ConvertToUtf32(text[i++], text[i])
                : text[i];

            int glyphIdx = font.EffectiveTypeface?.GetGlyphIndex(codePoint) ?? 0;
            float fracX = curX - MathF.Floor(curX);

            AtlasGlyph glyph = _atlas.GetOrAdd(font, glyphIdx, fracX);

            if (glyph.Rect.Width > 0 && glyph.Rect.Height > 0)
            {
                int dstX = (int)MathF.Round(curX + glyph.BearingX);
                int dstY = (int)MathF.Round(y + glyph.BearingY);
                int gWidth = (int)glyph.Rect.Width;
                int gHeight = (int)glyph.Rect.Height;
                int srcX = (int)glyph.Rect.X;
                int srcY = (int)glyph.Rect.Y;

                ReadOnlySpan<byte> atlasPixels = _atlas.Pixels;
                int atlasWidth = _atlas.Width;

                for (int gy = 0; gy < gHeight; gy++)
                {
                    int py = dstY + gy;
                    if (py < 0 || py < _currentState.Clip.Top || py >= _currentState.Clip.Bottom || py >= _framebuffer.Height)
                        continue;

                    var row = _framebuffer.GetRowSpan(py);
                    int atlasRow = (srcY + gy) * atlasWidth + srcX;

                    for (int gx = 0; gx < gWidth; gx++)
                    {
                        int px = dstX + gx;
                        if (px < 0 || px < _currentState.Clip.Left || px >= _currentState.Clip.Right || px >= _framebuffer.Width)
                            continue;

                        byte coverage = atlasPixels[atlasRow + gx];
                        if (coverage > 0)
                        {
                            ColorBlend.BlendPixel(ref row[px], paint.Color, coverage / 255.0f);
                        }
                    }
                }
            }

            curX += glyph.Advance;
        }
    }

    /// <summary>
    /// Draws OpenType-shaped text using <see cref="OpenTypeShaper"/> (<c>kern</c>/<c>GPOS</c>/<c>GSUB</c>).
    /// </summary>
    public void DrawShapedText(
        ReadOnlySpan<char> text,
        float x,
        float y,
        in Font font,
        in Paint paint,
        OpenTypeFeatures features = OpenTypeFeatures.Standard)
    {
        if (text.IsEmpty || paint.Color.A == 0) return;
        if (!(_currentState.Clip.Width > 0f && _currentState.Clip.Height > 0f)) return;

        var face = font.EffectiveTypeface;
        if (face == null)
        {
            DrawText(text, x, y, in font, in paint);
            return;
        }

        ShapedRun run = OpenTypeShaper.Shape(face, text, font.Size, features);
        float scale = face.UnitsPerEm > 0 ? font.Size / face.UnitsPerEm : font.Size / 1000f;
        float curX = x;
        float curY = y;

        for (int i = 0; i < run.Glyphs.Count; i++)
        {
            ShapedGlyph sg = run.Glyphs[i];
            float gxPos = curX + sg.OffsetX * scale;
            float gyPos = curY - sg.OffsetY * scale;
            float fracX = gxPos - MathF.Floor(gxPos);

            AtlasGlyph glyph = _atlas.GetOrAdd(font, sg.GlyphId, fracX);
            if (glyph.Rect.Width > 0 && glyph.Rect.Height > 0)
            {
                int dstX = (int)MathF.Round(gxPos + glyph.BearingX);
                int dstY = (int)MathF.Round(gyPos + glyph.BearingY);
                int gWidth = (int)glyph.Rect.Width;
                int gHeight = (int)glyph.Rect.Height;
                int srcX = (int)glyph.Rect.X;
                int srcY = (int)glyph.Rect.Y;

                ReadOnlySpan<byte> atlasPixels = _atlas.Pixels;
                int atlasWidth = _atlas.Width;

                for (int gy = 0; gy < gHeight; gy++)
                {
                    int py = dstY + gy;
                    if (py < 0 || py < _currentState.Clip.Top || py >= _currentState.Clip.Bottom || py >= _framebuffer.Height)
                        continue;

                    var row = _framebuffer.GetRowSpan(py);
                    int atlasRow = (srcY + gy) * atlasWidth + srcX;

                    for (int gx = 0; gx < gWidth; gx++)
                    {
                        int px = dstX + gx;
                        if (px < 0 || px < _currentState.Clip.Left || px >= _currentState.Clip.Right || px >= _framebuffer.Width)
                            continue;

                        byte coverage = atlasPixels[atlasRow + gx];
                        if (coverage > 0)
                        {
                            ColorBlend.BlendPixel(ref row[px], paint.Color, coverage / 255.0f);
                        }
                    }
                }
            }

            curX += sg.AdvanceX * scale;
            curY -= sg.AdvanceY * scale;
        }
    }

    public void DrawImage(in ReadOnlySpan2D<Rgba32> image, float x, float y, float width, float height)
    {
        if (image.Width <= 0 || image.Height <= 0 || width <= 0f || height <= 0f) return;
        if (!(_currentState.Clip.Width > 0f && _currentState.Clip.Height > 0f)) return;

        int dstMinX = Math.Max(0, Math.Max((int)MathF.Floor(x), (int)MathF.Floor(_currentState.Clip.Left)));
        int dstMaxX = Math.Min(_framebuffer.Width, Math.Min((int)MathF.Ceiling(x + width), (int)MathF.Ceiling(_currentState.Clip.Right)));
        int dstMinY = Math.Max(0, Math.Max((int)MathF.Floor(y), (int)MathF.Floor(_currentState.Clip.Top)));
        int dstMaxY = Math.Min(_framebuffer.Height, Math.Min((int)MathF.Ceiling(y + height), (int)MathF.Ceiling(_currentState.Clip.Bottom)));

        float scaleX = image.Width / width;
        float scaleY = image.Height / height;

        for (int py = dstMinY; py < dstMaxY; py++)
        {
            if (py >= _framebuffer.Height) break;
            var row = _framebuffer.GetRowSpan(py);

            int srcY = Math.Clamp((int)((py - y) * scaleY), 0, image.Height - 1);
            var srcRow = image.GetRowSpan(srcY);

            for (int px = dstMinX; px < dstMaxX; px++)
            {
                if (px >= _framebuffer.Width) break;
                int srcX = Math.Clamp((int)((px - x) * scaleX), 0, image.Width - 1);
                Rgba32 srcColor = srcRow[srcX];
                if (srcColor.A == 255)
                {
                    row[px] = srcColor;
                }
                else if (srcColor.A > 0)
                {
                    ColorBlend.BlendPixel(ref row[px], srcColor, 1.0f);
                }
            }
        }
    }

    public void Save()
    {
        _stateStack.Push(_currentState);
    }

    public void Restore()
    {
        if (_stateStack.Count > 0)
        {
            _currentState = _stateStack.Pop();
        }
    }

    public void ClipPath(in VectorPath path)
    {
        if (path == null || path.PointCount == 0) return;
        RectF pathBounds = path.ComputeBounds();
        _currentState.Clip = _currentState.Clip.Intersect(pathBounds);
    }

    public void Flush() { }

    public void Dispose()
    {
        if (!_disposed)
        {
            if (_ownsFramebuffer)
            {
                _framebuffer.Dispose();
            }
            _disposed = true;
        }
    }
}
