using System.Text.RegularExpressions;

namespace Novolis.Pdf.Parsing;

internal static partial class PdfParserRegex
{
    [GeneratedRegex(@"(?m)(?<!\d)(\d+)\s+(\d+)\s+obj\b", RegexOptions.CultureInvariant)]
    public static partial Regex ObjectHeader();
}