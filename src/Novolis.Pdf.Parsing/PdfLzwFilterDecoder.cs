using Novolis.Pdf.Abstractions;

namespace Novolis.Pdf.Parsing;

internal static class PdfLzwFilterDecoder
{
    public static byte[] Decode(
        byte[] data,
        PdfDictionaryObject? parameters,
        long maximumBytes)
    {
        var earlyChange = parameters?.TryGetInteger(PdfNames.EarlyChange, out var earlyValue) == true
            ? earlyValue
            : 1;
        if (earlyChange is not (0 or 1))
            throw new InvalidDataException("LZW EarlyChange must be 0 or 1.");

        const int clearCode = 256;
        const int endCode = 257;
        var dictionary = new byte[4096][];
        var codeSize = 9;
        var nextCode = 258;
        byte[]? previous = null;
        var output = new List<byte>();
        var reader = new LzwBitReader(data);
        while (reader.TryRead(codeSize, out var code))
        {
            if (code == clearCode)
            {
                codeSize = 9;
                nextCode = 258;
                previous = null;
                continue;
            }

            if (code == endCode)
                break;

            var entry = ResolveLzwEntry(code, nextCode, dictionary, previous);
            if ((long)output.Count + entry.Length > maximumBytes)
                throw PdfStreamDecoder.DecodedLimit(maximumBytes);
            output.AddRange(entry);
            previous = RegisterLzwEntry(dictionary, earlyChange, ref codeSize, ref nextCode, previous, entry);
        }

        return output.ToArray();
    }

    private static byte[] ResolveLzwEntry(
        int code,
        int nextCode,
        byte[][] dictionary,
        byte[]? previous)
    {
        if (code < 256)
            return [(byte)code];
        if (code >= 258 && code < nextCode && dictionary[code] is { } known)
            return known;
        if (code == nextCode && previous is { Length: > 0 })
            return previous.Concat([previous[0]]).ToArray();
        throw new InvalidDataException("LZW stream referenced an invalid code.");
    }

    private static byte[] RegisterLzwEntry(
        byte[][] dictionary,
        int earlyChange,
        ref int codeSize,
        ref int nextCode,
        byte[]? previous,
        byte[] entry)
    {
        if (previous is { Length: > 0 } && nextCode < dictionary.Length)
        {
            dictionary[nextCode++] = previous.Concat([entry[0]]).ToArray();
            if (codeSize < 12 && nextCode + earlyChange >= (1 << codeSize))
                codeSize++;
        }

        return entry;
    }

    private sealed class LzwBitReader
    {
        private readonly byte[] _data;
        private int _bitPosition;

        public LzwBitReader(byte[] data) => _data = data;

        public bool TryRead(int bitCount, out int value)
        {
            if (_bitPosition + bitCount > _data.Length * 8)
            {
                value = 0;
                return false;
            }

            value = 0;
            for (var index = 0; index < bitCount; index++)
            {
                var byteIndex = _bitPosition / 8;
                var bitIndex = 7 - (_bitPosition % 8);
                value = (value << 1) | ((_data[byteIndex] >> bitIndex) & 1);
                _bitPosition++;
            }

            return true;
        }
    }
}