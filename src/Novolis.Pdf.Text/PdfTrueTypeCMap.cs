using System.Text;
using Novolis.Pdf.Abstractions;
using Novolis.Pdf.Parsing;

namespace Novolis.Pdf.Text;

/// <summary>Reads Unicode mappings from an embedded TrueType or OpenType font.</summary>
internal static class PdfTrueTypeCMap
{
    /// <summary>
    /// Decodes identity CIDs through the embedded font cmap when a ToUnicode map is absent or empty.
    /// </summary>
    public static string? TryDecode(
        PdfParsedDocument document,
        PdfFontResource font,
        ReadOnlySpan<byte> bytes,
        PdfLimits limits)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(limits);
        if (bytes.Length < 2 || bytes.Length % 2 != 0 || !CanUseGlyphIds(font))
            return null;

        try
        {
            var program = font.ResolveEmbeddedFontProgram();
            if (program is null)
                return null;

            var fontBytes = PdfStreamDecoder.Decode(program, limits);
            if (!PdfTrueTypeCmapTableLocator.TryReadGlyphMap(fontBytes, out var glyphMap))
                return null;

            var output = new StringBuilder(bytes.Length / 2);
            var mapped = false;
            for (var index = 0; index < bytes.Length; index += 2)
            {
                var glyph = (bytes[index] << 8) | bytes[index + 1];
                if (glyphMap.TryGetValue(glyph, out var codePoint))
                {
                    output.Append(char.ConvertFromUtf32(codePoint));
                    mapped = true;
                }
                else
                {
                    output.Append('\uFFFD');
                }
            }

            return mapped ? output.ToString() : null;
        }
        catch (Exception exception) when (exception is InvalidDataException
                                               or PdfReaderException
                                               or ArgumentException
                                               or OverflowException)
        {
            return null;
        }
    }

    private static bool CanUseGlyphIds(PdfFontResource font)
    {
        if (font.IsIdentityEncoding)
            return true;

        var simple = font.IsType0 ? font.ResolveDescendant() ?? font : font;
        return simple.Dictionary.GetName(PdfNames.CidToGidMap)?.Value == "Identity";
    }

}
