using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Novolis.Pdf.Text;

internal sealed class PdfToUnicodeCMap
{
    private readonly IReadOnlyDictionary<string, string> _mappings;
    private readonly int[] _codeLengths;

    public bool HasMappings => _mappings.Count > 0;

    private PdfToUnicodeCMap(
        IReadOnlyDictionary<string, string> mappings,
        IReadOnlyCollection<int> codeLengths)
    {
        _mappings = mappings;
        _codeLengths = codeLengths
            .Concat(mappings.Keys.Select(static key => key.Length / 2))
            .Distinct()
            .OrderByDescending(static length => length)
            .ToArray();
    }

    public static PdfToUnicodeCMap Parse(byte[] data) =>
        PdfToUnicodeCMapParser.Parse(data);

    public string Decode(ReadOnlySpan<byte> bytes)
    {
        if (_mappings.Count == 0)
            return Encoding.Latin1.GetString(bytes);

        var output = new StringBuilder();
        for (var position = 0; position < bytes.Length;)
        {
            string? mapped = null;
            var consumed = 1;
            foreach (var length in _codeLengths)
            {
                if (position + length > bytes.Length)
                    continue;
                var key = Convert.ToHexString(bytes.Slice(position, length));
                if (_mappings.TryGetValue(key, out mapped))
                {
                    consumed = length;
                    break;
                }
            }

            output.Append(mapped ?? "\uFFFD");
            position += consumed;
        }

        return output.ToString();
    }

    internal static PdfToUnicodeCMap Create(
        IReadOnlyDictionary<string, string> mappings,
        IReadOnlyCollection<int> codeLengths) =>
        new(mappings, codeLengths);
}

internal static class PdfToUnicodeCMapParser
{
    public static PdfToUnicodeCMap Parse(byte[] data)
    {
        var text = Encoding.ASCII.GetString(data);
        var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var codeLengths = new HashSet<int>();
        foreach (Match block in PdfToUnicodeCMapRegex.CodeSpaceBlock.Matches(text))
            ReadCodeSpaceBlock(block.Groups["body"].Value, codeLengths);

        foreach (Match block in PdfToUnicodeCMapRegex.BfCharBlock.Matches(text))
            ReadBfCharBlock(block.Groups["body"].Value, mappings);

        foreach (Match block in PdfToUnicodeCMapRegex.BfRangeBlock.Matches(text))
            ReadRangeBlock(block.Groups["body"].Value, mappings);
        return PdfToUnicodeCMap.Create(mappings, codeLengths);
    }

    private static void ReadCodeSpaceBlock(string body, ISet<int> codeLengths)
    {
        var tokens = PdfToUnicodeCMapRegex.HexToken.Matches(body);
        for (var index = 0; index + 1 < tokens.Count; index += 2)
        {
            var start = tokens[index].Value;
            var end = tokens[index + 1].Value;
            if (start.Length == end.Length)
                codeLengths.Add(System.Math.Max(1, (start.Length - 2) / 2));
        }
    }

    private static void ReadBfCharBlock(string body, IDictionary<string, string> mappings)
    {
        foreach (Match match in PdfToUnicodeCMapRegex.HexPair.Matches(body))
        {
            var source = match.Groups["source"].Value;
            var destination = match.Groups["destination"].Value;
            mappings[source] = PdfToUnicodeCMapCodec.DecodeDestination(destination);
        }
    }

    private static void ReadRangeBlock(string body, IDictionary<string, string> mappings)
    {
        var tokens = PdfToUnicodeCMapTokenizer.TokenizeHexAndArray(body);
        for (var index = 0; index + 2 < tokens.Count;)
        {
            var start = tokens[index++];
            var end = tokens[index++];
            var destination = tokens[index++];
            if (!TryHexInteger(start, out var startValue)
                || !TryHexInteger(end, out var endValue))
            {
                continue;
            }

            if (destination.StartsWith('['))
                ApplyArrayRange(mappings, start, startValue, endValue, destination);
            else if (TryHexInteger(destination, out var destinationValue))
                ApplyScalarRange(mappings, start, startValue, endValue, destinationValue);
        }
    }

    private static void ApplyArrayRange(
        IDictionary<string, string> mappings,
        string start,
        int startValue,
        int endValue,
        string destination)
    {
        var values = destination
            .Trim('[', ']')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var hexDigits = start.Trim('<', '>').Length;
        PdfToUnicodeCMapMappings.MergeArrayRange(
            mappings,
            startValue,
            endValue,
            hexDigits,
            values);
    }

