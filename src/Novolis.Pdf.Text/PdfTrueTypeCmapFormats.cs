namespace Novolis.Pdf.Text;

internal static class PdfTrueTypeCmapFormats
{
    public static void ReadFormat4(
        byte[] font,
        int offset,
        int limit,
        IDictionary<int, int> glyphMap)
    {
        if (offset + 14 > limit)
            return;
        var segmentCount = PdfTrueTypeCmapBinary.ReadUInt16(font, offset + 6) / 2;
        if (segmentCount <= 0)
            return;
        var endCount = offset + 14;
        var startCount = endCount + (segmentCount * 2) + 2;
        var idDelta = startCount + (segmentCount * 2);
        var idRangeOffset = idDelta + (segmentCount * 2);
        var glyphArray = idRangeOffset + (segmentCount * 2);
        if (glyphArray > limit)
            return;

        for (var index = 0; index < segmentCount; index++)
            ReadFormat4Segment(font, limit, glyphMap, startCount, endCount, idDelta, idRangeOffset, index);
    }

    private static void ReadFormat4Segment(
        byte[] font,
        int limit,
        IDictionary<int, int> glyphMap,
        int startCount,
        int endCount,
        int idDelta,
        int idRangeOffset,
        int index)
    {
        var start = PdfTrueTypeCmapBinary.ReadUInt16(font, startCount + (index * 2));
        var end = PdfTrueTypeCmapBinary.ReadUInt16(font, endCount + (index * 2));
        if (start > end)
            return;
        var delta = PdfTrueTypeCmapBinary.ReadUInt16(font, idDelta + (index * 2));
        var rangeOffset = PdfTrueTypeCmapBinary.ReadUInt16(font, idRangeOffset + (index * 2));
        for (var code = start; code <= end; code++)
        {
            var glyph = ResolveFormat4Glyph(font, limit, idRangeOffset, index, rangeOffset, delta, start, code);
            if (glyph != 0 && !glyphMap.ContainsKey(glyph))
                glyphMap[glyph] = code;
            if (code == 0xFFFF)
                break;
        }
    }

    private static int ResolveFormat4Glyph(
        byte[] font,
        int limit,
        int idRangeOffset,
        int index,
        int rangeOffset,
        int delta,
        int start,
        int code)
    {
        if (rangeOffset == 0)
            return (code + delta) & 0xFFFF;

        var glyphOffset = idRangeOffset
            + (index * 2)
            + rangeOffset
            + ((code - start) * 2);
        if (glyphOffset < 0 || glyphOffset + 2 > limit)
            return 0;
        var glyph = PdfTrueTypeCmapBinary.ReadUInt16(font, glyphOffset);
        if (glyph != 0)
            glyph = (glyph + delta) & 0xFFFF;
        return glyph;
    }

    public static void ReadFormat12(
        byte[] font,
        int offset,
        int limit,
        IDictionary<int, int> glyphMap)
    {
        if (offset + 16 > limit)
            return;
        var groupCount = PdfTrueTypeCmapBinary.ReadUInt32(font, offset + 12);
        if (groupCount > 1_000_000)
            return;
        var group = offset + 16;
        for (var index = 0; index < groupCount; index++)
        {
            if (group + 12 > limit)
                return;
            ReadFormat12Group(font, glyphMap, group);
            group += 12;
        }
    }

    private static void ReadFormat12Group(byte[] font, IDictionary<int, int> glyphMap, int group)
    {
        var start = PdfTrueTypeCmapBinary.ReadUInt32(font, group);
        var end = PdfTrueTypeCmapBinary.ReadUInt32(font, group + 4);
        var glyph = PdfTrueTypeCmapBinary.ReadUInt32(font, group + 8);
        if (start > end || end - start > 0x10FFFF)
            return;
        for (var code = start; code <= end; code++)
        {
            var glyphId = glyph + (code - start);
            if (glyphId is > 0 and <= int.MaxValue
                && code <= 0x10FFFF
                && !glyphMap.ContainsKey((int)glyphId))
            {
                glyphMap[(int)glyphId] = (int)code;
            }

            if (code == end)
                break;
        }
    }
}

internal static class PdfTrueTypeCmapBinary
{
    public static int ReadUInt16(byte[] data, int offset)
    {
        if (offset < 0 || offset + 2 > data.Length)
            throw new InvalidDataException("TrueType cmap read is outside the font.");
        return (data[offset] << 8) | data[offset + 1];
    }

    public static uint ReadUInt32(byte[] data, int offset)
    {
        if (offset < 0 || offset + 4 > data.Length)
            throw new InvalidDataException("TrueType cmap read is outside the font.");
        return ((uint)data[offset] << 24)
            | ((uint)data[offset + 1] << 16)
            | ((uint)data[offset + 2] << 8)
            | data[offset + 3];
    }
}