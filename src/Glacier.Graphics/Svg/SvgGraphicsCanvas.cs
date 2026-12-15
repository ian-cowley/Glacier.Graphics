namespace Glacier.Graphics.Svg;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Glacier.Graphics.Codecs.Png;
using Glacier.Graphics.Text;
using Glacier.Graphics.Vector;

/// <summary>
/// Options configuring <see cref="SvgGraphicsCanvas"/> output.
/// </summary>
public readonly record struct SvgExportOptions(
    bool IncludeXmlDeclaration = false,
    bool OutlineText = false,
    bool PrettyPrint = true)
{
    public SvgExportOptions()
        : this(false, false, true)
    {
    }
}

/// <summary>
/// Resolution-independent vector SVG 1.1/2.0 export canvas implementing <see cref="IGraphicsCanvas"/>.
/// Supports paths, clipping definitions, state stacks, embedded PNG images, and shaped or native SVG text.
/// Zero external dependencies.
/// </summary>
public sealed class SvgGraphicsCanvas : IGraphicsCanvas
{
    private readonly float _width;
    private readonly float _height;
    private readonly SvgExportOptions _options;
    private readonly StringBuilder _defs = new();
    private readonly StringBuilder _body = new();
    private readonly Stack<int> _openGroupsPerSave = new();
    private int _currentSaveGroups;
    private int _clipCounter;
    private bool _disposed;

    public int Width => (int)MathF.Round(_width);
    public int Height => (int)MathF.Round(_height);
    public float FloatWidth => _width;
    public float FloatHeight => _height;