    private static void ApplyScalarRange(
        IDictionary<string, string> mappings,
        string start,
        int startValue,
        int endValue,
        int destinationValue)
    {
        var hexDigits = start.Trim('<', '>').Length;
        PdfToUnicodeCMapMappings.MergeScalarRange(
            mappings,
            startValue,
            endValue,
            hexDigits,
            destinationValue);
    }

    private static bool TryHexInteger(string value, out int result)
    {
        var hex = value.Trim('<', '>');
        return int.TryParse(
            hex,
            NumberStyles.HexNumber,
            CultureInfo.InvariantCulture,
            out result);
    }

    private static string ToSourceKey(int value, int hexDigitCount) =>
        value.ToString(
            $"X{System.Math.Max(2, hexDigitCount)}",
            CultureInfo.InvariantCulture);
}

internal static class PdfToUnicodeCMapTokenizer
{
    public static IReadOnlyList<string> TokenizeHexAndArray(string body)
    {
        var tokens = new List<string>();
        var builder = new StringBuilder();
        var inArray = false;
        foreach (var value in body)
        {
            if (value == '<' && !inArray)
            {
                builder.Clear();
                builder.Append(value);
                continue;
            }

            if (value == '>' && !inArray)
            {
                builder.Append(value);
                tokens.Add(builder.ToString());
                builder.Clear();
                continue;
            }

            if (value == '[')
            {
                builder.Clear();
                builder.Append(value);
                inArray = true;
                continue;
            }

            if (value == ']')
            {
                builder.Append(value);
                tokens.Add(builder.ToString());
                builder.Clear();
                inArray = false;
                continue;
            }

            if (inArray || builder.Length > 0)
            {
                if (inArray && char.IsWhiteSpace(value))
                    continue;
                builder.Append(value);
            }
        }

        if (builder.Length > 0)
            tokens.Add(builder.ToString());
        return tokens;
    }
}

internal static class PdfToUnicodeCMapMappings
{
    public static void MergeArrayRange(
        IDictionary<string, string> mappings,
        int startValue,
        int endValue,
        int hexDigits,
        string[] values)
    {
        for (var offset = 0; offset <= endValue - startValue && offset < values.Length; offset++)
            mappings[ToSourceKey(startValue + offset, hexDigits)] =
                PdfToUnicodeCMapCodec.DecodeDestination(values[offset]);
    }

    public static void MergeScalarRange(
        IDictionary<string, string> mappings,
        int startValue,
        int endValue,
        int hexDigits,
        int destinationValue)
    {
        for (var offset = 0; offset <= endValue - startValue; offset++)
        {
            mappings[ToSourceKey(startValue + offset, hexDigits)] =
                PdfToUnicodeCMapCodec.DecodeCodePoint(destinationValue + offset);
        }
    }

    private static string ToSourceKey(int value, int hexDigitCount) =>
        value.ToString(
            $"X{System.Math.Max(2, hexDigitCount)}",
            System.Globalization.CultureInfo.InvariantCulture);
}

internal static class PdfToUnicodeCMapCodec
{
    public static string DecodeDestination(string token)
    {
        var hex = token.Trim('<', '>');
        if (hex.Length % 2 != 0)
            hex += "0";
        var bytes = new byte[hex.Length / 2];
        for (var index = 0; index < bytes.Length; index++)
            bytes[index] = byte.Parse(
                hex.AsSpan(index * 2, 2),
                NumberStyles.HexNumber,
                CultureInfo.InvariantCulture);
        if (bytes.Length >= 4 && bytes.Length % 4 == 0)
            return DecodeUtf32Be(bytes);

        return bytes.Length >= 2 && bytes.Length % 2 == 0
            ? Encoding.BigEndianUnicode.GetString(bytes).TrimEnd('\0')
            : Encoding.Latin1.GetString(bytes);
    }

    private static string DecodeUtf32Be(byte[] bytes)
    {
        var output = new StringBuilder();
        for (var index = 0; index < bytes.Length; index += 4)
        {
            var value = (uint)(bytes[index] << 24
                | bytes[index + 1] << 16
                | bytes[index + 2] << 8
                | bytes[index + 3]);
            if (value <= 0x10FFFF)
                output.Append(char.ConvertFromUtf32((int)value));
        }

        return output.ToString();
    }

    public static string DecodeCodePoint(int value) =>
        value <= char.MaxValue ? ((char)value).ToString() : char.ConvertFromUtf32(value);
}