namespace Novolis.Pdf.Text;

internal static class PdfTrueTypeCmapTableLocator
{
    internal static bool TryReadGlyphMap(byte[] font, out Dictionary<int, int> glyphMap)
    {
        glyphMap = [];
        if (font.Length < 12)
            return false;

        if (!TryFindCmapTable(font, out var cmapOffset, out var cmapLength))
            return false;

        if (!TrySelectCmapOffsets(font, cmapOffset, cmapLength, out var format4, out var format12))
            return false;

        if (format12 is { } fullOffset)
            PdfTrueTypeCmapFormats.ReadFormat12(font, fullOffset, cmapOffset + cmapLength, glyphMap);
        if (glyphMap.Count == 0 && format4 is { } bmpOffset)
            PdfTrueTypeCmapFormats.ReadFormat4(font, bmpOffset, cmapOffset + cmapLength, glyphMap);
        return glyphMap.Count > 0;
    }

    private static bool TryFindCmapTable(byte[] font, out int cmapOffset, out int cmapLength)
    {
        cmapOffset = -1;
        cmapLength = 0;
        var tableCount = PdfTrueTypeCmapBinary.ReadUInt16(font, 4);
        var directory = 12;
        for (var index = 0; index < tableCount; index++)
        {
            var entry = directory + (index * 16);
            if (entry + 16 > font.Length)
                return false;
            if (font[entry] == (byte)'c'
                && font[entry + 1] == (byte)'m'
                && font[entry + 2] == (byte)'a'
                && font[entry + 3] == (byte)'p')
            {
                cmapOffset = checked((int)PdfTrueTypeCmapBinary.ReadUInt32(font, entry + 8));
                cmapLength = checked((int)PdfTrueTypeCmapBinary.ReadUInt32(font, entry + 12));
                break;
            }
        }

        return cmapOffset >= 0
               && cmapLength >= 4
               && cmapOffset <= font.Length
               && cmapLength <= font.Length - cmapOffset;
    }

    private static bool TrySelectCmapOffsets(
        byte[] font,
        int cmapOffset,
        int cmapLength,
        out int? format4,
        out int? format12)
    {
        format4 = null;
        format12 = null;
        var encodingCount = PdfTrueTypeCmapBinary.ReadUInt16(font, cmapOffset + 2);
        for (var index = 0; index < encodingCount; index++)
        {
            var record = cmapOffset + 4 + (index * 8);
            if (record + 8 > cmapOffset + cmapLength)
                return false;
            UpdateFormatOffsets(font, cmapOffset, cmapLength, record, ref format4, ref format12);
        }

        return true;
    }

    private static void UpdateFormatOffsets(
        byte[] font,
        int cmapOffset,
        int cmapLength,
        int record,
        ref int? format4,
        ref int? format12)
    {
        var platform = PdfTrueTypeCmapBinary.ReadUInt16(font, record);
        var encoding = PdfTrueTypeCmapBinary.ReadUInt16(font, record + 2);
        var offset = cmapOffset + checked((int)PdfTrueTypeCmapBinary.ReadUInt32(font, record + 4));
        if (offset < cmapOffset || offset >= cmapOffset + cmapLength)
            return;
        var format = PdfTrueTypeCmapBinary.ReadUInt16(font, offset);
        var preferred = platform is 0 or 3 && encoding is 1 or 3 or 4 or 10;
        if (format == 12 && (format12 is null || preferred))
            format12 = offset;
        else if (format == 4 && (format4 is null || preferred))
            format4 = offset;
    }
}