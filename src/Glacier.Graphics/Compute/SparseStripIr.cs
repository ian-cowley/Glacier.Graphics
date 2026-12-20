namespace Glacier.Graphics.Compute;

using System;
using System.Runtime.InteropServices;

/// <summary>
/// Run operation kinds encoded in <see cref="SparseRleRunGpu"/>.
/// </summary>
public enum SparseRleOpKind : byte
{
    /// <summary>Constant solid interior fill across all lanes selected by the 4-bit row mask.</summary>
    SolidFill = 0,

    /// <summary>Packed 4-row vertical 8-bit alpha coverage strip sampled from <see cref="SparseStripScene.AlphaColumns"/>.</summary>
    AlphaStrip = 1
}

/// <summary>
/// 16-byte GPU-aligned header for a contiguous horizontal sparse strip of 4-pixel-tall coverage columns.
/// Mirrors Vello sparse-strip encoding while storing exact pixel-width and fill-gap metadata.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct SparseStripGpu(
    uint X,
    uint Y,
    uint AlphaOffset,
    uint PackedWidthAndFlags)
{
    public const uint WidthMask = 0x00FF_FFFFu;
    public const uint FillGapFlag = 0x8000_0000u;

    /// <summary>Pixel width of the contiguous alpha strip (number of packed vertical columns).</summary>
    public uint Width => PackedWidthAndFlags & WidthMask;

    /// <summary>True when all active rows in the gap immediately preceding <see cref="X"/> are fully solid.</summary>
    public bool FillGapBefore => (PackedWidthAndFlags & FillGapFlag) != 0;

    /// <summary>Creates a packed strip header with validated 24-bit pixel width.</summary>
    public static SparseStripGpu Create(uint x, uint y, uint alphaOffset, uint width, bool fillGapBefore)
    {
        if (width == 0 || width > WidthMask)
            throw new ArgumentOutOfRangeException(nameof(width), width, $"Strip width must be in [1, {WidthMask}].");

        uint packed = width | (fillGapBefore ? FillGapFlag : 0u);
        return new SparseStripGpu(x, y, alphaOffset, packed);
    }
}

/// <summary>
/// 16-byte GPU-aligned RLE draw command covering either a solid interior span (zero alpha-buffer read)
/// or a contiguous packed 4x8-bit alpha coverage strip.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct SparseRleRunGpu(
    uint X,
    uint Y,
    uint Length,
    uint KindAndPayload)
{
    public const uint AlphaStripFlag = 0x8000_0000u;
    public const uint OffsetMask = 0x7FFF_FFFFu;
    public const uint SolidRowMaskBits = 0x0Fu;

    public SparseRleOpKind Kind => (KindAndPayload & AlphaStripFlag) != 0
        ? SparseRleOpKind.AlphaStrip
        : SparseRleOpKind.SolidFill;

    /// <summary>4-bit vertical row mask (bits 0..3 correspond to scanlines Y+0..Y+3) for <see cref="SparseRleOpKind.SolidFill"/> runs.</summary>
    public uint SolidRowMask => Kind == SparseRleOpKind.SolidFill ? (KindAndPayload & SolidRowMaskBits) : 0u;

    /// <summary>Start index into <see cref="SparseStripScene.AlphaColumns"/> for <see cref="SparseRleOpKind.AlphaStrip"/> runs.</summary>
    public uint AlphaOffset => Kind == SparseRleOpKind.AlphaStrip ? (KindAndPayload & OffsetMask) : 0u;

    public static SparseRleRunGpu CreateSolid(uint x, uint y, uint length, uint rowMask = SolidRowMaskBits)
    {
        if (length == 0)
            throw new ArgumentOutOfRangeException(nameof(length), length, "Run length must be positive.");
        uint maskedRows = rowMask & SolidRowMaskBits;
        if (maskedRows == 0)
            throw new ArgumentOutOfRangeException(nameof(rowMask), rowMask, "Solid row mask must select at least one row.");

        return new SparseRleRunGpu(x, y, length, maskedRows);
    }

    public static SparseRleRunGpu CreateAlphaStrip(uint x, uint y, uint length, uint alphaOffset)
    {
        if (length == 0)
            throw new ArgumentOutOfRangeException(nameof(length), length, "Run length must be positive.");
        if (alphaOffset > OffsetMask)
            throw new ArgumentOutOfRangeException(nameof(alphaOffset), alphaOffset, $"Alpha offset exceeds 31-bit limit ({OffsetMask}).");

        return new SparseRleRunGpu(x, y, length, AlphaStripFlag | alphaOffset);
    }
}

/// <summary>
/// 32-byte GPU-aligned segment binned into a 4x4 sparse tile band.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct SparseTileSegmentGpu(
    int TileX,
    int TileY,
    int MaxTileX,
    int WindingDelta,
    float X0,
    float Y0,
    float X1,
    float Y1);

/// <summary>
/// Bandwidth and compaction metrics recorded for a <see cref="SparseStripScene"/>.
/// </summary>
public readonly record struct SparseStripMetrics(
    int BinnedSegmentCount,
    int OccupiedTileCount,
    int StripCount,
    int SolidRunCount,
    int AlphaRunCount,
    long SolidPixels,
    long AlphaPixels,
    long SkippedPixels,
    long AlphaBytes,
    double DenseToSparseByteRatio);

/// <summary>
/// Immutable Vello-style sparse-strip RLE 2D rasterization intermediate representation.
/// Each entry in <see cref="AlphaColumns"/> packs four vertical 8-bit coverage values
/// (<c>a0 | (a1 &lt;&lt; 8) | (a2 &lt;&lt; 16) | (a3 &lt;&lt; 24)</c>) for rows <c>Y + 0 .. Y + 3</c>.
/// </summary>
public sealed class SparseStripScene
{
    public const int TileWidth = 4;
    public const int StripHeight = 4;

    public int Width { get; }
    public int Height { get; }
    public int TilesX { get; }
    public int TilesY { get; }
    public SparseStripGpu[] Strips { get; }
    public SparseRleRunGpu[] Runs { get; }
    public uint[] AlphaColumns { get; }
    public SparseStripMetrics Metrics { get; }

    public SparseStripScene(
        int width,
        int height,
        int tilesX,
        int tilesY,
        SparseStripGpu[] strips,
        SparseRleRunGpu[] runs,
        uint[] alphaColumns,
        SparseStripMetrics metrics)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tilesX);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tilesY);

        Width = width;
        Height = height;
        TilesX = tilesX;
        TilesY = tilesY;
        Strips = strips ?? throw new ArgumentNullException(nameof(strips));
        Runs = runs ?? throw new ArgumentNullException(nameof(runs));
        AlphaColumns = alphaColumns ?? throw new ArgumentNullException(nameof(alphaColumns));
        Metrics = metrics;
    }

    /// <summary>Packs four 8-bit scanline alpha coverages (rows 0..3) into one 32-bit column word.</summary>
    public static uint PackColumn(byte a0, byte a1, byte a2, byte a3)
        => a0 | ((uint)a1 << 8) | ((uint)a2 << 16) | ((uint)a3 << 24);
}
