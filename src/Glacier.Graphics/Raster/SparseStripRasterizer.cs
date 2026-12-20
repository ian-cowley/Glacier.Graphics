namespace Glacier.Graphics.Raster;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Glacier.Graphics.Compute;
using Glacier.Graphics.Vector;

/// <summary>
/// Vello-style sparse-strip RLE 2D vector rasterizer operating on 4x4 tile bands.
/// Stages:
/// (1) Segment binning into 4-pixel-tall horizontal strips (with exact left-of-viewport backdrop winding)
/// (2) Subgroup prefix-sum CSR offset compaction (<see cref="SubgroupPrefixSum.CompactStripOffsets"/>)
/// (3) Left-to-right sparse strip &amp; solid-interior RLE run encoding (<see cref="SparseStripScene"/>)
/// (4) RLE execution with vectorized solid-span fills and packed 4x8-bit alpha column blending.
/// </summary>
public sealed class SparseStripRasterizer
{
    public const int TileWidth = SparseStripScene.TileWidth;
    public const int StripHeight = SparseStripScene.StripHeight;

    /// <summary>Builds a reusable sparse-strip RLE IR scene from a <see cref="VectorPath"/>.</summary>
    public SparseStripScene BuildScene(
        VectorPath path,
        int width,
        int height,
        WindingRule rule = WindingRule.NonZero,
        float flattenTolerance = 0.25f)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ValidateWindingRule(rule);

        if (path.PointCount < 3)
            return EmptyScene(width, height);

        var contours = path.Flatten(flattenTolerance);
        int maxSegs = 0;
        for (int c = 0; c < contours.Count; c++)
        {
            if (contours[c].Count >= 2) maxSegs = checked(maxSegs + contours[c].Count);
        }
        if (maxSegs == 0)
            return EmptyScene(width, height);