    public SvgGraphicsCanvas(int width, int height, SvgExportOptions? options = null)
        : this((float)width, (float)height, options)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
    }

    public SvgGraphicsCanvas(float width, float height, SvgExportOptions? options = null)
    {
        if (width <= 0f || !float.IsFinite(width)) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0f || !float.IsFinite(height)) throw new ArgumentOutOfRangeException(nameof(height));
        _width = width;
        _height = height;
        _options = options ?? new SvgExportOptions();
    }

    public void Clear(Rgba32 color)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (color.A == 0) return;

        AppendIndent();
        _body.Append("<rect x=\"0\" y=\"0\" width=\"");
        _body.Append(Fmt(_width));
        _body.Append("\" height=\"");
        _body.Append(Fmt(_height));
        _body.Append("\" fill=\"");
        AppendHexColor(_body, color);
        _body.Append('"');
        if (color.A < 255)
        {
            _body.Append(" fill-opacity=\"");
            _body.Append(Fmt(color.A / 255.0f));
            _body.Append('"');
        }
        _body.Append(" />");
        AppendNewLine();
    }

    public void DrawPath(in VectorPath path, in Paint paint)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (path == null || path.VerbCount == 0 || paint.Color.A == 0) return;

        if (paint.Style == PaintStyle.StrokeAndFill)
        {
            FillPath(in path, in paint);
        }

        string d = FormatPathData(path);
        if (d.Length == 0) return;

        string cap = paint.Cap switch
        {
            StrokeCap.Round => "round",
            StrokeCap.Square => "square",
            _ => "butt"
        };
        string join = paint.Join switch
        {
            StrokeJoin.Round => "round",
            StrokeJoin.Bevel => "bevel",
            _ => "miter"
        };

        AppendIndent();
        _body.Append("<path d=\"");
        _body.Append(d);
        _body.Append("\" fill=\"none\" stroke=\"");
        AppendHexColor(_body, paint.Color);
        _body.Append("\" stroke-width=\"");
        _body.Append(Fmt(paint.StrokeWidth));
        _body.Append("\" stroke-linecap=\"");
        _body.Append(cap);
        _body.Append("\" stroke-linejoin=\"");
        _body.Append(join);
        _body.Append("\" stroke-miterlimit=\"");
        _body.Append(Fmt(paint.MiterLimit));
        _body.Append('"');
        if (paint.Color.A < 255)
        {
            _body.Append(" stroke-opacity=\"");
            _body.Append(Fmt(paint.Color.A / 255.0f));
            _body.Append('"');
        }
        _body.Append(" />");
        AppendNewLine();
    }

    public void FillPath(in VectorPath path, in Paint paint)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (path == null || path.VerbCount == 0 || paint.Color.A == 0) return;

        string d = FormatPathData(path);
        if (d.Length == 0) return;

        AppendIndent();
        _body.Append("<path d=\"");
        _body.Append(d);
        _body.Append("\" fill=\"");
        AppendHexColor(_body, paint.Color);
        _body.Append('"');
        if (paint.Color.A < 255)
        {
            _body.Append(" fill-opacity=\"");
            _body.Append(Fmt(paint.Color.A / 255.0f));
            _body.Append('"');
        }
        if (path.FillRule == WindingRule.EvenOdd)
        {
            _body.Append(" fill-rule=\"evenodd\"");
        }
        _body.Append(" />");
        AppendNewLine();
    }

    public void DrawText(ReadOnlySpan<char> text, float x, float y, in Font font, in Paint paint)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (text.IsEmpty || paint.Color.A == 0) return;

        if (_options.OutlineText && font.EffectiveTypeface is { } face && face.HasGlyfTable)
        {
            DrawShapedTextOutlines(text, x, y, font, paint, face, OpenTypeFeatures.Standard);
            return;
        }

        AppendIndent();
        _body.Append("<text x=\"");
        _body.Append(Fmt(x));
        _body.Append("\" y=\"");
        _body.Append(Fmt(y));
        _body.Append("\" font-family=\"");
        AppendXmlEscaped(_body, font.FamilyName);
        _body.Append("\" font-size=\"");
        _body.Append(Fmt(font.Size));
        _body.Append('"');
        if (font.Bold) _body.Append(" font-weight=\"bold\"");
        if (font.Italic) _body.Append(" font-style=\"italic\"");
        _body.Append(" fill=\"");
        AppendHexColor(_body, paint.Color);
        _body.Append('"');
        if (paint.Color.A < 255)
        {
            _body.Append(" fill-opacity=\"");
            _body.Append(Fmt(paint.Color.A / 255.0f));
            _body.Append('"');
        }
        _body.Append('>');
        AppendXmlEscaped(_body, text);
        _body.Append("</text>");
        AppendNewLine();
    }

    public void DrawShapedText(
        ReadOnlySpan<char> text,
        float x,
        float y,
        in Font font,
        in Paint paint,
        OpenTypeFeatures features = OpenTypeFeatures.Standard)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (text.IsEmpty || paint.Color.A == 0) return;

        if (font.EffectiveTypeface is { } face && face.HasGlyfTable && _options.OutlineText)
        {
            DrawShapedTextOutlines(text, x, y, font, paint, face, features);
            return;
        }

        DrawText(text, x, y, in font, in paint);
    }

    private void DrawShapedTextOutlines(
        ReadOnlySpan<char> text,
        float x,
        float y,
        in Font font,
        in Paint paint,
        TrueTypeFont face,
        OpenTypeFeatures features)
    {
        ShapedRun run = OpenTypeShaper.Shape(face, text, font.Size, features);
        float scale = face.UnitsPerEm > 0 ? font.Size / face.UnitsPerEm : font.Size / 1000f;
        float curX = x;

        var combined = new VectorPath();
        for (int i = 0; i < run.Glyphs.Count; i++)
        {
            ShapedGlyph g = run.Glyphs[i];
            VectorPath gp = face.GetGlyphPath(g.GlyphId);
            if (gp.VerbCount > 0)
            {
                float gx = curX + g.OffsetX * scale;
                float gy = y - g.OffsetY * scale;
                gp.Transform(new Matrix3x2(scale, 0f, 0f, -scale, gx, gy));
                combined.AddPath(gp);
            }
            curX += g.AdvanceX * scale;
        }

        if (combined.VerbCount > 0)
        {
            FillPath(combined, paint);
        }
    }

    public void DrawImage(in ReadOnlySpan2D<Rgba32> image, float x, float y, float width, float height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (image.Width <= 0 || image.Height <= 0 || width <= 0f || height <= 0f) return;

        byte[] pngBytes = PngEncoder.Encode(in image);
        string base64 = Convert.ToBase64String(pngBytes);

        AppendIndent();
        _body.Append("<image x=\"");
        _body.Append(Fmt(x));
        _body.Append("\" y=\"");
        _body.Append(Fmt(y));
        _body.Append("\" width=\"");
        _body.Append(Fmt(width));
        _body.Append("\" height=\"");
        _body.Append(Fmt(height));
        _body.Append("\" preserveAspectRatio=\"none\" href=\"data:image/png;base64,");
        _body.Append(base64);
        _body.Append("\" />");
        AppendNewLine();
    }

    public void Save()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _openGroupsPerSave.Push(_currentSaveGroups);
        _currentSaveGroups = 1;
        AppendIndent();
        _body.Append("<g>");
        AppendNewLine();
    }

    public void Restore()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_openGroupsPerSave.Count == 0) return;

        while (_currentSaveGroups > 0)
        {
            _currentSaveGroups--;
            AppendIndent();
            _body.Append("</g>");
            AppendNewLine();
        }

        _currentSaveGroups = _openGroupsPerSave.Pop();
    }

    public void ClipPath(in VectorPath path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (path == null || path.VerbCount == 0) return;

        string d = FormatPathData(path);
        if (d.Length == 0) return;

        string clipId = $"clip_{++_clipCounter}";
        _defs.Append("    <clipPath id=\"").Append(clipId).Append("\"><path d=\"").Append(d).Append('"');
        if (path.FillRule == WindingRule.EvenOdd)
            _defs.Append(" clip-rule=\"evenodd\"");
        _defs.Append(" /></clipPath>");
        if (_options.PrettyPrint) _defs.Append('\n');

        AppendIndent();
        _body.Append("<g clip-path=\"url(#").Append(clipId).Append(")\">");
        AppendNewLine();
        _currentSaveGroups++;
    }

    public void Flush() { }

    public string ToSvgString()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var sb = new StringBuilder(_defs.Length + _body.Length + 256);
        if (_options.IncludeXmlDeclaration)
        {
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
            if (_options.PrettyPrint) sb.Append('\n');
        }

        sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"");
        sb.Append(Fmt(_width));
        sb.Append("\" height=\"");
        sb.Append(Fmt(_height));
        sb.Append("\" viewBox=\"0 0 ");
        sb.Append(Fmt(_width));
        sb.Append(' ');
        sb.Append(Fmt(_height));
        sb.Append("\">");
        if (_options.PrettyPrint) sb.Append('\n');

        if (_defs.Length > 0)
        {
            sb.Append("  <defs>");
            if (_options.PrettyPrint) sb.Append('\n');
            sb.Append(_defs);
            sb.Append("  </defs>");
            if (_options.PrettyPrint) sb.Append('\n');
        }

        sb.Append(_body);

        // Close any unclosed ClipPath or Save groups cleanly
        int pendingGroups = _currentSaveGroups;
        foreach (int g in _openGroupsPerSave) pendingGroups += g;
        for (int i = 0; i < pendingGroups; i++)
        {
            sb.Append("  </g>");
            if (_options.PrettyPrint) sb.Append('\n');
        }

        sb.Append("</svg>");
        if (_options.PrettyPrint) sb.Append('\n');
        return sb.ToString();
    }

    public byte[] ToUtf8Bytes() => Encoding.UTF8.GetBytes(ToSvgString());

    public void Save(Stream output)
    {
        ArgumentNullException.ThrowIfNull(output);
        byte[] bytes = ToUtf8Bytes();
        output.Write(bytes, 0, bytes.Length);
    }

    public void Save(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        File.WriteAllBytes(path, ToUtf8Bytes());
    }

    public void Dispose()
    {
        _disposed = true;
    }

    private void AppendIndent()
    {
        if (_options.PrettyPrint)
        {
            _body.Append("  ");
        }
    }

    private void AppendNewLine()
    {
        if (_options.PrettyPrint)
        {
            _body.Append('\n');
        }
    }

    private static string Fmt(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private static void AppendHexColor(StringBuilder sb, Rgba32 c)
    {
        sb.Append('#');
        sb.Append(c.R.ToString("X2", CultureInfo.InvariantCulture));
        sb.Append(c.G.ToString("X2", CultureInfo.InvariantCulture));
        sb.Append(c.B.ToString("X2", CultureInfo.InvariantCulture));
    }

    private static void AppendXmlEscaped(StringBuilder sb, ReadOnlySpan<char> text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\'': sb.Append("&apos;"); break;
                default: sb.Append(c); break;
            }
        }
    }

    private static string FormatPathData(VectorPath path)
    {
        var sb = new StringBuilder(path.VerbCount * 16);
        int ptIdx = 0;
        var verbs = path.Verbs;
        var points = path.Points;

        for (int v = 0; v < verbs.Length; v++)
        {
            if (v > 0) sb.Append(' ');
            switch (verbs[v])
            {
                case PathVerb.MoveTo:
                {
                    PointF p = points[ptIdx++];
                    sb.Append('M').Append(Fmt(p.X)).Append(' ').Append(Fmt(p.Y));
                    break;
                }
                case PathVerb.LineTo:
                {
                    PointF p = points[ptIdx++];
                    sb.Append('L').Append(Fmt(p.X)).Append(' ').Append(Fmt(p.Y));
                    break;
                }
                case PathVerb.QuadTo:
                {
                    PointF p1 = points[ptIdx++];
                    PointF p2 = points[ptIdx++];
                    sb.Append('Q').Append(Fmt(p1.X)).Append(' ').Append(Fmt(p1.Y))
                      .Append(' ').Append(Fmt(p2.X)).Append(' ').Append(Fmt(p2.Y));
                    break;
                }
                case PathVerb.CubicTo:
                {
                    PointF p1 = points[ptIdx++];
                    PointF p2 = points[ptIdx++];
                    PointF p3 = points[ptIdx++];
                    sb.Append('C').Append(Fmt(p1.X)).Append(' ').Append(Fmt(p1.Y))
                      .Append(' ').Append(Fmt(p2.X)).Append(' ').Append(Fmt(p2.Y))
                      .Append(' ').Append(Fmt(p3.X)).Append(' ').Append(Fmt(p3.Y));
                    break;
                }
                case PathVerb.Close:
                    sb.Append('Z');
                    break;
            }
        }

        return sb.ToString();
    }
}
