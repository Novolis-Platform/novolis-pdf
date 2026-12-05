using System.Text.RegularExpressions;

namespace Novolis.Pdf.Text;

internal static partial class PdfToUnicodeCMapRegex
{
    [GeneratedRegex(
        @"(?is)beginbfchar(?<body>.*?)endbfchar",
        RegexOptions.CultureInvariant)]
    public static partial Regex BfCharBlock();

    [GeneratedRegex(
        @"(?is)beginbfrange(?<body>.*?)endbfrange",
        RegexOptions.CultureInvariant)]
    public static partial Regex BfRangeBlock();

    [GeneratedRegex(
        @"<(?<source>[0-9A-Fa-f]+)>\s*<(?<destination>[0-9A-Fa-f]+)>",
        RegexOptions.CultureInvariant)]
    public static partial Regex HexPair();

    [GeneratedRegex(
        @"(?is)begincodespacerange(?<body>.*?)endcodespacerange",
        RegexOptions.CultureInvariant)]
    public static partial Regex CodeSpaceBlock();

    [GeneratedRegex(
        @"<(?<value>[0-9A-Fa-f]+)>",
        RegexOptions.CultureInvariant)]
    public static partial Regex HexToken();
}