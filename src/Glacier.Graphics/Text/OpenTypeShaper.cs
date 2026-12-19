namespace Glacier.Graphics.Text;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;

/// <summary>
/// OpenType shaping features applied by <see cref="OpenTypeShaper"/>.
/// </summary>
[Flags]
public enum OpenTypeFeatures
{
    None = 0,
    Kerning = 1 << 0,
    Ligatures = 1 << 1,
    GposPairAdjust = 1 << 2,
    Standard = Kerning | Ligatures | GposPairAdjust
}

/// <summary>
/// Single shaped glyph with cluster mapping and design-unit placement adjustments.
/// </summary>
public readonly record struct ShapedGlyph(
    int GlyphId,
    int CodePoint,
    int Cluster,
    float AdvanceX,
    float AdvanceY,
    float OffsetX,
    float OffsetY);

/// <summary>
/// Shaped run of glyphs produced by <see cref="OpenTypeShaper"/>.
/// </summary>
public sealed class ShapedRun
{
    public IReadOnlyList<ShapedGlyph> Glyphs { get; }
    public ushort UnitsPerEm { get; }
    public float FontSize { get; }
    public float TotalAdvanceUnits { get; }
    public float TotalAdvancePoints => UnitsPerEm > 0 ? (TotalAdvanceUnits / UnitsPerEm) * FontSize : 0f;

    public ShapedRun(IReadOnlyList<ShapedGlyph> glyphs, ushort unitsPerEm, float fontSize)
    {
        Glyphs = glyphs;
        UnitsPerEm = unitsPerEm;
        FontSize = fontSize;

        float total = 0f;
        for (int i = 0; i < glyphs.Count; i++)
        {
            total += glyphs[i].AdvanceX;
        }
        TotalAdvanceUnits = total;
    }
}

/// <summary>
/// Pure managed OpenType text shaper supporting <c>kern</c> (Format 0),
/// <c>GSUB</c> (Lookups 1, 4, 7 for single &amp; ligature substitutions), and
/// <c>GPOS</c> (Lookups 1, 2, 9 for single &amp; pair positioning).
/// </summary>
public static class OpenTypeShaper
{
    public static ShapedRun Shape(
        TrueTypeFont typeface,
        ReadOnlySpan<char> text,
        float fontSize = 16f,
        OpenTypeFeatures features = OpenTypeFeatures.Standard)
    {
        ArgumentNullException.ThrowIfNull(typeface);

        var glyphs = new List<ShapedGlyph>(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            int cluster = i;
            int codePoint = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])
                ? char.ConvertToUtf32(text[i++], text[i])
                : text[i];

