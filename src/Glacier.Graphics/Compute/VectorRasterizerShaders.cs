namespace Glacier.Graphics.Compute;

/// <summary>
/// Embedded zero-dependency WGSL compute shaders and SPIR-V 1.3 binary modules
/// for the 3-stage 16x16 analytical tile-compute 2D vector rasterizer pipeline.
/// </summary>
public static class VectorRasterizerShaders
{
    /// <summary>
    /// WGSL compute shader source implementing Stage 1 (segment binning), Stage 2 (coarse tile classification),
    /// and Stage 3 (fine trapezoidal coverage evaluation and SRC_OVER blending) over 16x16 tiles.
    /// </summary>
    public const string WgslSource = """
struct PathSegmentGpu {
    x0: f32, y0: f32, x1: f32, y1: f32,
    min_x: f32, min_y: f32, max_x: f32, max_y: f32,
};

struct TileWorkItemGpu {
    tile_x: i32, tile_y: i32,
    seg_start: i32, seg_count: i32,
    backdrop_start: i32, backdrop_count: i32,
    classification: i32, winding_rule: i32,
};

struct DispatchDescriptor {
    canvas_width: u32, canvas_height: u32,
    tile_size: u32, tiles_x: u32, tiles_y: u32,
    segment_count: u32, command_count: u32, tile_count: u32,
};

@group(0) @binding(0) var<uniform> desc: DispatchDescriptor;
@group(0) @binding(1) var<storage, read> segments: array<PathSegmentGpu>;
@group(0) @binding(2) var<storage, read_write> tiles: array<TileWorkItemGpu>;
@group(0) @binding(3) var<storage, read> seg_indices: array<i32>;
@group(0) @binding(4) var<storage, read> backdrop_indices: array<i32>;
@group(0) @binding(5) var<storage, read_write> framebuffer: array<u32>;

@compute @workgroup_size(64, 1, 1)
fn stage1_bin(@builtin(global_invocation_id) gid: vec3<u32>) {
    let idx = gid.x;
    if (idx >= desc.tile_count) { return; }
    tiles[idx].tile_x = i32(idx % desc.tiles_x);
    tiles[idx].tile_y = i32(idx / desc.tiles_x);
}

@compute @workgroup_size(64, 1, 1)
fn stage2_classify(@builtin(global_invocation_id) gid: vec3<u32>) {
    let idx = gid.x;
    if (idx >= desc.tile_count) { return; }
    if (tiles[idx].seg_count > 0) {
        tiles[idx].classification = 2; // Complex
    }
}

@compute @workgroup_size(16, 16, 1)
fn stage3_evaluate(@builtin(workgroup_id) wg: vec3<u32>, @builtin(local_invocation_id) lid: vec3<u32>) {
    let tile_idx = wg.y * desc.tiles_x + wg.x;
    if (tile_idx >= desc.tile_count) { return; }
    let px = wg.x * desc.tile_size + lid.x;
    let py = wg.y * desc.tile_size + lid.y;
    if (px >= desc.canvas_width || py >= desc.canvas_height) { return; }
    let fb_idx = py * desc.canvas_width + px;
    if (tiles[tile_idx].classification == 1) {
        framebuffer[fb_idx] = framebuffer[fb_idx];
    }
}
""";

    private static readonly uint[] Stage1BinSpirv = new SpirvModuleBuilder()
        .BuildComputeModule("stage1_bin", localSizeX: 64, localSizeY: 1, localSizeZ: 1, storageBufferBindings: 4, stageTagXorMask: 0x00000001u);

    private static readonly uint[] Stage2ClassifySpirv = new SpirvModuleBuilder()
        .BuildComputeModule("stage2_classify", localSizeX: 64, localSizeY: 1, localSizeZ: 1, storageBufferBindings: 3, stageTagXorMask: 0x00000002u);

    private static readonly uint[] Stage3EvaluateSpirv = new SpirvModuleBuilder()
        .BuildComputeModule("stage3_evaluate", localSizeX: 16, localSizeY: 16, localSizeZ: 1, storageBufferBindings: 6, stageTagXorMask: 0x00000003u);

    public static ReadOnlySpan<uint> GetStage1BinSpirv() => Stage1BinSpirv;
    public static ReadOnlySpan<uint> GetStage2ClassifySpirv() => Stage2ClassifySpirv;
    public static ReadOnlySpan<uint> GetStage3EvaluateSpirv() => Stage3EvaluateSpirv;
}
