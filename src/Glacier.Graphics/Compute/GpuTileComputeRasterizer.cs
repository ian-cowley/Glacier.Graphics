namespace Glacier.Graphics.Compute;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Glacier.Graphics.Raster;
using Glacier.Graphics.Vector;

/// <summary>
/// Hardware or software execution backend for <see cref="GpuTileComputeRasterizer"/>.
/// Implement this interface in external GPU compute packages (e.g. Vulkan, D3D12, HIP, Metal)
/// to execute <see cref="VectorCommandBuffer"/> dispatches without adding dependencies to core <c>Glacier.Graphics</c>.
/// </summary>
public interface IGpuVectorRasterizerBackend
{
    /// <summary>Human-readable backend identifier.</summary>
    string BackendName { get; }

    /// <summary>
    /// True only when backed by real GPU hardware execution; software fallbacks MUST return <c>false</c>.
    /// </summary>
    bool IsHardwareAccelerated { get; }

    /// <summary>
    /// Executes a prepared tile-compute dispatch batch onto <paramref name="framebuffer"/>.
    /// </summary>
    void Execute(
        TileDispatchBatch batch,
        LinearFramebuffer framebuffer);
}

/// <summary>
/// Pure managed CPU implementation of <see cref="IGpuVectorRasterizerBackend"/> executing the
/// 16x16 analytical tile-compute pipeline across all CPU cores via <c>Parallel.For</c>.
/// Honestly reports <see cref="IsHardwareAccelerated"/> as <c>false</c>.
/// </summary>
public sealed class CpuTileComputeBackend : IGpuVectorRasterizerBackend
{
    public static readonly CpuTileComputeBackend Instance = new();

    public string BackendName => "CpuTileCompute";
    public bool IsHardwareAccelerated => false;

    public void Execute(TileDispatchBatch batch, LinearFramebuffer framebuffer)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(framebuffer);

        int width = framebuffer.Width;
        int height = framebuffer.Height;
        int tilesX = batch.Descriptor.TilesX;
        int tilesY = batch.Descriptor.TilesY;
        int totalTiles = tilesX * tilesY;
        if (totalTiles == 0) return;

        var commands = batch.Commands;
        var segments = batch.Segments;

