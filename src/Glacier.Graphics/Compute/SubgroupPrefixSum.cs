namespace Glacier.Graphics.Compute;

using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

/// <summary>
/// CPU subgroup-aware inclusive and exclusive prefix-sum compute kernels matching GPU
/// <c>VK_KHR_shader_subgroup_arithmetic</c> (<c>OpGroupNonUniformIAdd</c>) and WGSL
/// <c>subgroupInclusiveAdd</c> / <c>subgroupExclusiveAdd</c> semantics.
/// </summary>
public static class SubgroupPrefixSum
{
    public const int DefaultSubgroupSize = 32;

    /// <summary>Validates that <paramref name="subgroupSize"/> is a power of two in [1, 64].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ValidateSubgroupSize(int subgroupSize)
    {
        if (subgroupSize < 1 || subgroupSize > 64 || !BitOperations.IsPow2(subgroupSize))
            throw new ArgumentOutOfRangeException(nameof(subgroupSize), subgroupSize, "Subgroup size must be a power of two in [1, 64].");
    }

    /// <summary>
    /// Computes per-subgroup exclusive prefix sums matching WGSL <c>subgroupExclusiveAdd</c>.
    /// Each contiguous lane chunk of length <paramref name="subgroupSize"/> scans independently from 0.
    /// Uses wrapping 32-bit unsigned arithmetic matching GPU shaders.
    /// </summary>
    public static void SubgroupExclusiveAdd(ReadOnlySpan<uint> input, Span<uint> output, int subgroupSize = DefaultSubgroupSize)
    {
        ValidateSubgroupSize(subgroupSize);
        if (output.Length < input.Length)
            throw new ArgumentException("Output span must be at least as long as input span.", nameof(output));

        int len = input.Length;
        if (len == 0) return;

        uint[]? tempIn = null;
        try
        {
            ReadOnlySpan<uint> src = input;
            Span<uint> dst = output.Slice(0, len);
            if (input.Overlaps(dst))
            {
                tempIn = ArrayPool<uint>.Shared.Rent(len);
                input.CopyTo(tempIn.AsSpan(0, len));
                src = tempIn.AsSpan(0, len);
            }

            // Fast SIMD Hillis-Steele path for subgroup sizes >= 8 on AVX2 hardware.
            if (Avx2.IsSupported && subgroupSize >= 8 && len >= 8)
            {
                int pos = 0;
                int mask = subgroupSize - 1;
                int subGroups = len / subgroupSize;
                for (int sg = 0; sg < subGroups; sg++)
                {
                    uint carry = 0;
                    int sgEnd = pos + subgroupSize;
                    for (int i = pos; i < sgEnd; i += 8)
                    {
                        Vector256<int> v = Vector256.LoadUnsafe(ref Unsafe.As<uint, int>(ref MemoryMarshal.GetReference(src)), (nuint)i);
                        Vector256<int> inc = InclusiveScan8Avx2(v);
                        Vector256<int> exc = Avx2.Subtract(inc, v);
                        Vector256<int> shifted = Avx2.Add(exc, Vector256.Create(unchecked((int)carry)));
                        shifted.StoreUnsafe(ref Unsafe.As<uint, int>(ref MemoryMarshal.GetReference(dst)), (nuint)i);
                        carry = unchecked(carry + (uint)inc.GetElement(7));
                    }
                    pos = sgEnd;
                }

                // Scalar tail for final partial subgroup.
                uint tailSum = 0;
                for (int i = pos; i < len; i++)
                {
                    if ((i & mask) == 0) tailSum = 0;
                    uint v = src[i];
                    dst[i] = tailSum;
                    tailSum = unchecked(tailSum + v);
                }
                return;
            }

            // Fast SIMD Hillis-Steele path for subgroup sizes >= 4 on ARM64 NEON hardware.
            if (AdvSimd.IsSupported && subgroupSize >= 4 && len >= 4)
            {
                int pos = 0;
                int mask = subgroupSize - 1;
                int subGroups = len / subgroupSize;
                ref uint rSrc = ref MemoryMarshal.GetReference(src);
                ref uint rDst = ref MemoryMarshal.GetReference(dst);
                for (int sg = 0; sg < subGroups; sg++)
                {
                    uint carry = 0;
                    int sgEnd = pos + subgroupSize;
                    for (int i = pos; i < sgEnd; i += 4)
                    {
                        Vector128<uint> v = Vector128.LoadUnsafe(ref rSrc, (nuint)i);
                        Vector128<uint> inc = InclusiveScan4AdvSimd(v);
                        Vector128<uint> exc = AdvSimd.Subtract(inc, v);
                        Vector128<uint> shifted = AdvSimd.Add(exc, Vector128.Create(carry));
                        shifted.StoreUnsafe(ref rDst, (nuint)i);
                        carry = unchecked(carry + inc.GetElement(3));
                    }
                    pos = sgEnd;
                }

                uint tailSum = 0;
                for (int i = pos; i < len; i++)
                {
                    if ((i & mask) == 0) tailSum = 0;
                    uint v = src[i];
                    dst[i] = tailSum;
                    tailSum = unchecked(tailSum + v);
                }
                return;
            }

            ScalarSubgroupExclusiveAddCore(src, dst, subgroupSize);
        }
        finally
        {
            if (tempIn != null) ArrayPool<uint>.Shared.Return(tempIn);
        }
    }

