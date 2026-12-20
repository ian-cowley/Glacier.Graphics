namespace Glacier.Graphics.Compute;

using System;
using System.Collections.Generic;
using System.Text;

/// <summary>
/// Zero-dependency SPIR-V 1.3 binary compute-module assembler emitting valid
/// <c>GLCompute</c> storage-buffer shader binaries ready for Vulkan / SPIR-V compute pipelines.
/// </summary>
public sealed class SpirvModuleBuilder
{
    private const uint SpirvMagic = 0x07230203u;
    private const uint SpirvVersion13 = 0x00010300u;
    private const uint GlacierGeneratorMagic = 0x474C4352u; // "GLCR"

    private const uint OpCapability = 17;
    private const uint OpMemoryModel = 14;
    private const uint OpEntryPoint = 15;
    private const uint OpExecutionMode = 16;
    private const uint OpName = 5;
    private const uint OpTypeVoid = 19;
    private const uint OpTypeBool = 20;
    private const uint OpTypeInt = 21;
    private const uint OpTypeVector = 23;
    private const uint OpTypeRuntimeArray = 29;
    private const uint OpTypeStruct = 30;
    private const uint OpTypePointer = 32;
    private const uint OpTypeFunction = 33;
    private const uint OpConstant = 43;
    private const uint OpFunction = 54;
    private const uint OpFunctionEnd = 56;
    private const uint OpVariable = 59;
    private const uint OpLoad = 61;
    private const uint OpStore = 62;
    private const uint OpAccessChain = 65;
    private const uint OpArrayLength = 68;
    private const uint OpDecorate = 71;
    private const uint OpMemberDecorate = 72;
    private const uint OpCompositeExtract = 81;
    private const uint OpBitwiseXor = 198;
    private const uint OpULessThan = 176;
    private const uint OpSelectionMerge = 247;
    private const uint OpLabel = 248;
    private const uint OpBranch = 249;
    private const uint OpBranchConditional = 250;
    private const uint OpReturn = 253;
    private const uint OpGroupNonUniformIAdd = 349;

    private const uint CapabilityShader = 1u;
    private const uint CapabilityGroupNonUniform = 61u;
    private const uint CapabilityGroupNonUniformArithmetic = 63u;
    private const uint ScopeSubgroup = 3u;
    private const uint GroupOperationInclusiveScan = 1u;
    private const uint GroupOperationExclusiveScan = 2u;

    private readonly List<uint> _capabilities = new();
    private readonly List<uint> _memoryModels = new();
    private readonly List<uint> _entryPoints = new();
    private readonly List<uint> _executionModes = new();
    private readonly List<uint> _names = new();
    private readonly List<uint> _annotations = new();
    private readonly List<uint> _typesConstsGlobals = new();
    private readonly List<uint> _functions = new();

    private uint _nextId = 1;

    public uint AllocateId() => _nextId++;

