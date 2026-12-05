using System.Globalization;
using System.Text;
using Novolis.Pdf.Abstractions;

namespace Novolis.Pdf.Parsing;

internal static class PdfParserXref
{
    internal enum XrefEntryKind
    {
        Offset,
        ObjectStream,
    }

    internal readonly record struct XrefEntry(
        XrefEntryKind Kind,
        long Offset,
        int Generation,
        int ObjectStreamNumber = 0,
        int ObjectStreamIndex = 0);

    internal static Dictionary<int, XrefEntry> ReadObjectOffsetsFromXref(
        byte[] data,
        PdfLimits limits,
        ICollection<PdfDiagnosticEntry> diagnostics,
        out PdfDictionaryObject? xrefTrailer)
    {
        var offsets = new Dictionary<int, XrefEntry>();
        xrefTrailer = null;
        var text = Encoding.ASCII.GetString(data);
        var startXref = text.LastIndexOf("startxref", StringComparison.Ordinal);
        if (startXref < 0)
            return offsets;

        var position = startXref + "startxref".Length;
        while (position < data.Length && PdfParserSyntax.IsWhitespace(data[position]))
            position++;
        var numberStart = position;
        while (position < data.Length && data[position] is >= (byte)'0' and <= (byte)'9')
            position++;
        if (!long.TryParse(
                text[numberStart..position],
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var xrefOffset)
            || xrefOffset < 0
            || xrefOffset >= data.Length)
        {
            return offsets;
        }

        if (!ReadXrefAt(
                data,
                xrefOffset,
                limits,
                offsets,
                diagnostics,
                new HashSet<long>(),
                out xrefTrailer))
        {
            diagnostics.Add(new PdfDiagnosticEntry(
                PdfDiagnosticSeverity.Information,
                "PDF006",
                "The cross-reference section was not readable; object scanning was used.",
                xrefOffset));
            offsets.Clear();
        }

        return offsets;
    }

    internal static bool ReadXrefAt(
        byte[] data,
        long xrefOffset,
        PdfLimits limits,
        IDictionary<int, XrefEntry> offsets,
        ICollection<PdfDiagnosticEntry> diagnostics,
        ISet<long> visited,
        out PdfDictionaryObject? trailer)
    {
        trailer = null;
        if (xrefOffset < 0 || xrefOffset >= data.Length || !visited.Add(xrefOffset))
            return false;

        var reader = new PdfSyntaxReader(data, limits.MaximumNestingDepth);
        reader.SetPosition((int)xrefOffset);
        if (string.Equals(reader.ReadKeyword(), "xref", StringComparison.Ordinal))
            return TryReadClassicXref(data, limits, offsets, diagnostics, visited, reader, out trailer);

        return TryReadCompressedXref(data, xrefOffset, limits, offsets, diagnostics, visited, out trailer);
    }

    private static bool TryReadClassicXref(
        byte[] data,
        PdfLimits limits,
        IDictionary<int, XrefEntry> offsets,
        ICollection<PdfDiagnosticEntry> diagnostics,
        ISet<long> visited,
        PdfSyntaxReader reader,
        out PdfDictionaryObject? trailer)
    {
        trailer = null;
        while (true)
        {
            reader.SkipWhitespaceAndComments();
            if (reader.Position >= data.Length)
                return false;
            var section = reader.ReadKeyword();
            if (string.Equals(section, "trailer", StringComparison.Ordinal))
            {
                trailer = reader.ReadObject() as PdfDictionaryObject;
                break;
            }

            if (!TryReadClassicXrefSubsection(data, limits, offsets, diagnostics, section, reader, out var subsectionOk))
                return false;
            if (!subsectionOk)
                return false;
        }

        trailer = ChainClassicTrailer(data, limits, offsets, diagnostics, visited, trailer);
        return true;
    }

