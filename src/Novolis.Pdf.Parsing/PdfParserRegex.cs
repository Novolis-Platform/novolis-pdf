using System.Text.RegularExpressions;

namespace Novolis.Pdf.Parsing;

internal static class PdfParserRegex
{
    internal static readonly Regex ObjectHeader = new(
        @"(?m)(?<!\d)(\d+)\s+(\d+)\s+obj\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
}