        for (int c = 0; c < commands.Length; c++)
        {
            VectorDrawCommandGpu cmd = commands[c];
            Rgba32 color = UnpackRgba(cmd.ColorRgba);

            if (cmd.OpType == (uint)VectorCommandOp.Clear)
            {
                framebuffer.Clear(color);
                continue;
            }

            if (cmd.SegmentCount == 0 || color.A == 0) continue;

            int segStart = (int)cmd.SegmentOffset;
            int segCount = (int)cmd.SegmentCount;
            WindingRule rule = (WindingRule)cmd.WindingRule;
            RectF clipRect = RectF.FromLTRB(
                MathF.Max(0f, cmd.ClipLeft),
                MathF.Max(0f, cmd.ClipTop),
                MathF.Min(width, cmd.ClipRight),
                MathF.Min(height, cmd.ClipBottom));

            if (!(clipRect.Width > 0f && clipRect.Height > 0f)) continue;

            RasterizeCommandTiles(framebuffer, segments, segStart, segCount, tilesX, tilesY, totalTiles, color, rule, clipRect);
        }
    }

    private static void RasterizeCommandTiles(
        LinearFramebuffer fb,
        PathSegmentGpu[] segments,
        int segStart,
        int segCount,
        int tilesX,
        int tilesY,
        int totalTiles,
        Rgba32 color,
        WindingRule rule,
        RectF clipRect)
    {
        int[] segCounts = new int[totalTiles];
        int[] backdropCounts = new int[totalTiles];
        float maxPixelY = tilesY * VectorCommandBuffer.TileSize;
        int segEnd = segStart + segCount;

        for (int s = segStart; s < segEnd; s++)
        {
            ref readonly PathSegmentGpu seg = ref segments[s];
            if (seg.MaxY <= 0f || seg.MinY >= maxPixelY) continue;

            int minTY = Math.Clamp((int)MathF.Floor(seg.MinY / VectorCommandBuffer.TileSize), 0, tilesY - 1);
            int maxTY = Math.Clamp((int)MathF.Floor(MathF.Max(seg.MinY, MathF.BitDecrement(seg.MaxY)) / VectorCommandBuffer.TileSize), 0, tilesY - 1);
            int rawMinTX = (int)MathF.Floor(seg.MinX / VectorCommandBuffer.TileSize);
            int rawMaxTX = (int)MathF.Floor(seg.MaxX / VectorCommandBuffer.TileSize);

            for (int ty = minTY; ty <= maxTY; ty++)
            {
                int rowOffset = ty * tilesX;
                if (rawMaxTX >= 0 && rawMinTX < tilesX)
                {
                    int minTX = Math.Clamp(rawMinTX, 0, tilesX - 1);
                    int maxTX = Math.Clamp(rawMaxTX, 0, tilesX - 1);
                    for (int tx = minTX; tx <= maxTX; tx++)
                        segCounts[rowOffset + tx]++;
                }

                int backdropStartTX = Math.Max(0, rawMaxTX + 1);
                for (int tx = backdropStartTX; tx < tilesX; tx++)
                    backdropCounts[rowOffset + tx]++;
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

        int[] flatSegIndices = new int[totalSegRefs];
        int[] flatBackdropIndices = new int[totalBackdropRefs];
        int[] segCursors = (int[])segOffsets.Clone();
        int[] backdropCursors = (int[])backdropOffsets.Clone();

        for (int s = segStart; s < segEnd; s++)
        {
            ref readonly PathSegmentGpu seg = ref segments[s];
            if (seg.MaxY <= 0f || seg.MinY >= maxPixelY) continue;

            int minTY = Math.Clamp((int)MathF.Floor(seg.MinY / VectorCommandBuffer.TileSize), 0, tilesY - 1);
            int maxTY = Math.Clamp((int)MathF.Floor(MathF.Max(seg.MinY, MathF.BitDecrement(seg.MaxY)) / VectorCommandBuffer.TileSize), 0, tilesY - 1);
            int rawMinTX = (int)MathF.Floor(seg.MinX / VectorCommandBuffer.TileSize);
            int rawMaxTX = (int)MathF.Floor(seg.MaxX / VectorCommandBuffer.TileSize);

            for (int ty = minTY; ty <= maxTY; ty++)
            {
                int rowOffset = ty * tilesX;
                if (rawMaxTX >= 0 && rawMinTX < tilesX)
                {
                    int minTX = Math.Clamp(rawMinTX, 0, tilesX - 1);
                    int maxTX = Math.Clamp(rawMaxTX, 0, tilesX - 1);
                    for (int tx = minTX; tx <= maxTX; tx++)
                        flatSegIndices[segCursors[rowOffset + tx]++] = s;
                }

                int backdropStartTX = Math.Max(0, rawMaxTX + 1);
                for (int tx = backdropStartTX; tx < tilesX; tx++)
                    flatBackdropIndices[backdropCursors[rowOffset + tx]++] = s;
            }
        }

        int clipMinX = (int)MathF.Floor(clipRect.Left);
        int clipMaxX = (int)MathF.Ceiling(clipRect.Right);
        int clipMinY = (int)MathF.Floor(clipRect.Top);
        int clipMaxY = (int)MathF.Ceiling(clipRect.Bottom);

        Parallel.For(0, totalTiles, i =>
        {
            int tileX = i % tilesX;
            int tileY = i / tilesX;
            int startPixelX = tileX * VectorCommandBuffer.TileSize;
            int startPixelY = tileY * VectorCommandBuffer.TileSize;

            if (startPixelX + VectorCommandBuffer.TileSize <= clipMinX || startPixelX >= clipMaxX ||
                startPixelY + VectorCommandBuffer.TileSize <= clipMinY || startPixelY >= clipMaxY)
            {
                return;
            }

            int tileSegCount = segCounts[i];
            int tileBackdropCount = backdropCounts[i];

            if (tileSegCount == 0 && tileBackdropCount == 0)
                return;

            ReadOnlySpan<int> tileSegs = flatSegIndices.AsSpan(segOffsets[i], tileSegCount);
            ReadOnlySpan<int> tileBackdrops = flatBackdropIndices.AsSpan(backdropOffsets[i], tileBackdropCount);

            if (tileSegCount == 0)
            {
                // Coarse check at tile center Y using left-backdrop ray winding
                float centerY = startPixelY + VectorCommandBuffer.TileSize * 0.5f;
                int winding = 0;
                for (int b = 0; b < tileBackdrops.Length; b++)
                {
                    ref readonly PathSegmentGpu seg = ref segments[tileBackdrops[b]];
                    if (seg.Y0 <= centerY && seg.Y1 > centerY) winding++;
                    else if (seg.Y1 <= centerY && seg.Y0 > centerY) winding--;
                }

                bool inside = rule == WindingRule.EvenOdd ? (winding & 1) != 0 : winding != 0;
                if (!inside) return;

                for (int py = 0; py < VectorCommandBuffer.TileSize; py++)
                {
                    int y = startPixelY + py;
                    if (y < clipMinY || y >= clipMaxY || y >= fb.Height) continue;
                    var row = fb.GetRowSpan(y);
                    for (int px = 0; px < VectorCommandBuffer.TileSize; px++)
                    {
                        int x = startPixelX + px;
                        if (x < clipMinX || x >= clipMaxX || x >= fb.Width) continue;
                        ColorBlend.BlendPixel(ref row[x], color, 1.0f);
                    }
                }
                return;
            }

            Span<float> coverageDeltas = stackalloc float[VectorCommandBuffer.TileSize + 1];
            Span<float> areaDeltas = stackalloc float[VectorCommandBuffer.TileSize + 1];

            for (int py = 0; py < VectorCommandBuffer.TileSize; py++)
            {
                int y = startPixelY + py;
                if (y < clipMinY || y >= clipMaxY || y >= fb.Height) continue;

                coverageDeltas.Clear();
                areaDeltas.Clear();

                float lineTop = y;
                float lineBottom = y + 1.0f;

                for (int b = 0; b < tileBackdrops.Length; b++)
                {
                    ref readonly PathSegmentGpu seg = ref segments[tileBackdrops[b]];
                    if (seg.MaxY <= lineTop || seg.MinY >= lineBottom) continue;

                    float clampedY1 = Math.Clamp(seg.Y0, lineTop, lineBottom);
                    float clampedY2 = Math.Clamp(seg.Y1, lineTop, lineBottom);
                    float signedDy = clampedY2 - clampedY1;
                    if (MathF.Abs(signedDy) < 1e-5f) continue;

                    areaDeltas[0] += signedDy;
                    coverageDeltas[0] += signedDy;
                }

                for (int s = 0; s < tileSegs.Length; s++)
                {
                    ref readonly PathSegmentGpu seg = ref segments[tileSegs[s]];
                    if (seg.MaxY <= lineTop || seg.MinY >= lineBottom) continue;

                    float clampedY1 = Math.Clamp(seg.Y0, lineTop, lineBottom);
                    float clampedY2 = Math.Clamp(seg.Y1, lineTop, lineBottom);
                    if (MathF.Abs(clampedY1 - clampedY2) < 1e-5f) continue;

                    float dy = seg.Y1 - seg.Y0;
                    float t1 = (clampedY1 - seg.Y0) / dy;
                    float t2 = (clampedY2 - seg.Y0) / dy;
                    float clampedX1 = seg.X0 + t1 * (seg.X1 - seg.X0) - startPixelX;
                    float clampedX2 = seg.X0 + t2 * (seg.X1 - seg.X0) - startPixelX;

                    AnalyticalCoverage.AccumulateSegment(
                        coverageDeltas, areaDeltas, VectorCommandBuffer.TileSize,
                        clampedX1, clampedY1 - lineTop, clampedX2, clampedY2 - lineTop);
                }

                var row = fb.GetRowSpan(y);
                float accumCoverage = 0f;

                for (int px = 0; px < VectorCommandBuffer.TileSize; px++)
                {
                    int x = startPixelX + px;
                    if (x >= fb.Width) break;

                    float pixelArea = accumCoverage + areaDeltas[px];
                    accumCoverage += coverageDeltas[px];
                    if (x < clipMinX || x >= clipMaxX) continue;

                    float alpha = rule == WindingRule.EvenOdd
                        ? Math.Clamp(MathF.Abs(pixelArea - 2.0f * MathF.Round(pixelArea * 0.5f)), 0f, 1f)
                        : Math.Clamp(MathF.Abs(pixelArea), 0f, 1f);

                    if (alpha > 0.001f)
                    {
                        ColorBlend.BlendPixel(ref row[x], color, alpha);
                    }
                }
            }
        });
    }

    private static Rgba32 UnpackRgba(uint rgba)
        => new((byte)(rgba & 0xFF), (byte)((rgba >> 8) & 0xFF), (byte)((rgba >> 16) & 0xFF), (byte)((rgba >> 24) & 0xFF));
}

/// <summary>
/// Command-buffer-driven tile-compute 2D vector rasterizer bridging <see cref="VectorCommandBuffer"/>
/// and <see cref="IGpuVectorRasterizerBackend"/> (defaulting to <see cref="CpuTileComputeBackend"/>).
/// </summary>
public sealed class GpuTileComputeRasterizer
{
    public IGpuVectorRasterizerBackend Backend { get; }
    public bool IsHardwareAccelerated => Backend.IsHardwareAccelerated;

    public GpuTileComputeRasterizer()
        : this(CpuTileComputeBackend.Instance)
    {
    }

    public GpuTileComputeRasterizer(IGpuVectorRasterizerBackend backend)
    {
        Backend = backend ?? throw new ArgumentNullException(nameof(backend));
    }

    public void Execute(VectorCommandBuffer commandBuffer, LinearFramebuffer framebuffer)
    {
        ArgumentNullException.ThrowIfNull(commandBuffer);
        ArgumentNullException.ThrowIfNull(framebuffer);

        if (commandBuffer.CommandCount == 0) return;

        TileDispatchBatch batch = commandBuffer.BuildTileDispatch(framebuffer.Width, framebuffer.Height);
        // Propagate backend exceptions directly rather than masking hardware failures.
        Backend.Execute(batch, framebuffer);
    }

    public void Rasterize(
        LinearFramebuffer framebuffer,
        VectorPath path,
        Rgba32 color,
        WindingRule rule = WindingRule.NonZero,
        RectF? clipRect = null)
    {
        ArgumentNullException.ThrowIfNull(framebuffer);
        ArgumentNullException.ThrowIfNull(path);

        var cmd = new VectorCommandBuffer();
        cmd.RecordFillPath(path, color, rule, clipRect);
        Execute(cmd, framebuffer);
    }
}