    private static bool TryReadClassicXrefSubsection(
        byte[] data,
        PdfLimits limits,
        IDictionary<int, XrefEntry> offsets,
        ICollection<PdfDiagnosticEntry> diagnostics,
        string section,
        PdfSyntaxReader reader,
        out bool subsectionOk)
    {
        subsectionOk = true;
        if (!int.TryParse(section, NumberStyles.None, CultureInfo.InvariantCulture, out var first))
            return false;

        var countToken = reader.ReadKeyword();
        if (!int.TryParse(countToken, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            || first < 0
            || count < 0)
        {
            return false;
        }

        if (first > limits.MaximumObjects
            || count > limits.MaximumObjects
            || (long)first + count > limits.MaximumObjects)
        {
            diagnostics.Add(new PdfDiagnosticEntry(
                PdfDiagnosticSeverity.Warning,
                "PDF011",
                "A classic cross-reference range exceeded the configured object limit.",
                ObjectNumber: first));
            subsectionOk = false;
            return true;
        }

        for (var index = 0; index < count; index++)
            TryReadClassicXrefLine(data, reader, offsets, first + index);
        return true;
    }

    private static void TryReadClassicXrefLine(
        byte[] data,
        PdfSyntaxReader reader,
        IDictionary<int, XrefEntry> offsets,
        int objectNumber)
    {
        reader.SkipWhitespaceAndComments();
        var line = PdfParserSyntax.ReadLine(data, reader);
        var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3
            || !long.TryParse(
                parts[0],
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var offset)
            || !int.TryParse(
                parts[1],
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var generation)
            || !parts[2].StartsWith('n'))
        {
            return;
        }

        if (!offsets.ContainsKey(objectNumber))
        {
            offsets[objectNumber] = new XrefEntry(
                XrefEntryKind.Offset,
                offset,
                generation);
        }
    }

    private static PdfDictionaryObject? ChainClassicTrailer(
        byte[] data,
        PdfLimits limits,
        IDictionary<int, XrefEntry> offsets,
        ICollection<PdfDiagnosticEntry> diagnostics,
        ISet<long> visited,
        PdfDictionaryObject? trailer)
    {
        if (trailer?.GetNumber(PdfNames.Prev) is { } previous
            && previous >= 0
            && previous <= long.MaxValue
            && ReadXrefAt(data, (long)previous, limits, offsets, diagnostics, visited, out var previousTrailer)
            && previousTrailer is not null)
        {
            trailer = MergeTrailer(trailer, previousTrailer);
        }

        if (trailer?.GetNumber(PdfNames.XRefStm) is { } hybrid
            && hybrid >= 0
            && hybrid <= long.MaxValue
            && ReadXrefAt(data, (long)hybrid, limits, offsets, diagnostics, visited, out var hybridTrailer)
            && hybridTrailer is not null)
        {
            trailer = MergeTrailer(trailer, hybridTrailer);
        }

        return trailer;
    }

    private static bool TryReadCompressedXref(
        byte[] data,
        long xrefOffset,
        PdfLimits limits,
        IDictionary<int, XrefEntry> offsets,
        ICollection<PdfDiagnosticEntry> diagnostics,
        ISet<long> visited,
        out PdfDictionaryObject? trailer)
    {
        trailer = null;
        try
        {
            var xrefObject = PdfParser.ParseIndirectObjectAtOffset(data, xrefOffset, limits);
            if (xrefObject.Value is not PdfStreamObject stream
                || stream.Dictionary.GetName(PdfNames.Type) != PdfNames.XRef)
            {
                return false;
            }

            trailer = stream.Dictionary;
            offsets[xrefObject.ObjectNumber] = new XrefEntry(
                XrefEntryKind.Offset,
                xrefOffset,
                xrefObject.Generation);
            var decoded = PdfStreamDecoder.Decode(stream, limits);
            ReadXrefStreamEntries(stream.Dictionary, decoded, offsets, limits);

            if (stream.Dictionary.GetNumber(PdfNames.Prev) is { } previous
                && previous >= 0
                && previous <= long.MaxValue)
            {
                ReadXrefAt(data, (long)previous, limits, offsets, diagnostics, visited, out var previousTrailer);
                if (previousTrailer is not null)
                    trailer = MergeTrailer(trailer, previousTrailer);
            }

            return true;
        }
        catch (Exception exception) when (
            exception is InvalidDataException
                or EndOfStreamException
                or OverflowException
                or PdfReaderException)
        {
            diagnostics.Add(new PdfDiagnosticEntry(
                PdfDiagnosticSeverity.Warning,
                "PDF008",
                $"The xref stream could not be parsed: {exception.Message}",
                xrefOffset,
                Exception: exception));
            return false;
        }
    }

