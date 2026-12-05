namespace Novolis.Pdf.Parsing;

internal static class PdfPngPredictorDecoder
{
    public static byte[] Decode(
        byte[] data,
        int rowBytes,
        int bytesPerPixel,
        long maximumBytes)
    {
        var encodedRowBytes = checked(rowBytes + 1);
        if (data.Length % encodedRowBytes != 0)
            throw new InvalidDataException("PNG predictor data does not contain complete rows.");
        var output = new byte[data.Length - data.Length / encodedRowBytes];
        var previous = new byte[rowBytes];
        var source = 0;
        var target = 0;
        while (source < data.Length)
        {
            var filter = data[source++];
            var row = data.AsSpan(source, rowBytes);
            source += rowBytes;
            var decoded = output.AsSpan(target, rowBytes);
            ApplyPngFilterRow(filter, row, decoded, previous, bytesPerPixel, rowBytes);
            decoded.CopyTo(previous);
            target += rowBytes;
        }

        if (output.LongLength > maximumBytes)
            throw PdfStreamDecoder.DecodedLimit(maximumBytes);
        return output;
    }

    private static void ApplyPngFilterRow(
        int filter,
        ReadOnlySpan<byte> row,
        Span<byte> decoded,
        ReadOnlySpan<byte> previous,
        int bytesPerPixel,
        int rowBytes)
    {
        for (var index = 0; index < rowBytes; index++)
        {
            var left = index >= bytesPerPixel ? decoded[index - bytesPerPixel] : (byte)0;
            var up = previous[index];
            var upLeft = index >= bytesPerPixel ? previous[index - bytesPerPixel] : (byte)0;
            decoded[index] = filter switch
            {
                0 => row[index],
                1 => unchecked((byte)(row[index] + left)),
                2 => unchecked((byte)(row[index] + up)),
                3 => unchecked((byte)(row[index] + ((left + up) / 2))),
                4 => unchecked((byte)(row[index] + Paeth(left, up, upLeft))),
                _ => throw new InvalidDataException($"Unsupported PNG predictor row {filter}."),
            };
        }
    }

    private static int Paeth(int left, int up, int upLeft)
    {
        var estimate = left + up - upLeft;
        var leftDistance = Math.Abs(estimate - left);
        var upDistance = Math.Abs(estimate - up);
        var upLeftDistance = Math.Abs(estimate - upLeft);
        return leftDistance <= upDistance && leftDistance <= upLeftDistance
            ? left
            : upDistance <= upLeftDistance ? up : upLeft;
    }
}