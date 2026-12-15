namespace Glacier.Graphics.Compute;

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Glacier.Graphics.Vector;

/// <summary>
/// Vector command operation codes stored in <see cref="VectorDrawCommandGpu"/>.
/// </summary>
public enum VectorCommandOp : uint
{
    Clear = 0,
    FillPath = 1,
    StrokePath = 2
}

/// <summary>
/// 32-byte aligned GPU storage-buffer representation of a flattened path segment.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct PathSegmentGpu(
    float X0,
    float Y0,
    float X1,
    float Y1,
    float MinX,
    float MinY,
    float MaxX,
    float MaxY);

/// <summary>
/// 48-byte (16-byte aligned) GPU storage-buffer representation of a recorded vector draw command.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct VectorDrawCommandGpu(
    uint OpType,
    uint SegmentOffset,
    uint SegmentCount,
    uint ColorRgba,
    uint WindingRule,
    float ClipLeft,
    float ClipTop,
    float ClipRight,
    float ClipBottom,
    uint Reserved0 = 0,
    uint Reserved1 = 0,
    uint Reserved2 = 0);

/// <summary>
/// 32-byte aligned GPU tile work item linking a 16x16 tile to flat CSR segment/backdrop slices.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct TileWorkItemGpu(
    int TileX,
    int TileY,
    int SegStart,
    int SegCount,
    int BackdropStart,
    int BackdropCount,
    int Classification,
    int WindingRule);

/// <summary>
/// 32-byte aligned uniform/push-constant descriptor for a 16x16 tile-compute rasterization pass.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct TileComputeDispatchDescriptor(
    int CanvasWidth,
    int CanvasHeight,
    int TileSize,
    int TilesX,
    int TilesY,
    int SegmentCount,
    int CommandCount,
    int TileCount);

/// <summary>
/// Flat tile-binned dispatch batch ready for GPU compute upload or CPU tile-compute execution.
/// </summary>
public sealed class TileDispatchBatch
{
    public TileComputeDispatchDescriptor Descriptor { get; }
    public PathSegmentGpu[] Segments { get; }
    public VectorDrawCommandGpu[] Commands { get; }
    public TileWorkItemGpu[] Tiles { get; }
    public int[] SegmentIndices { get; }
    public int[] BackdropIndices { get; }

    public TileDispatchBatch(
        TileComputeDispatchDescriptor descriptor,
        PathSegmentGpu[] segments,
        VectorDrawCommandGpu[] commands,
        TileWorkItemGpu[] tiles,
        int[] segmentIndices,
        int[] backdropIndices)
    {
        Descriptor = descriptor;
        Segments = segments;
        Commands = commands;
        Tiles = tiles;
        SegmentIndices = segmentIndices;
        BackdropIndices = backdropIndices;
    }
}

/// <summary>
/// Zero-dependency command buffer encoding 2D vector clear, fill, and stroke operations
/// into flat GPU-compatible segment and 16x16 tile-CSR buffers.
/// </summary>
public sealed class VectorCommandBuffer
{
    public const int TileSize = 16;

    private readonly List<VectorDrawCommandGpu> _commands = new();
    private readonly List<PathSegmentGpu> _segments = new();
    private readonly List<List<List<PointF>>> _commandContours = new();

    public int CommandCount => _commands.Count;
    public int SegmentCount => _segments.Count;

    public ReadOnlySpan<VectorDrawCommandGpu> Commands => CollectionsMarshal.AsSpan(_commands);
    public ReadOnlySpan<PathSegmentGpu> Segments => CollectionsMarshal.AsSpan(_segments);

    public void Clear()
    {
        _commands.Clear();
        _segments.Clear();
        _commandContours.Clear();
    }

    public void RecordClear(Rgba32 color)
    {
        _commands.Add(new VectorDrawCommandGpu(
            (uint)VectorCommandOp.Clear,
            0,
            0,
            color.ToRgbaUint(),
            (uint)WindingRule.NonZero,
            0f, 0f, float.MaxValue, float.MaxValue));
        _commandContours.Add([]);
    }