    /// <summary>
    /// Computes per-subgroup inclusive prefix sums matching WGSL <c>subgroupInclusiveAdd</c>.
    /// Uses wrapping 32-bit unsigned arithmetic matching GPU shaders.
    /// </summary>
    public static void SubgroupInclusiveAdd(ReadOnlySpan<uint> input, Span<uint> output, int subgroupSize = DefaultSubgroupSize)
    {
        ValidateSubgroupSize(subgroupSize);
        if (output.Length < input.Length)
            throw new ArgumentException("Output span must be at least as long as input span.", nameof(output));

        int len = input.Length;
        if (len == 0) return;

        uint[]? tempIn = null;
        try
        {
            ReadOnlySpan<uint> src = input;
            Span<uint> dst = output.Slice(0, len);
            if (input.Overlaps(dst))
            {
                tempIn = ArrayPool<uint>.Shared.Rent(len);
                input.CopyTo(tempIn.AsSpan(0, len));
                src = tempIn.AsSpan(0, len);
            }

            if (Avx2.IsSupported && subgroupSize >= 8 && len >= 8)
            {
                int pos = 0;
                int mask = subgroupSize - 1;
                int subGroups = len / subgroupSize;
                for (int sg = 0; sg < subGroups; sg++)
                {
                    uint carry = 0;
                    int sgEnd = pos + subgroupSize;
                    for (int i = pos; i < sgEnd; i += 8)
                    {
                        Vector256<int> v = Vector256.LoadUnsafe(ref Unsafe.As<uint, int>(ref MemoryMarshal.GetReference(src)), (nuint)i);
                        Vector256<int> inc = InclusiveScan8Avx2(v);
                        Vector256<int> shifted = Avx2.Add(inc, Vector256.Create(unchecked((int)carry)));
                        shifted.StoreUnsafe(ref Unsafe.As<uint, int>(ref MemoryMarshal.GetReference(dst)), (nuint)i);
                        carry = unchecked(carry + (uint)inc.GetElement(7));
                    }
                    pos = sgEnd;
                }

                uint tailSum = 0;
                for (int i = pos; i < len; i++)
                {
                    if ((i & mask) == 0) tailSum = 0;
                    tailSum = unchecked(tailSum + src[i]);
                    dst[i] = tailSum;
                }
                return;
            }

            if (AdvSimd.IsSupported && subgroupSize >= 4 && len >= 4)
            {
                int pos = 0;
                int mask = subgroupSize - 1;
                int subGroups = len / subgroupSize;
                ref uint rSrc = ref MemoryMarshal.GetReference(src);
                ref uint rDst = ref MemoryMarshal.GetReference(dst);
                for (int sg = 0; sg < subGroups; sg++)
                {
                    uint carry = 0;
                    int sgEnd = pos + subgroupSize;
                    for (int i = pos; i < sgEnd; i += 4)
                    {
                        Vector128<uint> v = Vector128.LoadUnsafe(ref rSrc, (nuint)i);
                        Vector128<uint> inc = InclusiveScan4AdvSimd(v);
                        Vector128<uint> shifted = AdvSimd.Add(inc, Vector128.Create(carry));
                        shifted.StoreUnsafe(ref rDst, (nuint)i);
                        carry = unchecked(carry + inc.GetElement(3));
                    }
                    pos = sgEnd;
                }

                uint tailSum = 0;
                for (int i = pos; i < len; i++)
                {
                    if ((i & mask) == 0) tailSum = 0;
                    tailSum = unchecked(tailSum + src[i]);
                    dst[i] = tailSum;
                }
                return;
            }

            ScalarSubgroupInclusiveAddCore(src, dst, subgroupSize);
        }
        finally
        {
            if (tempIn != null) ArrayPool<uint>.Shared.Return(tempIn);
        }
    }