    public uint[] BuildComputeModule(
        string entryPointName,
        uint localSizeX,
        uint localSizeY,
        uint localSizeZ,
        int storageBufferBindings,
        uint stageTagXorMask)
    {
        ArgumentException.ThrowIfNullOrEmpty(entryPointName);
        if (storageBufferBindings < 1)
            throw new ArgumentOutOfRangeException(nameof(storageBufferBindings));

        uint voidType = AllocateId();
        uint boolType = AllocateId();
        uint uintType = AllocateId();
        uint uvec3Type = AllocateId();
        uint fnVoidType = AllocateId();
        uint ptrInputUvec3 = AllocateId();
        uint runtimeUintArray = AllocateId();
        uint ssboStructType = AllocateId();
        uint ptrSsboStruct = AllocateId();
        uint ptrSsboUint = AllocateId();

        uint const0 = AllocateId();
        uint constMask = AllocateId();
        uint glGlobalInvocationId = AllocateId();
        uint mainFunc = AllocateId();

        uint[] ssboVars = new uint[storageBufferBindings];
        for (int b = 0; b < storageBufferBindings; b++)
        {
            ssboVars[b] = AllocateId();
        }

        // 1. Capabilities
        Emit(_capabilities, OpCapability, 1u); // Shader

        // 2. Memory Model
        Emit(_memoryModels, OpMemoryModel, 0u, 1u); // Logical, GLSL450

        // 3. EntryPoint
        {
            var words = new List<uint> { 5u, mainFunc }; // ExecutionModel.GLCompute = 5
            AppendStringWords(words, entryPointName);
            words.Add(glGlobalInvocationId);
            EmitWords(_entryPoints, OpEntryPoint, words);
        }

        // 4. ExecutionMode
        Emit(_executionModes, OpExecutionMode, mainFunc, 17u, localSizeX, localSizeY, localSizeZ); // LocalSize = 17

        // 5. Debug names
        {
            var words = new List<uint> { mainFunc };
            AppendStringWords(words, entryPointName);
            EmitWords(_names, OpName, words);
        }

        // 6. Annotations
        Emit(_annotations, OpDecorate, glGlobalInvocationId, 11u, 28u); // BuiltIn GlobalInvocationId
        Emit(_annotations, OpDecorate, runtimeUintArray, 6u, 4u);       // ArrayStride 4
        Emit(_annotations, OpDecorate, ssboStructType, 2u);             // Block
        Emit(_annotations, OpMemberDecorate, ssboStructType, 0u, 35u, 0u); // Offset 0

        for (int b = 0; b < storageBufferBindings; b++)
        {
            Emit(_annotations, OpDecorate, ssboVars[b], 34u, 0u);       // DescriptorSet 0
            Emit(_annotations, OpDecorate, ssboVars[b], 33u, (uint)b);  // Binding b
        }

        // 7. Types, Constants, Global Variables
        Emit(_typesConstsGlobals, OpTypeVoid, voidType);
        Emit(_typesConstsGlobals, OpTypeBool, boolType);
        Emit(_typesConstsGlobals, OpTypeInt, uintType, 32u, 0u);
        Emit(_typesConstsGlobals, OpTypeVector, uvec3Type, uintType, 3u);
        Emit(_typesConstsGlobals, OpTypeFunction, fnVoidType, voidType);
        Emit(_typesConstsGlobals, OpTypePointer, ptrInputUvec3, 1u, uvec3Type); // Input = 1
        Emit(_typesConstsGlobals, OpTypeRuntimeArray, runtimeUintArray, uintType);
        Emit(_typesConstsGlobals, OpTypeStruct, ssboStructType, runtimeUintArray);
        Emit(_typesConstsGlobals, OpTypePointer, ptrSsboStruct, 12u, ssboStructType); // StorageBuffer = 12
        Emit(_typesConstsGlobals, OpTypePointer, ptrSsboUint, 12u, uintType);

        Emit(_typesConstsGlobals, OpConstant, uintType, const0, 0u);
        Emit(_typesConstsGlobals, OpConstant, uintType, constMask, stageTagXorMask);

        Emit(_typesConstsGlobals, OpVariable, ptrInputUvec3, glGlobalInvocationId, 1u);
        for (int b = 0; b < storageBufferBindings; b++)
        {
            Emit(_typesConstsGlobals, OpVariable, ptrSsboStruct, ssboVars[b], 12u);
        }

        // 8. Function body: bounds-checked SSBO read-transform-write across binding 0 -> last binding
        uint entryLabel = AllocateId();
        uint inBoundsLabel = AllocateId();
        uint mergeLabel = AllocateId();

        uint loadedGid = AllocateId();
        uint gidX = AllocateId();
        uint outVar = ssboVars[^1];
        uint inVar = ssboVars[0];
        uint outLen = AllocateId();
        uint inLen = AllocateId();
        uint condOut = AllocateId();
        uint condIn = AllocateId();
        uint condBoth = AllocateId();
        uint inPtr = AllocateId();
        uint outPtr = AllocateId();
        uint inVal = AllocateId();
        uint outVal = AllocateId();

        Emit(_functions, OpFunction, voidType, mainFunc, 0u, fnVoidType);
        Emit(_functions, OpLabel, entryLabel);
        Emit(_functions, OpLoad, uvec3Type, loadedGid, glGlobalInvocationId);
        Emit(_functions, OpCompositeExtract, uintType, gidX, loadedGid, 0u);
        Emit(_functions, OpArrayLength, uintType, outLen, outVar, 0u);
        Emit(_functions, OpArrayLength, uintType, inLen, inVar, 0u);
        Emit(_functions, OpULessThan, boolType, condOut, gidX, outLen);
        Emit(_functions, OpULessThan, boolType, condIn, gidX, inLen);
        // LogicalAnd = 167
        Emit(_functions, 167u, boolType, condBoth, condOut, condIn);
        Emit(_functions, OpSelectionMerge, mergeLabel, 0u);
        Emit(_functions, OpBranchConditional, condBoth, inBoundsLabel, mergeLabel);

        Emit(_functions, OpLabel, inBoundsLabel);
        Emit(_functions, OpAccessChain, ptrSsboUint, inPtr, inVar, const0, gidX);
        Emit(_functions, OpLoad, uintType, inVal, inPtr);
        Emit(_functions, OpBitwiseXor, uintType, outVal, inVal, constMask);
        Emit(_functions, OpAccessChain, ptrSsboUint, outPtr, outVar, const0, gidX);
        Emit(_functions, OpStore, outPtr, outVal);
        Emit(_functions, OpBranch, mergeLabel);

        Emit(_functions, OpLabel, mergeLabel);
        Emit(_functions, OpReturn);
        Emit(_functions, OpFunctionEnd);

        // Assemble final word stream
        int totalWords = 5
            + _capabilities.Count
            + _memoryModels.Count
            + _entryPoints.Count
            + _executionModes.Count
            + _names.Count
            + _annotations.Count
            + _typesConstsGlobals.Count
            + _functions.Count;

        uint[] module = new uint[totalWords];
        int pos = 0;
        module[pos++] = SpirvMagic;
        module[pos++] = SpirvVersion13;
        module[pos++] = GlacierGeneratorMagic;
        module[pos++] = _nextId;
        module[pos++] = 0u;

        CopyTo(_capabilities, module, ref pos);
        CopyTo(_memoryModels, module, ref pos);
        CopyTo(_entryPoints, module, ref pos);
        CopyTo(_executionModes, module, ref pos);
        CopyTo(_names, module, ref pos);
        CopyTo(_annotations, module, ref pos);
        CopyTo(_typesConstsGlobals, module, ref pos);
        CopyTo(_functions, module, ref pos);

        return module;
    }