        PathSegmentGpu[] segBuf = ArrayPool<PathSegmentGpu>.Shared.Rent(maxSegs);
        try
        {
            int segCount = 0;
            for (int c = 0; c < contours.Count; c++)
            {
                var contour = contours[c];
                int count = contour.Count;
                if (count < 2) continue;

                for (int i = 0; i < count; i++)
                {
                    PointF p0 = contour[i];
                    PointF p1 = contour[(i + 1) % count];
                    if (!IsFinite(p0.X) || !IsFinite(p0.Y) || !IsFinite(p1.X) || !IsFinite(p1.Y))
                        continue;
                    if (p0 == p1 || MathF.Abs(p1.Y - p0.Y) < 1e-5f)
                        continue;

                    segBuf[segCount++] = new PathSegmentGpu(
                        p0.X, p0.Y, p1.X, p1.Y,
                        MathF.Min(p0.X, p1.X), MathF.Min(p0.Y, p1.Y),
                        MathF.Max(p0.X, p1.X), MathF.Max(p0.Y, p1.Y));
                }
            }

            if (segCount == 0)
                return EmptyScene(width, height);

            return BuildScene(segBuf.AsSpan(0, segCount), width, height, rule);
        }
        finally
        {
            ArrayPool<PathSegmentGpu>.Shared.Return(segBuf);
        }
    }

    /// <summary>Builds a reusable sparse-strip RLE IR scene from pre-flattened path segments.</summary>
    public SparseStripScene BuildScene(
        ReadOnlySpan<PathSegmentGpu> segments,
        int width,
        int height,
        WindingRule rule = WindingRule.NonZero)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ValidateWindingRule(rule);

        int tilesX = (int)(((long)width + TileWidth - 1) / TileWidth);
        int tilesY = (int)(((long)height + StripHeight - 1) / StripHeight);

        if (segments.Length == 0)
            return EmptyScene(width, height);

        float maxPixelX = (float)tilesX * TileWidth;
        float maxPixelY = (float)tilesY * StripHeight;

        uint[] rowCounts = ArrayPool<uint>.Shared.Rent(tilesY);
        uint[] rowOffsets = ArrayPool<uint>.Shared.Rent(tilesY);
        uint[] rowCursors = ArrayPool<uint>.Shared.Rent(tilesY);
        SparseTileSegmentGpu[]? binned = null;

        try
        {
            rowCounts.AsSpan(0, tilesY).Clear();
            int validSegCount = 0;

            // Stage 1a: Count per-strip-row segment entries and left-backdrop seed entries.
            for (int s = 0; s < segments.Length; s++)
            {
                ref readonly PathSegmentGpu seg = ref segments[s];
                if (!IsFiniteSegment(in seg)) continue;
                if (MathF.Abs(seg.Y1 - seg.Y0) < 1e-5f) continue;

                float minY = MathF.Min(seg.Y0, seg.Y1);
                float maxY = MathF.Max(seg.Y0, seg.Y1);
                float minX = MathF.Min(seg.X0, seg.X1);
                if (maxY <= 0f || minY >= height || minX >= width) continue;

                int minTY = ComputeMinTileY(minY, tilesY);
                int maxTY = ComputeMaxTileY(minY, maxY, maxPixelY, tilesY);
                for (int ty = minTY; ty <= maxTY; ty++)
                {
                    rowCounts[ty]++;
                }
                validSegCount++;
            }

            if (validSegCount == 0)
                return EmptyScene(width, height);

            // Stage 2: Subgroup prefix-sum CSR offset compaction across strip rows.
            uint totalBinned = SubgroupPrefixSum.CompactStripOffsets(
                rowCounts.AsSpan(0, tilesY),
                rowOffsets.AsSpan(0, tilesY));

            rowOffsets.AsSpan(0, tilesY).CopyTo(rowCursors.AsSpan(0, tilesY));
            binned = ArrayPool<SparseTileSegmentGpu>.Shared.Rent(checked((int)totalBinned));

            // Stage 1b: Populate compact per-row tile segment records.
            for (int s = 0; s < segments.Length; s++)
            {
                ref readonly PathSegmentGpu seg = ref segments[s];
                if (!IsFiniteSegment(in seg)) continue;
                if (MathF.Abs(seg.Y1 - seg.Y0) < 1e-5f) continue;

                float minY = MathF.Min(seg.Y0, seg.Y1);
                float maxY = MathF.Max(seg.Y0, seg.Y1);
                float minX = MathF.Min(seg.X0, seg.X1);
                float maxX = MathF.Max(seg.X0, seg.X1);
                if (maxY <= 0f || minY >= height || minX >= width) continue;

                int rawMinTX = ComputeTileX(minX, maxPixelX, tilesX);
                int rawMaxTX = ComputeTileX(maxX, maxPixelX, tilesX);
                int clampedMinTX = Math.Clamp(rawMinTX, 0, tilesX - 1);
                int windingDelta = seg.Y1 > seg.Y0 ? 1 : -1;

                int minTY = ComputeMinTileY(minY, tilesY);
                int maxTY = ComputeMaxTileY(minY, maxY, maxPixelY, tilesY);

                // rawMaxTX < 0 marks pure left-of-viewport backdrop segments (TileX = -1).
                int storeTileX = rawMaxTX < 0 ? -1 : clampedMinTX;

                for (int ty = minTY; ty <= maxTY; ty++)
                {
                    uint dstIdx = rowCursors[ty]++;
                    binned[dstIdx] = new SparseTileSegmentGpu(
                        storeTileX,
                        ty,
                        rawMaxTX,
                        windingDelta,
                        seg.X0, seg.Y0, seg.X1, seg.Y1);
                }
            }

            // Stage 3: Build per-row sparse strips and RLE runs (deterministic left-to-right sweep).
            var strips = new List<SparseStripGpu>();
            var runs = new List<SparseRleRunGpu>();
            var alphaColumns = new List<uint>();

            int occupiedTiles = 0;
            long solidPixels = 0;
            long alphaPixels = 0;
            int solidRunCount = 0;
            int alphaRunCount = 0;

            Span<double> rowBackdrop = stackalloc double[StripHeight];
            Span<float> covDeltas = stackalloc float[TileWidth + 1];
            Span<float> areaDeltas = stackalloc float[TileWidth + 1];
            Span<uint> tileCols = stackalloc uint[TileWidth];

            var active = new List<SparseTileSegmentGpu>(32);

            for (int ty = 0; ty < tilesY; ty++)
            {
                int rowCount = (int)rowCounts[ty];
                if (rowCount == 0) continue;

                int stripY = ty * StripHeight;
                int rowsInStrip = Math.Min(StripHeight, height - stripY);
                uint fullRowMask = (1u << rowsInStrip) - 1u;

                ReadOnlySpan<SparseTileSegmentGpu> rowSegs = binned.AsSpan((int)rowOffsets[ty], rowCount);

                // Sort row segments by starting TileX so left-to-right sweep activates each segment once.
                // Work on a pooled scratch copy to preserve immutability.
                SparseTileSegmentGpu[] sortedBuf = ArrayPool<SparseTileSegmentGpu>.Shared.Rent(rowCount);
                try
                {
                    rowSegs.CopyTo(sortedBuf.AsSpan(0, rowCount));
                    Array.Sort(sortedBuf, 0, rowCount, TileXComparer.Instance);

                    rowBackdrop.Clear();
                    active.Clear();

                    int segCursor = 0;

                    // Seed segments lying strictly to the left of tile 0 (MaxTileX < 0).
                    while (segCursor < rowCount && sortedBuf[segCursor].MaxTileX < 0)
                    {
                        AccumulateBackdrop(ref sortedBuf[segCursor], stripY, rowsInStrip, rowBackdrop);
                        segCursor++;
                    }

                    int tx = 0;
                    int stripStartX = -1;
                    uint stripAlphaStart = 0;
                    uint stripWidthPx = 0;
                    bool stripFillGap = false;
                    bool prevGapWasFilled = false;

                    while (tx < tilesX)
                    {
                        // If no active segments cross this tile, fast-forward across the empty gap
                        // directly to the next segment's starting tile (or end of row).
                        if (active.Count == 0)
                        {
                            int nextTx = segCursor < rowCount ? Math.Min(sortedBuf[segCursor].TileX, tilesX) : tilesX;
                            if (nextTx > tx)
                            {
                                int gapStartX = tx * TileWidth;
                                int gapEndX = Math.Min(nextTx * TileWidth, width);

                                bool hasPartial = false;
                                uint gapSolidMask = 0;
                                uint gapUniformCol = 0;
                                if (gapEndX > gapStartX)
                                {
                                    byte a0 = 0, a1 = 0, a2 = 0, a3 = 0;
                                    for (int r = 0; r < rowsInStrip; r++)
                                    {
                                        byte a = (byte)Math.Clamp((int)MathF.Round(EvaluateAlpha((float)rowBackdrop[r], rule) * 255.0f), 0, 255);
                                        if (a == 255) gapSolidMask |= 1u << r;
                                        else if (a > 0) hasPartial = true;

                                        switch (r)
                                        {
                                            case 0: a0 = a; break;
                                            case 1: a1 = a; break;
                                            case 2: a2 = a; break;
                                            case 3: a3 = a; break;
                                        }
                                    }

                                    if (hasPartial)
                                    {
                                        gapUniformCol = SparseStripScene.PackColumn(a0, a1, a2, a3);
                                    }
                                }

                                if (hasPartial)
                                {
                                    uint gapLen = (uint)(gapEndX - gapStartX);
                                    int maxAlphaCols = (int)Math.Min((long)Array.MaxLength, SparseRleRunGpu.OffsetMask);
                                    if ((ulong)alphaColumns.Count + gapLen > (ulong)maxAlphaCols)
                                    {
                                        throw new InvalidOperationException(
                                            $"Sparse-strip RLE alpha buffer would exceed maximum capacity ({maxAlphaCols}) while emitting a partial-alpha gap of width {gapLen}.");
                                    }

                                    uint colOffset = checked((uint)alphaColumns.Count);
                                    int gapLenInt = (int)gapLen;
                                    CollectionsMarshal.SetCount(alphaColumns, alphaColumns.Count + gapLenInt);
                                    CollectionsMarshal.AsSpan(alphaColumns).Slice((int)colOffset, gapLenInt).Fill(gapUniformCol);

                                    if (stripStartX >= 0 && stripStartX + (int)stripWidthPx == gapStartX)
                                    {
                                        stripWidthPx += gapLen;
                                    }
                                    else
                                    {
                                        FlushOpenStrip(strips, ref stripStartX, stripY, stripAlphaStart, ref stripWidthPx, stripFillGap);
                                        stripStartX = gapStartX;
                                        stripAlphaStart = colOffset;
                                        stripWidthPx = gapLen;
                                        stripFillGap = prevGapWasFilled;
                                    }

                                    EmitOrCoalesceAlphaRun(runs, (uint)gapStartX, (uint)stripY, gapLen, colOffset, ref alphaRunCount);
                                    alphaPixels += (long)gapLen * rowsInStrip;
                                    prevGapWasFilled = false;
                                }
                                else
                                {
                                    FlushOpenStrip(strips, ref stripStartX, stripY, stripAlphaStart, ref stripWidthPx, stripFillGap);

                                    if (gapSolidMask != 0)
                                    {
                                        uint gapLen = (uint)(gapEndX - gapStartX);
                                        EmitOrCoalesceSolidRun(runs, (uint)gapStartX, (uint)stripY, gapLen, gapSolidMask, ref solidRunCount);
                                        solidPixels += (long)gapLen * CountBits(gapSolidMask);
                                        prevGapWasFilled = gapSolidMask == fullRowMask;
                                    }
                                    else
                                    {
                                        prevGapWasFilled = false;
                                    }
                                }

                                tx = nextTx;
                                if (tx >= tilesX) break;
                            }
                        }

                        // Activate all segments starting at tile tx.
                        while (segCursor < rowCount && sortedBuf[segCursor].TileX == tx)
                        {
                            active.Add(sortedBuf[segCursor]);
                            segCursor++;
                        }

                        if (active.Count == 0)
                        {
                            tx++;
                            continue;
                        }

                        occupiedTiles++;
                        int tileStartX = tx * TileWidth;
                        int colsInTile = Math.Min(TileWidth, width - tileStartX);

                        // Evaluate exact analytical coverage across the 4x4 tile using left-backdrop winding.
                        bool allZero = true;
                        uint solidMask = fullRowMask;

                        tileCols.Clear();
                        for (int r = 0; r < rowsInStrip; r++)
                        {
                            int y = stripY + r;
                            float lineTop = y;
                            float lineBottom = y + 1.0f;

                            covDeltas.Clear();
                            areaDeltas.Clear();

                            float seed = (float)rowBackdrop[r];
                            areaDeltas[0] += seed;
                            covDeltas[0] += seed;

                            for (int a = 0; a < active.Count; a++)
                            {
                                SparseTileSegmentGpu seg = active[a];
                                float segMinY = MathF.Min(seg.Y0, seg.Y1);
                                float segMaxY = MathF.Max(seg.Y0, seg.Y1);
                                if (segMaxY <= lineTop || segMinY >= lineBottom) continue;

                                float cy1 = Math.Clamp(seg.Y0, lineTop, lineBottom);
                                float cy2 = Math.Clamp(seg.Y1, lineTop, lineBottom);
                                if (MathF.Abs(cy1 - cy2) < 1e-5f) continue;

                                double dy = (double)seg.Y1 - seg.Y0;
                                double t1 = ((double)cy1 - seg.Y0) / dy;
                                double t2 = ((double)cy2 - seg.Y0) / dy;
                                float cx1 = (float)(seg.X0 + t1 * ((double)seg.X1 - seg.X0) - tileStartX);
                                float cx2 = (float)(seg.X0 + t2 * ((double)seg.X1 - seg.X0) - tileStartX);
                                if (!float.IsFinite(cx1) || !float.IsFinite(cx2)) continue;

                                AnalyticalCoverage.AccumulateSegment(
                                    covDeltas, areaDeltas, TileWidth,
                                    cx1, cy1 - lineTop, cx2, cy2 - lineTop);
                            }

                            float accum = 0f;
                            bool rowAllFull = true;
                            for (int c = 0; c < colsInTile; c++)
                            {
                                float pixelArea = accum + areaDeltas[c];
                                accum += covDeltas[c];

                                float alphaF = EvaluateAlpha(pixelArea, rule);
                                byte alphaB = (byte)Math.Clamp((int)MathF.Round(alphaF * 255.0f), 0, 255);
                                if (alphaB != 0) allZero = false;
                                if (alphaB != 255) rowAllFull = false;

                                tileCols[c] |= (uint)alphaB << (r * 8);
                            }

                            if (!rowAllFull)
                            {
                                solidMask &= ~(1u << r);
                            }
                        }

                        if (allZero)
                        {
                            FlushOpenStrip(strips, ref stripStartX, stripY, stripAlphaStart, ref stripWidthPx, stripFillGap);
                            prevGapWasFilled = false;
                        }
                        else if (solidMask == fullRowMask)
                        {
                            FlushOpenStrip(strips, ref stripStartX, stripY, stripAlphaStart, ref stripWidthPx, stripFillGap);
                            EmitOrCoalesceSolidRun(runs, (uint)tileStartX, (uint)stripY, (uint)colsInTile, fullRowMask, ref solidRunCount);
                            solidPixels += (long)colsInTile * rowsInStrip;
                            prevGapWasFilled = true;
                        }
                        else
                        {
                            uint colOffset = checked((uint)alphaColumns.Count);
                            for (int c = 0; c < colsInTile; c++)
                            {
                                alphaColumns.Add(tileCols[c]);
                            }

                            if (stripStartX >= 0 && stripStartX + (int)stripWidthPx == tileStartX)
                            {
                                stripWidthPx += (uint)colsInTile;
                            }
                            else
                            {
                                FlushOpenStrip(strips, ref stripStartX, stripY, stripAlphaStart, ref stripWidthPx, stripFillGap);
                                stripStartX = tileStartX;
                                stripAlphaStart = colOffset;
                                stripWidthPx = (uint)colsInTile;
                                stripFillGap = prevGapWasFilled;
                            }

                            EmitOrCoalesceAlphaRun(runs, (uint)tileStartX, (uint)stripY, (uint)colsInTile, colOffset, ref alphaRunCount);
                            alphaPixels += (long)colsInTile * rowsInStrip;
                            prevGapWasFilled = false;
                        }

                        // Advance rowBackdrop for every active segment whose right edge exits at tx,
                        // and remove it from the active set (ensuring every segment is counted exactly once).
                        for (int a = active.Count - 1; a >= 0; a--)
                        {
                            if (active[a].MaxTileX <= tx)
                            {
                                SparseTileSegmentGpu exiting = active[a];
                                AccumulateBackdrop(ref exiting, stripY, rowsInStrip, rowBackdrop);
                                active.RemoveAt(a);
                            }
                        }

                        tx++;
                    }

                    FlushOpenStrip(strips, ref stripStartX, stripY, stripAlphaStart, ref stripWidthPx, stripFillGap);
                }
                finally
                {
                    ArrayPool<SparseTileSegmentGpu>.Shared.Return(sortedBuf);
                }
            }

            long totalPixels = (long)width * height;
            long skippedPixels = Math.Max(0L, totalPixels - solidPixels - alphaPixels);
            long alphaBytes = (long)alphaColumns.Count * sizeof(uint);
            long denseBytes = checked(totalPixels * sizeof(uint)); // RGBA32 dense framebuffer bytes
            long sparseBytes = Math.Max(1L, alphaBytes + (long)runs.Count * 16L + (long)strips.Count * 16L);
            double ratio = denseBytes / (double)sparseBytes;

            var metrics = new SparseStripMetrics(
                checked((int)totalBinned),
                occupiedTiles,
                strips.Count,
                solidRunCount,
                alphaRunCount,
                solidPixels,
                alphaPixels,
                skippedPixels,
                alphaBytes,
                ratio);

            return new SparseStripScene(
                width,
                height,
                tilesX,
                tilesY,
                strips.ToArray(),
                runs.ToArray(),
                alphaColumns.ToArray(),
                metrics);
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(rowCounts);
            ArrayPool<uint>.Shared.Return(rowOffsets);
            ArrayPool<uint>.Shared.Return(rowCursors);
            if (binned != null) ArrayPool<SparseTileSegmentGpu>.Shared.Return(binned);
        }
    }

    /// <summary>
    /// Executes a compiled <see cref="SparseStripScene"/> onto <paramref name="framebuffer"/>,
    /// using fast span fills for opaque solid interior runs and unpacking 4x8-bit alpha columns for edge strips.
    /// </summary>
    public void ExecuteScene(
        LinearFramebuffer framebuffer,
        SparseStripScene scene,
        Rgba32 color,
        RectF? clipRect = null)
    {
        ArgumentNullException.ThrowIfNull(framebuffer);
        ArgumentNullException.ThrowIfNull(scene);

        if (color.A == 0 || scene.Runs.Length == 0) return;

        int clipMinX = 0;
        int clipMinY = 0;
        int clipMaxX = framebuffer.Width;
        int clipMaxY = framebuffer.Height;

        if (clipRect.HasValue)
        {
            RectF clip = clipRect.Value;
            if (float.IsNaN(clip.Left) || float.IsNaN(clip.Top) || float.IsNaN(clip.Right) || float.IsNaN(clip.Bottom))
                return;

            clipMinX = (int)MathF.Floor(Math.Clamp(clip.Left, 0f, framebuffer.Width));
            clipMinY = (int)MathF.Floor(Math.Clamp(clip.Top, 0f, framebuffer.Height));
            clipMaxX = (int)MathF.Ceiling(Math.Clamp(clip.Right, 0f, framebuffer.Width));
            clipMaxY = (int)MathF.Ceiling(Math.Clamp(clip.Bottom, 0f, framebuffer.Height));
            if (clipMaxX <= clipMinX || clipMaxY <= clipMinY) return;
        }

        SparseRleRunGpu[] runs = scene.Runs;
        uint[] alphaCols = scene.AlphaColumns;
        bool isOpaque = color.A == 255;

        for (int i = 0; i < runs.Length; i++)
        {
            ref readonly SparseRleRunGpu run = ref runs[i];
            if (run.X >= (uint)clipMaxX || run.Y >= (uint)clipMaxY) continue;

            int runX = (int)run.X;
            int runY = (int)run.Y;
            long runEndXL = (long)run.X + run.Length;
            int clampedStartX = Math.Max(runX, clipMinX);
            int clampedEndX = (int)Math.Min(runEndXL, clipMaxX);
            if (clampedEndX <= clampedStartX) continue;

            if (run.Kind == SparseRleOpKind.SolidFill)
            {
                uint rowMask = run.SolidRowMask;
                int spanLen = clampedEndX - clampedStartX;

                for (int r = 0; r < StripHeight; r++)
                {
                    if ((rowMask & (1u << r)) == 0) continue;
                    int y = runY + r;
                    if (y < clipMinY || y >= clipMaxY) continue;

                    Span<Rgba32> dst = framebuffer.GetRowSpan(y).Slice(clampedStartX, spanLen);
                    if (isOpaque)
                    {
                        dst.Fill(color);
                    }
                    else
                    {
                        for (int px = 0; px < dst.Length; px++)
                        {
                            ColorBlend.BlendPixel(ref dst[px], color, 1.0f);
                        }
                    }
                }
            }
            else
            {
                long alphaBase = run.AlphaOffset;
                int startSkip = clampedStartX - runX;
                int spanLen = clampedEndX - clampedStartX;
                if (alphaBase + startSkip + spanLen > alphaCols.Length)
                    throw new InvalidOperationException("Sparse-strip RLE alpha offset exceeds AlphaColumns buffer length.");

                int alphaStart = (int)(alphaBase + startSkip);

                for (int r = 0; r < StripHeight; r++)
                {
                    int y = runY + r;
                    if (y < clipMinY || y >= clipMaxY) continue;

                    int shift = r * 8;
                    Span<Rgba32> row = framebuffer.GetRowSpan(y).Slice(clampedStartX, spanLen);
                    for (int px = 0; px < spanLen; px++)
                    {
                        byte alpha = (byte)((alphaCols[alphaStart + px] >> shift) & 0xFFu);
                        if (alpha == 0) continue;
                        if (alpha == 255 && isOpaque)
                        {
                            row[px] = color;
                        }
                        else
                        {
                            ColorBlend.BlendPixel(ref row[px], color, alpha * (1.0f / 255.0f));
                        }
                    }
                }
            }
        }
    }

    /// <summary>Builds and executes a sparse-strip RLE rasterization pass in one call.</summary>
    public void Rasterize(
        LinearFramebuffer framebuffer,
        VectorPath path,
        Rgba32 color,
        WindingRule rule = WindingRule.NonZero,
        float flattenTolerance = 0.25f,
        RectF? clipRect = null)
    {
        ArgumentNullException.ThrowIfNull(framebuffer);
        ArgumentNullException.ThrowIfNull(path);

        if (color.A == 0 || path.PointCount < 3) return;
        SparseStripScene scene = BuildScene(path, framebuffer.Width, framebuffer.Height, rule, flattenTolerance);
        ExecuteScene(framebuffer, scene, color, clipRect);
    }

    private static SparseStripScene EmptyScene(int width, int height)
    {
        int tilesX = (int)(((long)width + TileWidth - 1) / TileWidth);
        int tilesY = (int)(((long)height + StripHeight - 1) / StripHeight);
        long totalPixels = (long)width * height;
        return new SparseStripScene(
            width,
            height,
            tilesX,
            tilesY,
            [],
            [],
            [],
            new SparseStripMetrics(0, 0, 0, 0, 0, 0, 0, totalPixels, 0, totalPixels * sizeof(uint)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ValidateWindingRule(WindingRule rule)
    {
        if (rule is not (WindingRule.NonZero or WindingRule.EvenOdd))
            throw new ArgumentOutOfRangeException(nameof(rule), rule, "Unsupported winding rule.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AccumulateBackdrop(ref SparseTileSegmentGpu seg, int stripY, int rowsInStrip, Span<double> rowBackdrop)
    {
        float segMinY = MathF.Min(seg.Y0, seg.Y1);
        float segMaxY = MathF.Max(seg.Y0, seg.Y1);

        for (int r = 0; r < rowsInStrip; r++)
        {
            float lineTop = stripY + r;
            float lineBottom = lineTop + 1.0f;
            if (segMaxY <= lineTop || segMinY >= lineBottom) continue;

            float cy1 = Math.Clamp(seg.Y0, lineTop, lineBottom);
            float cy2 = Math.Clamp(seg.Y1, lineTop, lineBottom);
            double signedDy = (double)cy2 - cy1;
            if (Math.Abs(signedDy) >= 1e-5)
            {
                rowBackdrop[r] += signedDy;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float EvaluateAlpha(float pixelArea, WindingRule rule)
    {
        float alpha = rule == WindingRule.EvenOdd
            ? Math.Clamp(MathF.Abs(pixelArea - 2.0f * MathF.Round(pixelArea * 0.5f)), 0f, 1f)
            : Math.Clamp(MathF.Abs(pixelArea), 0f, 1f);
        return alpha > 0.001f ? alpha : 0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CountBits(uint mask) => System.Numerics.BitOperations.PopCount(mask);

    private static void EmitOrCoalesceSolidRun(
        List<SparseRleRunGpu> runs,
        uint x,
        uint y,
        uint length,
        uint rowMask,
        ref int solidRunCount)
    {
        if (runs.Count > 0)
        {
            SparseRleRunGpu prev = runs[^1];
            if (prev.Kind == SparseRleOpKind.SolidFill &&
                prev.Y == y &&
                prev.SolidRowMask == rowMask &&
                (ulong)prev.X + prev.Length == x)
            {
                runs[^1] = SparseRleRunGpu.CreateSolid(prev.X, prev.Y, checked(prev.Length + length), rowMask);
                return;
            }
        }

        runs.Add(SparseRleRunGpu.CreateSolid(x, y, length, rowMask));
        solidRunCount++;
    }

    private static void EmitOrCoalesceAlphaRun(
        List<SparseRleRunGpu> runs,
        uint x,
        uint y,
        uint length,
        uint alphaOffset,
        ref int alphaRunCount)
    {
        if (runs.Count > 0)
        {
            SparseRleRunGpu prev = runs[^1];
            if (prev.Kind == SparseRleOpKind.AlphaStrip &&
                prev.Y == y &&
                (ulong)prev.X + prev.Length == x &&
                (ulong)prev.AlphaOffset + prev.Length == alphaOffset)
            {
                runs[^1] = SparseRleRunGpu.CreateAlphaStrip(prev.X, prev.Y, checked(prev.Length + length), prev.AlphaOffset);
                return;
            }
        }

        runs.Add(SparseRleRunGpu.CreateAlphaStrip(x, y, length, alphaOffset));
        alphaRunCount++;
    }

    private static void FlushOpenStrip(
        List<SparseStripGpu> strips,
        ref int stripStartX,
        int stripY,
        uint stripAlphaStart,
        ref uint stripWidthPx,
        bool fillGap)
    {
        if (stripStartX >= 0 && stripWidthPx > 0)
        {
            uint remaining = stripWidthPx;
            uint curX = (uint)stripStartX;
            uint curAlpha = stripAlphaStart;
            bool first = true;
            while (remaining > 0)
            {
                uint chunk = Math.Min(remaining, SparseStripGpu.WidthMask);
                strips.Add(SparseStripGpu.Create(curX, (uint)stripY, curAlpha, chunk, first && fillGap));
                curX += chunk;
                curAlpha += chunk;
                remaining -= chunk;
                first = false;
            }
        }
        stripStartX = -1;
        stripWidthPx = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFinite(float v) => float.IsFinite(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFiniteSegment(in PathSegmentGpu seg)
        => float.IsFinite(seg.X0) && float.IsFinite(seg.Y0) && float.IsFinite(seg.X1) && float.IsFinite(seg.Y1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeTileX(float x, float maxPixelX, int tilesX)
    {
        if (x < 0f) return -1;
        if (x >= maxPixelX) return tilesX;
        return Math.Clamp((int)MathF.Floor(x / TileWidth), 0, tilesX - 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeMinTileY(float minY, int tilesY)
    {
        if (minY <= 0f) return 0;
        return Math.Clamp((int)MathF.Floor(minY / StripHeight), 0, tilesY - 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeMaxTileY(float minY, float maxY, float maxPixelY, int tilesY)
    {
        float endY = MathF.Max(minY, MathF.BitDecrement(maxY));
        if (endY <= 0f) return 0;
        if (endY >= maxPixelY) return tilesY - 1;
        return Math.Clamp((int)MathF.Floor(endY / StripHeight), 0, tilesY - 1);
    }

    private sealed class TileXComparer : IComparer<SparseTileSegmentGpu>
    {
        public static readonly TileXComparer Instance = new();

        public int Compare(SparseTileSegmentGpu a, SparseTileSegmentGpu b)
        {
            int cmp = a.TileX.CompareTo(b.TileX);
            if (cmp != 0) return cmp;
            return a.MaxTileX.CompareTo(b.MaxTileX);
        }
    }
}

/// <summary>
/// Pure managed CPU implementation of <see cref="IGpuVectorRasterizerBackend"/> backed by
/// <see cref="SparseStripRasterizer"/>. Honestly reports <see cref="IsHardwareAccelerated"/> as <c>false</c>.
/// </summary>
public sealed class SparseStripTileComputeBackend : IGpuVectorRasterizerBackend
{
    public static readonly SparseStripTileComputeBackend Instance = new();

    private readonly SparseStripRasterizer _rasterizer = new();

    public string BackendName => "SparseStripTileCompute";
    public bool IsHardwareAccelerated => false;

    public void Execute(TileDispatchBatch batch, LinearFramebuffer framebuffer)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(framebuffer);

        int width = framebuffer.Width;
        int height = framebuffer.Height;
        var commands = batch.Commands;
        var segments = batch.Segments;

        for (int c = 0; c < commands.Length; c++)
        {
            VectorDrawCommandGpu cmd = commands[c];
            Rgba32 color = new(
                (byte)(cmd.ColorRgba & 0xFF),
                (byte)((cmd.ColorRgba >> 8) & 0xFF),
                (byte)((cmd.ColorRgba >> 16) & 0xFF),
                (byte)((cmd.ColorRgba >> 24) & 0xFF));

            if (cmd.OpType == (uint)VectorCommandOp.Clear)
            {
                framebuffer.Clear(color);
                continue;
            }

            if (cmd.OpType != (uint)VectorCommandOp.FillPath && cmd.OpType != (uint)VectorCommandOp.StrokePath)
                continue;

            if (cmd.SegmentCount == 0 || color.A == 0) continue;

            if ((ulong)cmd.SegmentOffset + cmd.SegmentCount > (ulong)segments.Length)
                throw new InvalidOperationException("Vector draw command segment range exceeds dispatch segment buffer.");

            WindingRule rule = (WindingRule)cmd.WindingRule;
            if (rule is not (WindingRule.NonZero or WindingRule.EvenOdd))
                throw new ArgumentOutOfRangeException(nameof(batch), cmd.WindingRule, "Unsupported winding rule in vector draw command.");

            ReadOnlySpan<PathSegmentGpu> cmdSegs = segments.AsSpan((int)cmd.SegmentOffset, (int)cmd.SegmentCount);
            RectF clipRect = RectF.FromLTRB(cmd.ClipLeft, cmd.ClipTop, cmd.ClipRight, cmd.ClipBottom);

            SparseStripScene scene = _rasterizer.BuildScene(cmdSegs, width, height, rule);
            _rasterizer.ExecuteScene(framebuffer, scene, color, clipRect);
        }
    }
}