    public void RecordFillPath(
        VectorPath path,
        Rgba32 color,
        WindingRule? rule = null,
        RectF? clipRect = null,
        float flattenTolerance = 0.25f)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.PointCount < 3 || color.A == 0) return;

        var contours = path.Flatten(flattenTolerance);
        if (contours.Count == 0) return;

        int segStart = _segments.Count;
        foreach (var contour in contours)
        {
            int count = contour.Count;
            if (count < 2) continue;

            for (int i = 0; i < count; i++)
            {
                PointF p0 = contour[i];
                PointF p1 = contour[(i + 1) % count];
                if (p0 == p1) continue;

                _segments.Add(new PathSegmentGpu(
                    p0.X, p0.Y, p1.X, p1.Y,
                    MathF.Min(p0.X, p1.X), MathF.Min(p0.Y, p1.Y),
                    MathF.Max(p0.X, p1.X), MathF.Max(p0.Y, p1.Y)));
            }
        }

        int segCount = _segments.Count - segStart;
        if (segCount == 0) return;

        RectF clip = clipRect ?? new RectF(0f, 0f, 1_000_000f, 1_000_000f);
        _commands.Add(new VectorDrawCommandGpu(
            (uint)VectorCommandOp.FillPath,
            (uint)segStart,
            (uint)segCount,
            color.ToRgbaUint(),
            (uint)(rule ?? path.FillRule),
            clip.Left, clip.Top, clip.Right, clip.Bottom));
        _commandContours.Add(contours);
    }

    public void RecordStrokePath(
        VectorPath path,
        in Paint paint,
        RectF? clipRect = null,
        float flattenTolerance = 0.25f)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.VerbCount == 0 || paint.Color.A == 0) return;

        VectorPath stroked = LineStroker.Stroke(
            path,
            paint.StrokeWidth,
            paint.Cap,
            paint.Join,
            paint.MiterLimit);

        RecordFillPath(stroked, paint.Color, WindingRule.EvenOdd, clipRect, flattenTolerance);
    }

    internal IReadOnlyList<List<List<PointF>>> CommandContours => _commandContours;

    /// <summary>
    /// Bins all recorded segments into 16x16 tiles using flat CSR arrays for GPU compute dispatch.
    /// </summary>
    public TileDispatchBatch BuildTileDispatch(int canvasWidth, int canvasHeight)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(canvasWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(canvasHeight);

        int tilesX = (canvasWidth + TileSize - 1) / TileSize;
        int tilesY = (canvasHeight + TileSize - 1) / TileSize;
        int totalTiles = tilesX * tilesY;

        int[] segCounts = new int[totalTiles];
        int[] backdropCounts = new int[totalTiles];
        float maxPixelY = tilesY * TileSize;

        for (int s = 0; s < _segments.Count; s++)
        {
            PathSegmentGpu seg = _segments[s];
            if (seg.MaxY <= 0f || seg.MinY >= maxPixelY) continue;

            int minTY = Math.Clamp((int)MathF.Floor(seg.MinY / TileSize), 0, tilesY - 1);
            int maxTY = Math.Clamp((int)MathF.Floor(MathF.Max(seg.MinY, MathF.BitDecrement(seg.MaxY)) / TileSize), 0, tilesY - 1);
            int rawMinTX = (int)MathF.Floor(seg.MinX / TileSize);
            int rawMaxTX = (int)MathF.Floor(seg.MaxX / TileSize);

            for (int ty = minTY; ty <= maxTY; ty++)
            {
                int rowOffset = ty * tilesX;
                if (rawMaxTX >= 0 && rawMinTX < tilesX)
                {
                    int minTX = Math.Clamp(rawMinTX, 0, tilesX - 1);
                    int maxTX = Math.Clamp(rawMaxTX, 0, tilesX - 1);
                    for (int tx = minTX; tx <= maxTX; tx++)
                    {
                        segCounts[rowOffset + tx]++;
                    }
                }

                int backdropStartTX = Math.Max(0, rawMaxTX + 1);
                for (int tx = backdropStartTX; tx < tilesX; tx++)
                {
                    backdropCounts[rowOffset + tx]++;
                }
            }
        }

        int[] segOffsets = new int[totalTiles];
        int[] backdropOffsets = new int[totalTiles];
        int totalSegRefs = 0;
        int totalBackdropRefs = 0;

        for (int i = 0; i < totalTiles; i++)
        {
            segOffsets[i] = totalSegRefs;
            backdropOffsets[i] = totalBackdropRefs;
            totalSegRefs += segCounts[i];
            totalBackdropRefs += backdropCounts[i];
        }

        int[] segIndices = new int[totalSegRefs];
        int[] backdropIndices = new int[totalBackdropRefs];
        int[] segCursors = (int[])segOffsets.Clone();
        int[] backdropCursors = (int[])backdropOffsets.Clone();

        for (int s = 0; s < _segments.Count; s++)
        {
            PathSegmentGpu seg = _segments[s];
            if (seg.MaxY <= 0f || seg.MinY >= maxPixelY) continue;

            int minTY = Math.Clamp((int)MathF.Floor(seg.MinY / TileSize), 0, tilesY - 1);
            int maxTY = Math.Clamp((int)MathF.Floor(MathF.Max(seg.MinY, MathF.BitDecrement(seg.MaxY)) / TileSize), 0, tilesY - 1);
            int rawMinTX = (int)MathF.Floor(seg.MinX / TileSize);
            int rawMaxTX = (int)MathF.Floor(seg.MaxX / TileSize);

            for (int ty = minTY; ty <= maxTY; ty++)
            {
                int rowOffset = ty * tilesX;
                if (rawMaxTX >= 0 && rawMinTX < tilesX)
                {
                    int minTX = Math.Clamp(rawMinTX, 0, tilesX - 1);
                    int maxTX = Math.Clamp(rawMaxTX, 0, tilesX - 1);
                    for (int tx = minTX; tx <= maxTX; tx++)
                    {
                        int tileIdx = rowOffset + tx;
                        segIndices[segCursors[tileIdx]++] = s;
                    }
                }

                int backdropStartTX = Math.Max(0, rawMaxTX + 1);
                for (int tx = backdropStartTX; tx < tilesX; tx++)
                {
                    int tileIdx = rowOffset + tx;
                    backdropIndices[backdropCursors[tileIdx]++] = s;
                }
            }
        }

        var tiles = new TileWorkItemGpu[totalTiles];
        for (int i = 0; i < totalTiles; i++)
        {
            int cls = segCounts[i] > 0 ? 2 : 0; // 2 = Complex, 0 = Empty (refined per command during stage 2)
            tiles[i] = new TileWorkItemGpu(
                i % tilesX,
                i / tilesX,
                segOffsets[i],
                segCounts[i],
                backdropOffsets[i],
                backdropCounts[i],
                cls,
                (int)WindingRule.NonZero);
        }

        var desc = new TileComputeDispatchDescriptor(
            canvasWidth,
            canvasHeight,
            TileSize,
            tilesX,
            tilesY,
            _segments.Count,
            _commands.Count,
            totalTiles);

        return new TileDispatchBatch(
            desc,
            _segments.ToArray(),
            _commands.ToArray(),
            tiles,
            segIndices,
            backdropIndices);
    }
}