    internal static void ReadXrefStreamEntries(
        PdfDictionaryObject dictionary,
        byte[] data,
        IDictionary<int, XrefEntry> offsets,
        PdfLimits limits)
    {
        var fieldWidths = ReadXrefFieldWidths(dictionary);
        var ranges = ReadXrefRanges(dictionary, limits);
        var recordWidth = fieldWidths.Sum();
        if (recordWidth <= 0)
            throw new InvalidDataException("An xref stream has an empty record width.");

        ValidateXrefStreamRecordCount(ranges, recordWidth, data.Length, limits);
        ApplyXrefStreamRecords(data, offsets, ranges, fieldWidths, recordWidth);
    }

    private static int[] ReadXrefFieldWidths(PdfDictionaryObject dictionary)
    {
        var widths = dictionary.GetArray(PdfNames.W);
        if (widths is null || widths.Items.Count < 3)
            throw new InvalidDataException("An xref stream must define three field widths.");

        var fieldWidths = widths.Items
            .Take(3)
            .OfType<PdfNumberObject>()
            .Select(static item => checked((int)item.Value))
            .ToArray();
        if (fieldWidths.Length != 3 || fieldWidths.Any(static width => width < 0 || width > 8))
            throw new InvalidDataException("An xref stream has invalid field widths.");
        return fieldWidths;
    }

    private static void ValidateXrefStreamRecordCount(
        IReadOnlyList<(int First, int Count)> ranges,
        int recordWidth,
        int dataLength,
        PdfLimits limits)
    {
        var recordCount = ranges.Aggregate(
            0L,
            static (total, range) => checked(total + range.Count));
        if (recordCount > limits.MaximumObjects
            || recordCount > int.MaxValue / Math.Max(1, recordWidth)
            || recordCount * recordWidth > dataLength)
        {
            throw new InvalidDataException("An xref stream exceeds the configured bounds.");
        }
    }

    private static void ApplyXrefStreamRecords(
        byte[] data,
        IDictionary<int, XrefEntry> offsets,
        IReadOnlyList<(int First, int Count)> ranges,
        int[] fieldWidths,
        int recordWidth)
    {
        var position = 0;
        foreach (var (first, count) in ranges)
        {
            for (var index = 0; index < count; index++)
            {
                if (position + recordWidth > data.Length)
                    throw new EndOfStreamException("An xref stream ended before all records were read.");

                TryApplyXrefStreamRecord(
                    data,
                    offsets,
                    fieldWidths,
                    ref position,
                    checked(first + index));
            }
        }
    }

    private static void TryApplyXrefStreamRecord(
        byte[] data,
        IDictionary<int, XrefEntry> offsets,
        int[] fieldWidths,
        ref int position,
        int objectNumber)
    {
        if (offsets.ContainsKey(objectNumber))
        {
            position += fieldWidths.Sum();
            return;
        }

        var type = ReadBigEndian(data, ref position, fieldWidths[0], defaultValue: 1);
        var field2 = ReadBigEndian(data, ref position, fieldWidths[1]);
        var field3 = ReadBigEndian(data, ref position, fieldWidths[2]);
        if (type == 1)
        {
            offsets[objectNumber] = new XrefEntry(
                XrefEntryKind.Offset,
                checked((long)field2),
                checked((int)field3));
        }
        else if (type == 2)
        {
            offsets[objectNumber] = new XrefEntry(
                XrefEntryKind.ObjectStream,
                0,
                0,
                checked((int)field2),
                checked((int)field3));
        }
    }

    private static IReadOnlyList<(int First, int Count)> ReadXrefRanges(
        PdfDictionaryObject dictionary,
        PdfLimits limits)
    {
        var index = dictionary.GetArray(PdfNames.Index);
        if (index is null)
            return ReadXrefRangesFromSize(dictionary, limits);

        return ReadXrefRangesFromIndex(index, limits);
    }