    /// <summary>Reference scalar per-subgroup exclusive scan (used for parity validation and small tails).</summary>
    public static void ScalarSubgroupExclusiveAdd(ReadOnlySpan<uint> input, Span<uint> output, int subgroupSize = DefaultSubgroupSize)
    {
        ValidateSubgroupSize(subgroupSize);
        if (output.Length < input.Length)
            throw new ArgumentException("Output span must be at least as long as input span.", nameof(output));

        int len = input.Length;
        if (len == 0) return;

        uint[]? tempIn = null;
        try
        {
            ReadOnlySpan<uint> src = input;
            Span<uint> dst = output.Slice(0, len);
            if (input.Overlaps(dst))
            {
                tempIn = ArrayPool<uint>.Shared.Rent(len);
                input.CopyTo(tempIn.AsSpan(0, len));
                src = tempIn.AsSpan(0, len);
            }
            ScalarSubgroupExclusiveAddCore(src, dst, subgroupSize);
        }
        finally
        {
            if (tempIn != null) ArrayPool<uint>.Shared.Return(tempIn);
        }
    }

    /// <summary>Reference scalar per-subgroup inclusive scan (used for parity validation and small tails).</summary>
    public static void ScalarSubgroupInclusiveAdd(ReadOnlySpan<uint> input, Span<uint> output, int subgroupSize = DefaultSubgroupSize)
    {
        ValidateSubgroupSize(subgroupSize);
        if (output.Length < input.Length)
            throw new ArgumentException("Output span must be at least as long as input span.", nameof(output));

        int len = input.Length;
        if (len == 0) return;

        uint[]? tempIn = null;
        try
        {
            ReadOnlySpan<uint> src = input;
            Span<uint> dst = output.Slice(0, len);
            if (input.Overlaps(dst))
            {
                tempIn = ArrayPool<uint>.Shared.Rent(len);
                input.CopyTo(tempIn.AsSpan(0, len));
                src = tempIn.AsSpan(0, len);
            }
            ScalarSubgroupInclusiveAddCore(src, dst, subgroupSize);
        }
        finally
        {
            if (tempIn != null) ArrayPool<uint>.Shared.Return(tempIn);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ScalarSubgroupExclusiveAddCore(ReadOnlySpan<uint> input, Span<uint> output, int subgroupSize)
    {
        int mask = subgroupSize - 1;
        uint running = 0;
        for (int i = 0; i < input.Length; i++)
        {
            if ((i & mask) == 0) running = 0;
            uint v = input[i];
            output[i] = running;
            running = unchecked(running + v);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ScalarSubgroupInclusiveAddCore(ReadOnlySpan<uint> input, Span<uint> output, int subgroupSize)
    {
        int mask = subgroupSize - 1;
        uint running = 0;
        for (int i = 0; i < input.Length; i++)
        {
            if ((i & mask) == 0) running = 0;
            running = unchecked(running + input[i]);
            output[i] = running;
        }
    }

    /// <summary>
    /// Computes a full-array exclusive prefix sum across arbitrary lengths using recursive
    /// subgroup-wide scans (mirrors GPU multi-pass workgroup/subgroup prefix compaction).
    /// Returns the total wrapping sum across all elements.
    /// </summary>
    public static uint HierarchicalExclusiveScan(ReadOnlySpan<uint> input, Span<uint> output, int subgroupSize = DefaultSubgroupSize)
    {
        ValidateSubgroupSize(subgroupSize);
        if (output.Length < input.Length)
            throw new ArgumentException("Output span must be at least as long as input span.", nameof(output));

        int len = input.Length;
        if (len == 0) return 0u;

        // Avoid alias corruption when input and output overlap by handling in-place safely.
        bool overlaps = input.Overlaps(output.Slice(0, len));
        uint[]? tempIn = null;
        try
        {
            ReadOnlySpan<uint> src = input;
            if (overlaps)
            {
                tempIn = ArrayPool<uint>.Shared.Rent(len);
                input.CopyTo(tempIn.AsSpan(0, len));
                src = tempIn.AsSpan(0, len);
            }

            // subgroupSize == 1 cannot shrink numGroups recursively; execute sequentially.
            if (subgroupSize == 1)
            {
                uint seqTotal = 0;
                for (int i = 0; i < len; i++)
                {
                    output[i] = seqTotal;
                    seqTotal = unchecked(seqTotal + src[i]);
                }
                return seqTotal;
            }

            // Pass 1: local exclusive scan per subgroup.
            SubgroupExclusiveAdd(src, output.Slice(0, len), subgroupSize);

            int numGroups = (len + subgroupSize - 1) / subgroupSize;
            if (numGroups == 1)
            {
                return unchecked(output[len - 1] + src[len - 1]);
            }

            uint[] groupSums = ArrayPool<uint>.Shared.Rent(numGroups);
            uint[] groupOffsets = ArrayPool<uint>.Shared.Rent(numGroups);
            try
            {
                for (int g = 0; g < numGroups; g++)
                {
                    int lastIdx = Math.Min((g + 1) * subgroupSize, len) - 1;
                    groupSums[g] = unchecked(output[lastIdx] + src[lastIdx]);
                }

                // Pass 2: recursively scan subgroup totals.
                uint total = HierarchicalExclusiveScan(
                    groupSums.AsSpan(0, numGroups),
                    groupOffsets.AsSpan(0, numGroups),
                    subgroupSize);

                // Pass 3: scatter subgroup base offsets into local scans.
                for (int g = 1; g < numGroups; g++)
                {
                    uint baseOff = groupOffsets[g];
                    int start = g * subgroupSize;
                    int end = Math.Min(start + subgroupSize, len);
                    for (int i = start; i < end; i++)
                    {
                        output[i] = unchecked(output[i] + baseOff);
                    }
                }

                return total;
            }
            finally
            {
                ArrayPool<uint>.Shared.Return(groupSums);
                ArrayPool<uint>.Shared.Return(groupOffsets);
            }
        }
        finally
        {
            if (tempIn != null) ArrayPool<uint>.Shared.Return(tempIn);
        }
    }

    /// <summary>
    /// Computes a full-array inclusive prefix sum via <see cref="HierarchicalExclusiveScan"/>.
    /// Returns the total wrapping sum across all elements.
    /// </summary>
    public static uint HierarchicalInclusiveScan(ReadOnlySpan<uint> input, Span<uint> output, int subgroupSize = DefaultSubgroupSize)
    {
        ValidateSubgroupSize(subgroupSize);
        if (output.Length < input.Length)
            throw new ArgumentException("Output span must be at least as long as input span.", nameof(output));

        int len = input.Length;
        if (len == 0) return 0u;

        uint[]? tempIn = null;
        try
        {
            ReadOnlySpan<uint> src = input;
            if (input.Overlaps(output.Slice(0, len)))
            {
                tempIn = ArrayPool<uint>.Shared.Rent(len);
                input.CopyTo(tempIn.AsSpan(0, len));
                src = tempIn.AsSpan(0, len);
            }

            uint total = HierarchicalExclusiveScan(src, output.Slice(0, len), subgroupSize);
            for (int i = 0; i < len; i++)
            {
                output[i] = unchecked(output[i] + src[i]);
            }
            return total;
        }
        finally
        {
            if (tempIn != null) ArrayPool<uint>.Shared.Return(tempIn);
        }
    }

    /// <summary>
    /// Computes checked exclusive allocation offsets for sparse-strip RLE buffers
    /// (strip headers, RLE runs, or packed alpha column counts) using subgroup prefix sums.
    /// Throws <see cref="OverflowException"/> if the total exceeds <see cref="uint.MaxValue"/>.
    /// </summary>
    public static uint CompactStripOffsets(ReadOnlySpan<uint> counts, Span<uint> exclusiveOffsets, int subgroupSize = DefaultSubgroupSize)
    {
        if (exclusiveOffsets.Length < counts.Length)
            throw new ArgumentException("Offset span must be at least as long as counts span.", nameof(exclusiveOffsets));

        ulong checkedSum = 0;
        for (int i = 0; i < counts.Length; i++)
        {
            checkedSum += counts[i];
            if (checkedSum > uint.MaxValue)
                throw new OverflowException($"Compacted sparse-strip buffer offset exceeds uint.MaxValue ({checkedSum}).");
        }

        return HierarchicalExclusiveScan(counts, exclusiveOffsets, subgroupSize);
    }

    /// <summary>
    /// In-register AVX2 Hillis-Steele inclusive prefix sum across 8 lanes (3 shuffle/add stages).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> InclusiveScan8Avx2(Vector256<int> x)
    {
        // Step +1 within each 128-bit lane
        Vector256<int> s1 = Avx2.ShiftLeftLogical128BitLane(x, 4);
        x = Avx2.Add(x, s1);

        // Step +2 within each 128-bit lane
        Vector256<int> s2 = Avx2.ShiftLeftLogical128BitLane(x, 8);
        x = Avx2.Add(x, s2);

        // Broadcast lane 3 from low 128-bit half into all 4 lanes of high 128-bit half.
        Vector256<int> lowSum = Avx2.Permute2x128(x, x, 0x00);
        Vector256<int> bcast = Avx2.Shuffle(lowSum, 0xFF); // lane 3 replicated
        Vector256<int> zero = Vector256<int>.Zero;
        Vector256<int> addHigh = Avx2.Blend(zero, bcast, 0xF0);
        return Avx2.Add(x, addHigh);
    }

    /// <summary>
    /// In-register ARM64 NEON Hillis-Steele inclusive prefix sum across 4 lanes (2 ext/add stages).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> InclusiveScan4AdvSimd(Vector128<uint> x)
    {
        var zero = Vector128<byte>.Zero;
        var s1 = AdvSimd.ExtractVector128(zero, x.AsByte(), 12).AsUInt32();
        x = AdvSimd.Add(x, s1);

        var s2 = AdvSimd.ExtractVector128(zero, x.AsByte(), 8).AsUInt32();
        return AdvSimd.Add(x, s2);
    }
}

/// <summary>
/// Zero-dependency WGSL and validated SPIR-V 1.3 subgroup prefix-sum compute shaders
/// supporting the Vello-style sparse-strip RLE compaction pipeline.
/// </summary>
public static class SubgroupPrefixSumShaders
{
    /// <summary>
    /// WGSL compute shader implementing a 2-level workgroup-wide exclusive prefix-sum scan
    /// (safe for all subgroup sizes &gt;= 4 at workgroup size 256) and an intra-subgroup inclusive scan.
    /// </summary>
    public const string WgslSource = """
enable subgroups;

@group(0) @binding(0) var<storage, read> input_counts: array<u32>;
@group(0) @binding(1) var<storage, read_write> output_offsets: array<u32>;
@group(0) @binding(2) var<storage, read_write> workgroup_totals: array<u32>;

// Covers subgroup sizes >= 4 for @workgroup_size(256, 1, 1) (256 / 4 = 64 subgroups).
var<workgroup> wg_subgroup_sums: array<u32, 64>;

@compute @workgroup_size(256, 1, 1)
fn subgroup_exclusive_scan(
    @builtin(global_invocation_id) gid: vec3<u32>,
    @builtin(workgroup_id) wid: vec3<u32>,
    @builtin(subgroup_invocation_id) sg_lane: u32,
    @builtin(subgroup_id) sg_id: u32,
    @builtin(subgroup_size) sg_size: u32) {
    let idx = gid.x;
    let in_len = arrayLength(&input_counts);
    var val = 0u;
    if (idx < in_len) {
        val = input_counts[idx];
    }

    // Level 1: intra-subgroup exclusive scan
    let lane_exclusive = subgroupExclusiveAdd(val);
    let lane_inclusive = lane_exclusive + val;

    if (sg_lane == sg_size - 1u && sg_id < 64u) {
        wg_subgroup_sums[sg_id] = lane_inclusive;
    }
    workgroupBarrier();

    // Level 2: subgroup 0 loops across all subgroup totals (handles sg_size < 16 safely)
    let num_subgroups = (256u + sg_size - 1u) / sg_size;
    if (sg_id == 0u) {
        var carry = 0u;
        var base = 0u;
        loop {
            if (base >= num_subgroups) { break; }
            let slot = base + sg_lane;
            var sg_sum = 0u;
            if (slot < num_subgroups && slot < 64u) {
                sg_sum = wg_subgroup_sums[slot];
            }
            let sg_prefix = subgroupExclusiveAdd(sg_sum);
            if (slot < num_subgroups && slot < 64u) {
                wg_subgroup_sums[slot] = carry + sg_prefix;
            }
            let chunk_total = subgroupAdd(sg_sum);
            carry = carry + chunk_total;
            base = base + sg_size;
        }
        if (sg_lane == 0u && wid.x < arrayLength(&workgroup_totals)) {
            workgroup_totals[wid.x] = carry;
        }
    }
    workgroupBarrier();

    if (idx < arrayLength(&output_offsets) && sg_id < 64u) {
        output_offsets[idx] = lane_exclusive + wg_subgroup_sums[sg_id];
    }
}

@compute @workgroup_size(256, 1, 1)
fn subgroup_inclusive_scan(@builtin(global_invocation_id) gid: vec3<u32>) {
    let idx = gid.x;
    let in_len = arrayLength(&input_counts);
    var val = 0u;
    if (idx < in_len) {
        val = input_counts[idx];
    }
    let scanned = subgroupInclusiveAdd(val);
    if (idx < arrayLength(&output_offsets)) {
        output_offsets[idx] = scanned;
    }
}
""";

    // Intra-subgroup Level-1 SPIR-V 1.3 modules (distinct from the 2-level WGSL workgroup kernel).
    private static readonly uint[] ExclusiveScanLocalSpirv = new SpirvModuleBuilder()
        .BuildSubgroupPrefixSumModule("subgroup_exclusive_scan_local", localSizeX: 64, inclusive: false);

    private static readonly uint[] InclusiveScanLocalSpirv = new SpirvModuleBuilder()
        .BuildSubgroupPrefixSumModule("subgroup_inclusive_scan_local", localSizeX: 64, inclusive: true);

    /// <summary>Returns a validated SPIR-V 1.3 intra-subgroup exclusive prefix-sum module (binding 0 -> binding 1).</summary>
    public static ReadOnlySpan<uint> GetExclusiveScanSpirv() => ExclusiveScanLocalSpirv;

    /// <summary>Returns a validated SPIR-V 1.3 intra-subgroup inclusive prefix-sum module (binding 0 -> binding 1).</summary>
    public static ReadOnlySpan<uint> GetInclusiveScanSpirv() => InclusiveScanLocalSpirv;
}
