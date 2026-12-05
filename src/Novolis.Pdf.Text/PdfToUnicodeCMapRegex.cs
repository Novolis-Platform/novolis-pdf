using System.Text.RegularExpressions;

namespace Novolis.Pdf.Text;

internal static class PdfToUnicodeCMapRegex
{
    internal static readonly Regex BfCharBlock = new(
        @"(?is)beginbfchar(?<body>.*?)endbfchar",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static readonly Regex BfRangeBlock = new(
        @"(?is)beginbfrange(?<body>.*?)endbfrange",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static readonly Regex HexPair = new(
        @"<(?<source>[0-9A-Fa-f]+)>\s*<(?<destination>[0-9A-Fa-f]+)>",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static readonly Regex CodeSpaceBlock = new(
        @"(?is)begincodespacerange(?<body>.*?)endcodespacerange",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static readonly Regex HexToken = new(
        @"<(?<value>[0-9A-Fa-f]+)>",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
}