            int glyphId = typeface.GetGlyphIndex(codePoint);
            float advX = typeface.GetAdvanceWidth(glyphId);
            glyphs.Add(new ShapedGlyph(glyphId, codePoint, cluster, advX, 0f, 0f, 0f));
        }

        if (glyphs.Count == 0 || features == OpenTypeFeatures.None)
        {
            return new ShapedRun(glyphs, typeface.UnitsPerEm, fontSize);
        }

        if ((features & OpenTypeFeatures.Ligatures) != 0)
        {
            ReadOnlySpan<byte> gsub = typeface.GetTableData("GSUB");
            if (!gsub.IsEmpty)
            {
                ApplyGsub(typeface, gsub, glyphs);
            }
        }

        bool appliedGposKern = false;
        if ((features & (OpenTypeFeatures.Kerning | OpenTypeFeatures.GposPairAdjust)) != 0)
        {
            ReadOnlySpan<byte> gpos = typeface.GetTableData("GPOS");
            if (!gpos.IsEmpty)
            {
                appliedGposKern = ApplyGpos(gpos, glyphs, features);
            }
        }

        if (!appliedGposKern && (features & OpenTypeFeatures.Kerning) != 0)
        {
            ReadOnlySpan<byte> kern = typeface.GetTableData("kern");
            if (!kern.IsEmpty)
            {
                ApplyKernTable(kern, glyphs);
            }
        }

        return new ShapedRun(glyphs, typeface.UnitsPerEm, fontSize);
    }

    /// <summary>
    /// Looks up horizontal kerning adjustment (in font design units) between two glyph IDs
    /// using <c>GPOS</c> PairPos (when present) or <c>kern</c> Format 0.
    /// </summary>
    public static short GetPairKerning(TrueTypeFont typeface, int leftGlyphId, int rightGlyphId)
    {
        ArgumentNullException.ThrowIfNull(typeface);
        if (leftGlyphId < 0 || rightGlyphId < 0) return 0;

        ReadOnlySpan<byte> gpos = typeface.GetTableData("GPOS");
        if (!gpos.IsEmpty && TryGetGposPairKern(gpos, (ushort)leftGlyphId, (ushort)rightGlyphId, out short gposVal))
        {
            return gposVal;
        }

        ReadOnlySpan<byte> kern = typeface.GetTableData("kern");
        if (!kern.IsEmpty)
        {
            return LookupKernFormat0(kern, (ushort)leftGlyphId, (ushort)rightGlyphId);
        }

        return 0;
    }

    private static void ApplyKernTable(ReadOnlySpan<byte> kern, List<ShapedGlyph> glyphs)
    {
        for (int i = 0; i + 1 < glyphs.Count; i++)
        {
            short delta = LookupKernFormat0(kern, (ushort)glyphs[i].GlyphId, (ushort)glyphs[i + 1].GlyphId);
            if (delta != 0)
            {
                ShapedGlyph g = glyphs[i];
                glyphs[i] = g with { AdvanceX = g.AdvanceX + delta };
            }
        }
    }

    internal static short LookupKernFormat0(ReadOnlySpan<byte> kern, ushort leftGlyph, ushort rightGlyph)
    {
        if (kern.Length < 4) return 0;

        ushort version = BinaryPrimitives.ReadUInt16BigEndian(kern.Slice(0, 2));
        if (version != 0) return 0;

        ushort nTables = BinaryPrimitives.ReadUInt16BigEndian(kern.Slice(2, 2));
        int offset = 4;
        uint targetKey = ((uint)leftGlyph << 16) | rightGlyph;
        int total = 0;

        for (int t = 0; t < nTables && offset + 6 <= kern.Length; t++)
        {
            ushort subLength = BinaryPrimitives.ReadUInt16BigEndian(kern.Slice(offset + 2, 2));
            ushort coverage = BinaryPrimitives.ReadUInt16BigEndian(kern.Slice(offset + 4, 2));
            if (subLength < 6 || offset + subLength > kern.Length) break;

            int format = coverage >> 8;
            bool isHorizontal = (coverage & 0x01) != 0;
            bool isCrossStream = (coverage & 0x04) != 0;

            if (format == 0 && isHorizontal && !isCrossStream && offset + 14 <= kern.Length)
            {
                ushort nPairs = BinaryPrimitives.ReadUInt16BigEndian(kern.Slice(offset + 6, 2));
                int pairsStart = offset + 14;
                int low = 0;
                int high = nPairs - 1;
                while (low <= high)
                {
                    int mid = low + ((high - low) / 2);
                    int entryPos = pairsStart + mid * 6;
                    if (entryPos + 6 > offset + subLength) break;

                    uint key = BinaryPrimitives.ReadUInt32BigEndian(kern.Slice(entryPos, 4));
                    if (key < targetKey) low = mid + 1;
                    else if (key > targetKey) high = mid - 1;
                    else
                    {
                        total += BinaryPrimitives.ReadInt16BigEndian(kern.Slice(entryPos + 4, 2));
                        break;
                    }
                }
            }

            offset += subLength;
        }

        return (short)Math.Clamp(total, short.MinValue, short.MaxValue);
    }

    private static void ApplyGsub(TrueTypeFont typeface, ReadOnlySpan<byte> gsub, List<ShapedGlyph> glyphs)
    {
        if (gsub.Length < 10) return;

        ushort scriptListOffset = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(4, 2));
        ushort featureListOffset = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(6, 2));
        ushort lookupListOffset = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(8, 2));

        List<ushort> lookupIndices = CollectFeatureLookups(gsub, scriptListOffset, featureListOffset, ["liga", "clig", "rlig"]);
        if (lookupIndices.Count == 0 || lookupListOffset + 2 > gsub.Length) return;

        ushort lookupCount = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(lookupListOffset, 2));
        for (int li = 0; li < lookupIndices.Count; li++)
        {
            ushort lookupIdx = lookupIndices[li];
            if (lookupIdx >= lookupCount) continue;

            int lookupPtrPos = lookupListOffset + 2 + lookupIdx * 2;
            if (lookupPtrPos + 2 > gsub.Length) continue;
            int lookupOffset = lookupListOffset + BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(lookupPtrPos, 2));
            if (lookupOffset + 6 > gsub.Length) continue;

            ushort lookupType = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(lookupOffset, 2));
            ushort subtableCount = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(lookupOffset + 4, 2));

            for (int st = 0; st < subtableCount; st++)
            {
                int stPtrPos = lookupOffset + 6 + st * 2;
                if (stPtrPos + 2 > gsub.Length) break;
                int subOffset = lookupOffset + BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(stPtrPos, 2));
                ushort effectiveType = lookupType;

                if (effectiveType == 7 && subOffset + 8 <= gsub.Length) // ExtensionSubst
                {
                    effectiveType = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(subOffset + 2, 2));
                    uint extOffset = BinaryPrimitives.ReadUInt32BigEndian(gsub.Slice(subOffset + 4, 4));
                    if ((long)subOffset + extOffset > gsub.Length) continue;
                    subOffset += (int)extOffset;
                }

                if (effectiveType == 1)
                {
                    ApplyGsubSingle(typeface, gsub, subOffset, glyphs);
                }
                else if (effectiveType == 4)
                {
                    ApplyGsubLigature(typeface, gsub, subOffset, glyphs);
                }
            }
        }
    }

    private static void ApplyGsubSingle(TrueTypeFont typeface, ReadOnlySpan<byte> gsub, int subOffset, List<ShapedGlyph> glyphs)
    {
        if (subOffset + 6 > gsub.Length) return;
        ushort format = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(subOffset, 2));
        int covOffset = subOffset + BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(subOffset + 2, 2));

        if (format == 1)
        {
            short delta = BinaryPrimitives.ReadInt16BigEndian(gsub.Slice(subOffset + 4, 2));
            for (int i = 0; i < glyphs.Count; i++)
            {
                if (LookupCoverage(gsub, covOffset, (ushort)glyphs[i].GlyphId) >= 0)
                {
                    ushort newId = unchecked((ushort)(glyphs[i].GlyphId + delta));
                    glyphs[i] = glyphs[i] with { GlyphId = newId, AdvanceX = typeface.GetAdvanceWidth(newId) };
                }
            }
        }
        else if (format == 2)
        {
            ushort count = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(subOffset + 4, 2));
            for (int i = 0; i < glyphs.Count; i++)
            {
                int covIdx = LookupCoverage(gsub, covOffset, (ushort)glyphs[i].GlyphId);
                if (covIdx >= 0 && covIdx < count)
                {
                    int gidPos = subOffset + 6 + covIdx * 2;
                    if (gidPos + 2 <= gsub.Length)
                    {
                        ushort newId = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(gidPos, 2));
                        glyphs[i] = glyphs[i] with { GlyphId = newId, AdvanceX = typeface.GetAdvanceWidth(newId) };
                    }
                }
            }
        }
    }

    private static void ApplyGsubLigature(TrueTypeFont typeface, ReadOnlySpan<byte> gsub, int subOffset, List<ShapedGlyph> glyphs)
    {
        if (subOffset + 6 > gsub.Length) return;
        ushort format = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(subOffset, 2));
        if (format != 1) return;

        int covOffset = subOffset + BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(subOffset + 2, 2));
        ushort ligSetCount = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(subOffset + 4, 2));

        for (int i = 0; i < glyphs.Count; i++)
        {
            int covIdx = LookupCoverage(gsub, covOffset, (ushort)glyphs[i].GlyphId);
            if (covIdx < 0 || covIdx >= ligSetCount) continue;

            int setPtrPos = subOffset + 6 + covIdx * 2;
            if (setPtrPos + 2 > gsub.Length) continue;
            int ligSetOffset = subOffset + BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(setPtrPos, 2));
            if (ligSetOffset + 2 > gsub.Length) continue;

            ushort ligCount = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(ligSetOffset, 2));
            for (int l = 0; l < ligCount; l++)
            {
                int ligPtrPos = ligSetOffset + 2 + l * 2;
                if (ligPtrPos + 2 > gsub.Length) break;
                int ligOffset = ligSetOffset + BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(ligPtrPos, 2));
                if (ligOffset + 4 > gsub.Length) continue;

                ushort ligGlyph = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(ligOffset, 2));
                ushort compCount = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(ligOffset + 2, 2));
                if (compCount < 2 || i + compCount > glyphs.Count) continue;
                if (ligOffset + 4 + (compCount - 1) * 2 > gsub.Length) continue;

                bool match = true;
                for (int c = 1; c < compCount; c++)
                {
                    ushort compGlyph = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(ligOffset + 4 + (c - 1) * 2, 2));
                    if (glyphs[i + c].GlyphId != compGlyph)
                    {
                        match = false;
                        break;
                    }
                }

                if (match)
                {
                    ShapedGlyph first = glyphs[i];
                    glyphs[i] = new ShapedGlyph(
                        ligGlyph,
                        first.CodePoint,
                        first.Cluster,
                        typeface.GetAdvanceWidth(ligGlyph),
                        0f, 0f, 0f);
                    glyphs.RemoveRange(i + 1, compCount - 1);
                    break;
                }
            }
        }
    }

    private static bool ApplyGpos(ReadOnlySpan<byte> gpos, List<ShapedGlyph> glyphs, OpenTypeFeatures features)
    {
        if (gpos.Length < 10) return false;

        ushort scriptListOffset = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(4, 2));
        ushort featureListOffset = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(6, 2));
        ushort lookupListOffset = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(8, 2));

        List<ushort> lookupIndices = CollectFeatureLookups(gpos, scriptListOffset, featureListOffset, ["kern"]);
        if (lookupIndices.Count == 0 || lookupListOffset + 2 > gpos.Length) return false;

        ushort lookupCount = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(lookupListOffset, 2));
        bool appliedAny = false;

        for (int li = 0; li < lookupIndices.Count; li++)
        {
            ushort lookupIdx = lookupIndices[li];
            if (lookupIdx >= lookupCount) continue;

            int lookupPtrPos = lookupListOffset + 2 + lookupIdx * 2;
            if (lookupPtrPos + 2 > gpos.Length) continue;
            int lookupOffset = lookupListOffset + BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(lookupPtrPos, 2));
            if (lookupOffset + 6 > gpos.Length) continue;

            ushort lookupType = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(lookupOffset, 2));
            ushort subtableCount = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(lookupOffset + 4, 2));

            for (int st = 0; st < subtableCount; st++)
            {
                int stPtrPos = lookupOffset + 6 + st * 2;
                if (stPtrPos + 2 > gpos.Length) break;
                int subOffset = lookupOffset + BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(stPtrPos, 2));
                ushort effectiveType = lookupType;

                if (effectiveType == 9 && subOffset + 8 <= gpos.Length) // ExtensionPos
                {
                    effectiveType = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOffset + 2, 2));
                    uint extOffset = BinaryPrimitives.ReadUInt32BigEndian(gpos.Slice(subOffset + 4, 4));
                    if ((long)subOffset + extOffset > gpos.Length) continue;
                    subOffset += (int)extOffset;
                }

                if (effectiveType == 1)
                {
                    ApplyGposSingle(gpos, subOffset, glyphs);
                    appliedAny = true;
                }
                else if (effectiveType == 2 && (features & (OpenTypeFeatures.Kerning | OpenTypeFeatures.GposPairAdjust)) != 0)
                {
                    ApplyGposPair(gpos, subOffset, glyphs);
                    appliedAny = true;
                }
            }
        }

        return appliedAny;
    }

    private static bool TryGetGposPairKern(ReadOnlySpan<byte> gpos, ushort leftGlyph, ushort rightGlyph, out short xAdvance)
    {
        xAdvance = 0;
        if (gpos.Length < 10) return false;

        ushort scriptListOffset = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(4, 2));
        ushort featureListOffset = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(6, 2));
        ushort lookupListOffset = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(8, 2));

        List<ushort> lookupIndices = CollectFeatureLookups(gpos, scriptListOffset, featureListOffset, ["kern"]);
        if (lookupIndices.Count == 0 || lookupListOffset + 2 > gpos.Length) return false;

        ushort lookupCount = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(lookupListOffset, 2));
        bool foundSubtable = false;

        for (int li = 0; li < lookupIndices.Count; li++)
        {
            ushort lookupIdx = lookupIndices[li];
            if (lookupIdx >= lookupCount) continue;

            int lookupPtrPos = lookupListOffset + 2 + lookupIdx * 2;
            if (lookupPtrPos + 2 > gpos.Length) continue;
            int lookupOffset = lookupListOffset + BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(lookupPtrPos, 2));
            if (lookupOffset + 6 > gpos.Length) continue;

            ushort lookupType = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(lookupOffset, 2));
            ushort subtableCount = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(lookupOffset + 4, 2));

            for (int st = 0; st < subtableCount; st++)
            {
                int stPtrPos = lookupOffset + 6 + st * 2;
                if (stPtrPos + 2 > gpos.Length) break;
                int subOffset = lookupOffset + BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(stPtrPos, 2));
                ushort effectiveType = lookupType;

                if (effectiveType == 9 && subOffset + 8 <= gpos.Length)
                {
                    effectiveType = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOffset + 2, 2));
                    uint extOffset = BinaryPrimitives.ReadUInt32BigEndian(gpos.Slice(subOffset + 4, 4));
                    if ((long)subOffset + extOffset > gpos.Length) continue;
                    subOffset += (int)extOffset;
                }

                if (effectiveType == 2)
                {
                    foundSubtable = true;
                    if (TryLookupPairPos(gpos, subOffset, leftGlyph, rightGlyph, out ValueRecord v1, out _))
                    {
                        xAdvance = (short)Math.Clamp(xAdvance + v1.XAdvance, short.MinValue, short.MaxValue);
                    }
                }
            }
        }

        return foundSubtable;
    }

    private static void ApplyGposSingle(ReadOnlySpan<byte> gpos, int subOffset, List<ShapedGlyph> glyphs)
    {
        if (subOffset + 6 > gpos.Length) return;
        ushort format = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOffset, 2));
        int covOffset = subOffset + BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOffset + 2, 2));
        ushort valueFormat = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOffset + 4, 2));
        int valSize = GetValueRecordSize(valueFormat);

        if (format == 1 && subOffset + 6 + valSize <= gpos.Length)
        {
            ValueRecord rec = ReadValueRecord(gpos, subOffset + 6, valueFormat);
            for (int i = 0; i < glyphs.Count; i++)
            {
                if (LookupCoverage(gpos, covOffset, (ushort)glyphs[i].GlyphId) >= 0)
                {
                    glyphs[i] = ApplyValueRecord(glyphs[i], rec);
                }
            }
        }
        else if (format == 2 && subOffset + 8 <= gpos.Length)
        {
            ushort valueCount = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOffset + 6, 2));
            for (int i = 0; i < glyphs.Count; i++)
            {
                int covIdx = LookupCoverage(gpos, covOffset, (ushort)glyphs[i].GlyphId);
                if (covIdx >= 0 && covIdx < valueCount)
                {
                    int pos = subOffset + 8 + covIdx * valSize;
                    if (pos + valSize <= gpos.Length)
                    {
                        ValueRecord rec = ReadValueRecord(gpos, pos, valueFormat);
                        glyphs[i] = ApplyValueRecord(glyphs[i], rec);
                    }
                }
            }
        }
    }

    private static void ApplyGposPair(ReadOnlySpan<byte> gpos, int subOffset, List<ShapedGlyph> glyphs)
    {
        for (int i = 0; i + 1 < glyphs.Count; i++)
        {
            if (TryLookupPairPos(gpos, subOffset, (ushort)glyphs[i].GlyphId, (ushort)glyphs[i + 1].GlyphId, out ValueRecord v1, out ValueRecord v2))
            {
                glyphs[i] = ApplyValueRecord(glyphs[i], v1);
                glyphs[i + 1] = ApplyValueRecord(glyphs[i + 1], v2);
            }
        }
    }

    private static bool TryLookupPairPos(
        ReadOnlySpan<byte> gpos,
        int subOffset,
        ushort firstGlyph,
        ushort secondGlyph,
        out ValueRecord v1,
        out ValueRecord v2)
    {
        v1 = default;
        v2 = default;
        if (subOffset + 10 > gpos.Length) return false;

        ushort format = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOffset, 2));
        int covOffset = subOffset + BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOffset + 2, 2));
        int covIdx = LookupCoverage(gpos, covOffset, firstGlyph);
        if (covIdx < 0) return false;

        ushort valueFormat1 = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOffset + 4, 2));
        ushort valueFormat2 = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOffset + 6, 2));
        int size1 = GetValueRecordSize(valueFormat1);
        int size2 = GetValueRecordSize(valueFormat2);

        if (format == 1)
        {
            ushort pairSetCount = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOffset + 8, 2));
            if (covIdx >= pairSetCount) return false;

            int setPtrPos = subOffset + 10 + covIdx * 2;
            if (setPtrPos + 2 > gpos.Length) return false;
            int pairSetOffset = subOffset + BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(setPtrPos, 2));
            if (pairSetOffset + 2 > gpos.Length) return false;

            ushort pairValueCount = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(pairSetOffset, 2));
            int recordSize = 2 + size1 + size2;
            int recordsStart = pairSetOffset + 2;

            int low = 0;
            int high = pairValueCount - 1;
            while (low <= high)
            {
                int mid = low + ((high - low) / 2);
                int pos = recordsStart + mid * recordSize;
                if (pos + recordSize > gpos.Length) break;

                ushort cand = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(pos, 2));
                if (cand < secondGlyph) low = mid + 1;
                else if (cand > secondGlyph) high = mid - 1;
                else
                {
                    v1 = ReadValueRecord(gpos, pos + 2, valueFormat1);
                    v2 = ReadValueRecord(gpos, pos + 2 + size1, valueFormat2);
                    return true;
                }
            }
        }
        else if (format == 2 && subOffset + 16 <= gpos.Length)
        {
            int classDef1Offset = subOffset + BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOffset + 8, 2));
            int classDef2Offset = subOffset + BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOffset + 10, 2));
            ushort class1Count = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOffset + 12, 2));
            ushort class2Count = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOffset + 14, 2));

            int class1 = LookupClassDef(gpos, classDef1Offset, firstGlyph);
            int class2 = LookupClassDef(gpos, classDef2Offset, secondGlyph);
            if (class1 < 0 || class1 >= class1Count || class2 < 0 || class2 >= class2Count) return false;

            int pairSize = size1 + size2;
            long cellOffsetLong = (long)subOffset + 16L + (((long)class1 * class2Count + class2) * pairSize);
            if (cellOffsetLong >= 0 && cellOffsetLong + pairSize <= gpos.Length)
            {
                int cellOffset = (int)cellOffsetLong;
                v1 = ReadValueRecord(gpos, cellOffset, valueFormat1);
                v2 = ReadValueRecord(gpos, cellOffset + size1, valueFormat2);
                return true;
            }
        }

        return false;
    }

    private static ShapedGlyph ApplyValueRecord(ShapedGlyph g, in ValueRecord r)
        => g with
        {
            OffsetX = g.OffsetX + r.XPlacement,
            OffsetY = g.OffsetY + r.YPlacement,
            AdvanceX = g.AdvanceX + r.XAdvance,
            AdvanceY = g.AdvanceY + r.YAdvance
        };

    private readonly record struct ValueRecord(short XPlacement, short YPlacement, short XAdvance, short YAdvance);

    private static int GetValueRecordSize(ushort format)
        => System.Numerics.BitOperations.PopCount((uint)(format & 0xFF)) * 2;

    private static ValueRecord ReadValueRecord(ReadOnlySpan<byte> data, int offset, ushort format)
    {
        short xp = 0, yp = 0, xa = 0, ya = 0;
        int pos = offset;
        if ((format & 0x01) != 0 && pos + 2 <= data.Length) { xp = BinaryPrimitives.ReadInt16BigEndian(data.Slice(pos, 2)); pos += 2; }
        if ((format & 0x02) != 0 && pos + 2 <= data.Length) { yp = BinaryPrimitives.ReadInt16BigEndian(data.Slice(pos, 2)); pos += 2; }
        if ((format & 0x04) != 0 && pos + 2 <= data.Length) { xa = BinaryPrimitives.ReadInt16BigEndian(data.Slice(pos, 2)); pos += 2; }
        if ((format & 0x08) != 0 && pos + 2 <= data.Length) { ya = BinaryPrimitives.ReadInt16BigEndian(data.Slice(pos, 2)); }
        return new ValueRecord(xp, yp, xa, ya);
    }

    private static int LookupCoverage(ReadOnlySpan<byte> table, int covOffset, ushort glyphId)
    {
        if (covOffset < 0 || covOffset + 4 > table.Length) return -1;
        ushort format = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(covOffset, 2));
        ushort count = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(covOffset + 2, 2));

        if (format == 1)
        {
            int low = 0, high = count - 1;
            while (low <= high)
            {
                int mid = low + ((high - low) / 2);
                int pos = covOffset + 4 + mid * 2;
                if (pos + 2 > table.Length) break;
                ushort g = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos, 2));
                if (g < glyphId) low = mid + 1;
                else if (g > glyphId) high = mid - 1;
                else return mid;
            }
        }
        else if (format == 2)
        {
            int low = 0, high = count - 1;
            while (low <= high)
            {
                int mid = low + ((high - low) / 2);
                int pos = covOffset + 4 + mid * 6;
                if (pos + 6 > table.Length) break;
                ushort start = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos, 2));
                ushort end = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos + 2, 2));
                ushort startCov = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos + 4, 2));
                if (glyphId < start) high = mid - 1;
                else if (glyphId > end) low = mid + 1;
                else return startCov + (glyphId - start);
            }
        }

        return -1;
    }

    private static int LookupClassDef(ReadOnlySpan<byte> table, int classDefOffset, ushort glyphId)
    {
        if (classDefOffset < 0 || classDefOffset + 4 > table.Length) return 0;
        ushort format = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(classDefOffset, 2));

        if (format == 1 && classDefOffset + 6 <= table.Length)
        {
            ushort startGlyph = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(classDefOffset + 2, 2));
            ushort glyphCount = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(classDefOffset + 4, 2));
            if (glyphId >= startGlyph && glyphId < startGlyph + glyphCount)
            {
                int pos = classDefOffset + 6 + (glyphId - startGlyph) * 2;
                if (pos + 2 <= table.Length)
                    return BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos, 2));
            }
        }
        else if (format == 2)
        {
            ushort rangeCount = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(classDefOffset + 2, 2));
            int low = 0, high = rangeCount - 1;
            while (low <= high)
            {
                int mid = low + ((high - low) / 2);
                int pos = classDefOffset + 4 + mid * 6;
                if (pos + 6 > table.Length) break;
                ushort start = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos, 2));
                ushort end = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos + 2, 2));
                if (glyphId < start) high = mid - 1;
                else if (glyphId > end) low = mid + 1;
                else return BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos + 4, 2));
            }
        }

        return 0;
    }

    private static List<ushort> CollectFeatureLookups(
        ReadOnlySpan<byte> table,
        ushort scriptListOffset,
        ushort featureListOffset,
        string[] targetTags)
    {
        var result = new List<ushort>();
        if (featureListOffset + 2 > table.Length) return result;

        var allowedFeatures = new HashSet<ushort>();
        bool filterByScript = false;

        if (scriptListOffset + 2 <= table.Length)
        {
            ushort scriptCount = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(scriptListOffset, 2));
            int chosenScriptOffset = -1;
            for (int i = 0; i < scriptCount; i++)
            {
                int recPos = scriptListOffset + 2 + i * 6;
                if (recPos + 6 > table.Length) break;
                string tag = System.Text.Encoding.ASCII.GetString(table.Slice(recPos, 4));
                int sOff = scriptListOffset + BinaryPrimitives.ReadUInt16BigEndian(table.Slice(recPos + 4, 2));
                if (tag == "latn" || tag == "DFLT" || chosenScriptOffset < 0)
                {
                    chosenScriptOffset = sOff;
                    if (tag == "latn") break;
                }
            }

            if (chosenScriptOffset >= 0 && chosenScriptOffset + 4 <= table.Length)
            {
                ushort defaultLangOff = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(chosenScriptOffset, 2));
                if (defaultLangOff != 0)
                {
                    int langOffset = chosenScriptOffset + defaultLangOff;
                    if (langOffset + 6 <= table.Length)
                    {
                        ushort featCount = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(langOffset + 4, 2));
                        filterByScript = true;
                        for (int f = 0; f < featCount; f++)
                        {
                            int fp = langOffset + 6 + f * 2;
                            if (fp + 2 > table.Length) break;
                            allowedFeatures.Add(BinaryPrimitives.ReadUInt16BigEndian(table.Slice(fp, 2)));
                        }
                    }
                }
            }
        }

        ushort featureCount = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(featureListOffset, 2));
        var seenLookups = new HashSet<ushort>();

        for (ushort f = 0; f < featureCount; f++)
        {
            if (filterByScript && !allowedFeatures.Contains(f)) continue;

            int recPos = featureListOffset + 2 + f * 6;
            if (recPos + 6 > table.Length) break;
            string tag = System.Text.Encoding.ASCII.GetString(table.Slice(recPos, 4));

            bool tagMatch = false;
            for (int t = 0; t < targetTags.Length; t++)
            {
                if (tag == targetTags[t]) { tagMatch = true; break; }
            }
            if (!tagMatch) continue;

            int fOffset = featureListOffset + BinaryPrimitives.ReadUInt16BigEndian(table.Slice(recPos + 4, 2));
            if (fOffset + 4 > table.Length) continue;
            ushort lookupIndexCount = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(fOffset + 2, 2));
            for (int l = 0; l < lookupIndexCount; l++)
            {
                int lp = fOffset + 4 + l * 2;
                if (lp + 2 > table.Length) break;
                ushort lookupIdx = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(lp, 2));
                if (seenLookups.Add(lookupIdx))
                {
                    result.Add(lookupIdx);
                }
            }
        }

        result.Sort();
        return result;
    }
}