    private void Reset()
    {
        _capabilities.Clear();
        _memoryModels.Clear();
        _entryPoints.Clear();
        _executionModes.Clear();
        _names.Clear();
        _annotations.Clear();
        _typesConstsGlobals.Clear();
        _functions.Clear();
        _nextId = 1;
    }

    /// <summary>
    /// Builds a valid SPIR-V 1.3 intra-subgroup <c>GLCompute</c> inclusive or exclusive prefix-sum module
    /// using <c>OpGroupNonUniformIAdd</c> (Vulkan 1.1+ <c>VK_KHR_shader_subgroup_arithmetic</c>).
    /// Uses uniform subgroup control flow with zero-identity padding for out-of-bounds lanes.
    /// Note: performs a Level-1 intra-subgroup scan per hardware subgroup (not a cross-subgroup workgroup scan).
    /// </summary>
    public uint[] BuildSubgroupPrefixSumModule(
        string entryPointName,
        uint localSizeX,
        bool inclusive)
    {
        ArgumentException.ThrowIfNullOrEmpty(entryPointName);
        if (localSizeX == 0 || localSizeX > 1024)
            throw new ArgumentOutOfRangeException(nameof(localSizeX), localSizeX, "LocalSizeX must be in [1, 1024].");

        Reset();

        uint voidType = AllocateId();
        uint boolType = AllocateId();
        uint uintType = AllocateId();
        uint uvec3Type = AllocateId();
        uint fnVoidType = AllocateId();
        uint ptrInputUvec3 = AllocateId();
        uint ptrFuncUint = AllocateId();
        uint runtimeUintArray = AllocateId();
        uint ssboStructType = AllocateId();
        uint ptrSsboStruct = AllocateId();
        uint ptrSsboUint = AllocateId();

        uint const0 = AllocateId();
        uint constScopeSubgroup = AllocateId();
        uint glGlobalInvocationId = AllocateId();
        uint inVar = AllocateId();
        uint outVar = AllocateId();
        uint mainFunc = AllocateId();

        // 1. Capabilities
        Emit(_capabilities, OpCapability, CapabilityShader);
        Emit(_capabilities, OpCapability, CapabilityGroupNonUniform);
        Emit(_capabilities, OpCapability, CapabilityGroupNonUniformArithmetic);

        // 2. Memory Model
        Emit(_memoryModels, OpMemoryModel, 0u, 1u); // Logical, GLSL450

        // 3. EntryPoint
        {
            var words = new List<uint> { 5u, mainFunc }; // ExecutionModel.GLCompute = 5
            AppendStringWords(words, entryPointName);
            words.Add(glGlobalInvocationId);
            EmitWords(_entryPoints, OpEntryPoint, words);
        }

        // 4. ExecutionMode
        Emit(_executionModes, OpExecutionMode, mainFunc, 17u, localSizeX, 1u, 1u); // LocalSize = 17

        // 5. Debug names
        {
            var words = new List<uint> { mainFunc };
            AppendStringWords(words, entryPointName);
            EmitWords(_names, OpName, words);
        }

        // 6. Annotations
        Emit(_annotations, OpDecorate, glGlobalInvocationId, 11u, 28u); // BuiltIn GlobalInvocationId
        Emit(_annotations, OpDecorate, runtimeUintArray, 6u, 4u);       // ArrayStride 4
        Emit(_annotations, OpDecorate, ssboStructType, 2u);             // Block
        Emit(_annotations, OpMemberDecorate, ssboStructType, 0u, 35u, 0u); // Offset 0
        Emit(_annotations, OpDecorate, inVar, 34u, 0u);                 // DescriptorSet 0
        Emit(_annotations, OpDecorate, inVar, 33u, 0u);                 // Binding 0
        Emit(_annotations, OpDecorate, outVar, 34u, 0u);                // DescriptorSet 0
        Emit(_annotations, OpDecorate, outVar, 33u, 1u);                // Binding 1

        // 7. Types, Constants, Global Variables
        Emit(_typesConstsGlobals, OpTypeVoid, voidType);
        Emit(_typesConstsGlobals, OpTypeBool, boolType);
        Emit(_typesConstsGlobals, OpTypeInt, uintType, 32u, 0u);
        Emit(_typesConstsGlobals, OpTypeVector, uvec3Type, uintType, 3u);
        Emit(_typesConstsGlobals, OpTypeFunction, fnVoidType, voidType);
        Emit(_typesConstsGlobals, OpTypePointer, ptrInputUvec3, 1u, uvec3Type);      // Input
        Emit(_typesConstsGlobals, OpTypePointer, ptrFuncUint, 7u, uintType);         // Function
        Emit(_typesConstsGlobals, OpTypeRuntimeArray, runtimeUintArray, uintType);
        Emit(_typesConstsGlobals, OpTypeStruct, ssboStructType, runtimeUintArray);
        Emit(_typesConstsGlobals, OpTypePointer, ptrSsboStruct, 12u, ssboStructType); // StorageBuffer
        Emit(_typesConstsGlobals, OpTypePointer, ptrSsboUint, 12u, uintType);

        Emit(_typesConstsGlobals, OpConstant, uintType, const0, 0u);
        Emit(_typesConstsGlobals, OpConstant, uintType, constScopeSubgroup, ScopeSubgroup);

        Emit(_typesConstsGlobals, OpVariable, ptrInputUvec3, glGlobalInvocationId, 1u);
        Emit(_typesConstsGlobals, OpVariable, ptrSsboStruct, inVar, 12u);
        Emit(_typesConstsGlobals, OpVariable, ptrSsboStruct, outVar, 12u);

        // 8. Function body: uniform subgroup scan with zero-padded out-of-bounds lanes
        uint entryLabel = AllocateId();
        uint loadInBoundsLabel = AllocateId();
        uint scanLabel = AllocateId();
        uint storeInBoundsLabel = AllocateId();
        uint mergeLabel = AllocateId();

        uint laneValVar = AllocateId();
        uint loadedGid = AllocateId();
        uint gidX = AllocateId();
        uint inLen = AllocateId();
        uint outLen = AllocateId();
        uint condIn = AllocateId();
        uint inPtr = AllocateId();
        uint loadedIn = AllocateId();
        uint laneVal = AllocateId();
        uint scanVal = AllocateId();
        uint condOut = AllocateId();
        uint outPtr = AllocateId();

        Emit(_functions, OpFunction, voidType, mainFunc, 0u, fnVoidType);
        Emit(_functions, OpLabel, entryLabel);
        Emit(_functions, OpVariable, ptrFuncUint, laneValVar, 7u); // StorageClassFunction
        Emit(_functions, OpStore, laneValVar, const0);
        Emit(_functions, OpLoad, uvec3Type, loadedGid, glGlobalInvocationId);
        Emit(_functions, OpCompositeExtract, uintType, gidX, loadedGid, 0u);
        Emit(_functions, OpArrayLength, uintType, inLen, inVar, 0u);
        Emit(_functions, OpULessThan, boolType, condIn, gidX, inLen);
        Emit(_functions, OpSelectionMerge, scanLabel, 0u);
        Emit(_functions, OpBranchConditional, condIn, loadInBoundsLabel, scanLabel);

        Emit(_functions, OpLabel, loadInBoundsLabel);
        Emit(_functions, OpAccessChain, ptrSsboUint, inPtr, inVar, const0, gidX);
        Emit(_functions, OpLoad, uintType, loadedIn, inPtr);
        Emit(_functions, OpStore, laneValVar, loadedIn);
        Emit(_functions, OpBranch, scanLabel);

        Emit(_functions, OpLabel, scanLabel);
        Emit(_functions, OpLoad, uintType, laneVal, laneValVar);
        uint groupOp = inclusive ? GroupOperationInclusiveScan : GroupOperationExclusiveScan;
        Emit(_functions, OpGroupNonUniformIAdd, uintType, scanVal, constScopeSubgroup, groupOp, laneVal);
        Emit(_functions, OpArrayLength, uintType, outLen, outVar, 0u);
        Emit(_functions, OpULessThan, boolType, condOut, gidX, outLen);
        Emit(_functions, OpSelectionMerge, mergeLabel, 0u);
        Emit(_functions, OpBranchConditional, condOut, storeInBoundsLabel, mergeLabel);

        Emit(_functions, OpLabel, storeInBoundsLabel);
        Emit(_functions, OpAccessChain, ptrSsboUint, outPtr, outVar, const0, gidX);
        Emit(_functions, OpStore, outPtr, scanVal);
        Emit(_functions, OpBranch, mergeLabel);

        Emit(_functions, OpLabel, mergeLabel);
        Emit(_functions, OpReturn);
        Emit(_functions, OpFunctionEnd);

        int totalWords = 5
            + _capabilities.Count
            + _memoryModels.Count
            + _entryPoints.Count
            + _executionModes.Count
            + _names.Count
            + _annotations.Count
            + _typesConstsGlobals.Count
            + _functions.Count;

        uint[] module = new uint[totalWords];
        int pos = 0;
        module[pos++] = SpirvMagic;
        module[pos++] = SpirvVersion13;
        module[pos++] = GlacierGeneratorMagic;
        module[pos++] = _nextId;
        module[pos++] = 0u;

        CopyTo(_capabilities, module, ref pos);
        CopyTo(_memoryModels, module, ref pos);
        CopyTo(_entryPoints, module, ref pos);
        CopyTo(_executionModes, module, ref pos);
        CopyTo(_names, module, ref pos);
        CopyTo(_annotations, module, ref pos);
        CopyTo(_typesConstsGlobals, module, ref pos);
        CopyTo(_functions, module, ref pos);

        return module;
    }

    private static void CopyTo(List<uint> src, uint[] dst, ref int pos)
    {
        src.CopyTo(dst, pos);
        pos += src.Count;
    }

    private static void Emit(List<uint> target, uint opcode, params uint[] operands)
    {
        uint wordCount = (uint)(1 + operands.Length);
        target.Add((wordCount << 16) | opcode);
        for (int i = 0; i < operands.Length; i++)
        {
            target.Add(operands[i]);
        }
    }

    private static void EmitWords(List<uint> target, uint opcode, List<uint> operands)
    {
        uint wordCount = (uint)(1 + operands.Count);
        target.Add((wordCount << 16) | opcode);
        target.AddRange(operands);
    }

    private static void AppendStringWords(List<uint> target, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        int wordCount = (bytes.Length + 1 + 3) / 4;
        for (int w = 0; w < wordCount; w++)
        {
            uint word = 0;
            for (int b = 0; b < 4; b++)
            {
                int idx = w * 4 + b;
                byte ch = idx < bytes.Length ? bytes[idx] : (byte)0;
                word |= (uint)ch << (b * 8);
            }
            target.Add(word);
        }
    }
}