    private static IReadOnlyList<(int First, int Count)> ReadXrefRangesFromSize(
        PdfDictionaryObject dictionary,
        PdfLimits limits)
    {
        var size = dictionary.GetNumber(PdfNames.Size)
            ?? throw new InvalidDataException("An xref stream must define /Size.");
        if (!double.IsFinite(size)
            || size < 0
            || size > limits.MaximumObjects
            || size != Math.Truncate(size))
        {
            throw new InvalidDataException("An xref stream /Size exceeds the configured object limit.");
        }

        return [(0, checked((int)size))];
    }

    private static IReadOnlyList<(int First, int Count)> ReadXrefRangesFromIndex(
        PdfArrayObject index,
        PdfLimits limits)
    {
        var values = index.Items
            .OfType<PdfNumberObject>()
            .Select(static item => checked((int)item.Value))
            .ToArray();
        if (values.Length % 2 != 0)
            throw new InvalidDataException("An xref stream /Index must contain pairs.");
        var ranges = new List<(int First, int Count)>(values.Length / 2);
        for (var position = 0; position < values.Length; position += 2)
        {
            var first = values[position];
            var count = values[position + 1];
            if (first < 0
                || count < 0
                || first > limits.MaximumObjects
                || count > limits.MaximumObjects
                || (long)first + count > limits.MaximumObjects)
            {
                throw new InvalidDataException("An xref stream range exceeds the configured object limit.");
            }

            ranges.Add((first, count));
        }

        return ranges;
    }

    private static ulong ReadBigEndian(
        byte[] data,
        ref int position,
        int width,
        ulong defaultValue = 0)
    {
        if (width == 0)
            return defaultValue;
        ulong value = 0;
        for (var index = 0; index < width; index++)
            value = (value << 8) | data[position++];
        return value;
    }

    internal static PdfDictionaryObject MergeTrailer(
        PdfDictionaryObject current,
        PdfDictionaryObject previous)
    {
        var values = new Dictionary<string, PdfObject>(previous.Values, StringComparer.Ordinal);
        foreach (var (name, value) in current.Values)
            values[name] = value;
        return new PdfDictionaryObject(values);
    }

    internal static void ParseObjectStreams(
        byte[] data,
        IReadOnlyDictionary<int, XrefEntry> offsets,
        IDictionary<int, PdfIndirectObject> objects,
        PdfLimits limits,
        ICollection<PdfDiagnosticEntry> diagnostics,
        PdfSecurityHandler? security,
        CancellationToken cancellationToken)
    {
        foreach (var group in offsets
                     .Where(static item => item.Value.Kind == XrefEntryKind.ObjectStream)
                     .GroupBy(static item => item.Value.ObjectStreamNumber)
                     .OrderBy(static group => group.Key))
        {
            cancellationToken.ThrowIfCancellationRequested();
            TryParseObjectStreamGroup(
                data,
                offsets,
                objects,
                limits,
                diagnostics,
                group,
                cancellationToken);
        }
    }

    private static void TryParseObjectStreamGroup(
        byte[] data,
        IReadOnlyDictionary<int, XrefEntry> offsets,
        IDictionary<int, PdfIndirectObject> objects,
        PdfLimits limits,
        ICollection<PdfDiagnosticEntry> diagnostics,
        IGrouping<int, KeyValuePair<int, XrefEntry>> group,
        CancellationToken cancellationToken)
    {
        var streamNumber = group.Key;
        if (!objects.TryGetValue(streamNumber, out var objectStreamObject)
            || objectStreamObject.Value is not PdfStreamObject objectStream)
        {
            diagnostics.Add(new PdfDiagnosticEntry(
                PdfDiagnosticSeverity.Warning,
                "PDF009",
                $"Object stream {streamNumber} was referenced but could not be loaded.",
                ObjectNumber: streamNumber));
            return;
        }

        try
        {
            IngestObjectStreamReferences(
                data,
                objects,
                limits,
                group,
                objectStream,
                objectStreamObject,
                cancellationToken);
        }
        catch (Exception exception) when (
            exception is InvalidDataException
                or EndOfStreamException
                or OverflowException
                or PdfReaderException)
        {
            diagnostics.Add(new PdfDiagnosticEntry(
                PdfDiagnosticSeverity.Warning,
                "PDF010",
                $"Object stream {streamNumber} could not be parsed: {exception.Message}",
                ObjectNumber: streamNumber,
                Exception: exception));
        }
    }

    private static void IngestObjectStreamReferences(
        byte[] data,
        IDictionary<int, PdfIndirectObject> objects,
        PdfLimits limits,
        IGrouping<int, KeyValuePair<int, XrefEntry>> group,
        PdfStreamObject objectStream,
        PdfIndirectObject objectStreamObject,
        CancellationToken cancellationToken)
    {
        var objectCount = PdfParser.ReadRequiredInteger(objectStream.Dictionary, PdfNames.N);
        var firstOffset = PdfParser.ReadRequiredInteger(objectStream.Dictionary, PdfNames.First);
        if (objectCount < 0 || objectCount > limits.MaximumObjects || firstOffset < 0)
            throw new InvalidDataException("Object stream header values are outside the configured limits.");

        var decoded = PdfStreamDecoder.Decode(objectStream, limits);
        if (firstOffset > decoded.Length)
            throw new InvalidDataException("Object stream /First is outside the decoded stream.");

        var entries = ReadObjectStreamHeader(decoded, limits, objectCount, firstOffset);
        foreach (var reference in group.OrderBy(static item => item.Value.ObjectStreamIndex))
        {
            cancellationToken.ThrowIfCancellationRequested();
            TryIngestObjectStreamEntry(
                objects,
                limits,
                decoded,
                objectStreamObject,
                firstOffset,
                entries,
                reference);
            if (objects.Count >= limits.MaximumObjects)
                return;
        }
    }

    private static (int ObjectNumber, int Offset)[] ReadObjectStreamHeader(
        byte[] decoded,
        PdfLimits limits,
        int objectCount,
        int firstOffset)
    {
        var header = new PdfSyntaxReader(decoded, limits.MaximumNestingDepth);
        var entries = new (int ObjectNumber, int Offset)[objectCount];
        for (var index = 0; index < objectCount; index++)
        {
            var objectNumber = PdfParser.ReadInteger(header);
            var offset = PdfParser.ReadInteger(header);
            if (objectNumber < 0
                || offset < 0
                || firstOffset > decoded.Length
                || offset > decoded.Length - firstOffset)
            {
                throw new InvalidDataException("Object stream entry is outside the decoded stream.");
            }

            entries[index] = (objectNumber, offset);
        }

        return entries;
    }

    private static void TryIngestObjectStreamEntry(
        IDictionary<int, PdfIndirectObject> objects,
        PdfLimits limits,
        byte[] decoded,
        PdfIndirectObject objectStreamObject,
        int firstOffset,
        (int ObjectNumber, int Offset)[] entries,
        KeyValuePair<int, XrefEntry> reference)
    {
        var entryIndex = reference.Value.ObjectStreamIndex;
        if (entryIndex < 0 || entryIndex >= entries.Length)
            return;

        var (objectNumber, offset) = entries[entryIndex];
        if (objectNumber != reference.Key || objects.ContainsKey(objectNumber))
            return;
        var valueReader = new PdfSyntaxReader(decoded, limits.MaximumNestingDepth);
        var valuePosition = checked(firstOffset + offset);
        if (valuePosition < 0 || valuePosition >= decoded.Length)
            return;
        valueReader.SetPosition(valuePosition);
        var value = valueReader.ReadObject();
        objects[objectNumber] = new PdfIndirectObject(
            objectNumber,
            0,
            value,
            objectStreamObject.Offset + firstOffset + offset);
    }
}

internal static class PdfParserSyntax
{
    internal static bool IsWhitespace(byte value) =>
        value is 0 or 9 or 10 or 12 or 13 or 32;

    internal static string ReadLine(byte[] data, PdfSyntaxReader reader)
    {
        var start = reader.Position;
        while (reader.Position < data.Length
               && data[reader.Position] is not (byte)'\r' and not (byte)'\n')
            reader.SetPosition(reader.Position + 1);
        var line = Encoding.ASCII.GetString(data, start, reader.Position - start);
        if (reader.Position < data.Length && data[reader.Position] == (byte)'\r')
            reader.SetPosition(reader.Position + 1);
        if (reader.Position < data.Length && data[reader.Position] == (byte)'\n')
            reader.SetPosition(reader.Position + 1);
        return line;
    }
}