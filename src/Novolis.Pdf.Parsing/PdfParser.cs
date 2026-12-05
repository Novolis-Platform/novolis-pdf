using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Novolis.Pdf.Abstractions;

namespace Novolis.Pdf.Parsing;

/// <summary>Reads a PDF source into a bounded parsed object graph.</summary>
public static class PdfParser
{
    private static readonly Regex ObjectHeaderRegex = PdfParserRegex.ObjectHeader;

    /// <summary>Parses a PDF source.</summary>
    public static async ValueTask<PdfParsedDocument> ParseAsync(
        IPdfSource source,
        PdfLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        return await ParseAsync(
                source,
                new PdfOpenOptions
                {
                    Limits = limits ?? PdfLimits.Default,
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Parses a PDF source using bounded reader and password options.</summary>
    public static async ValueTask<PdfParsedDocument> ParseAsync(
        IPdfSource source,
        PdfOpenOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var limits = options.Limits;
        limits.Validate();

        var data = await ReadAllAsync(source, limits, cancellationToken).ConfigureAwait(false);
        if (FindPdfHeader(data) < 0)
        {
            throw new PdfReaderException(new PdfDiagnosticEntry(
                PdfDiagnosticSeverity.Error,
                "PDF001",
                "The source does not contain a PDF header in the permitted prefix."));
        }

        var diagnostics = new List<PdfDiagnosticEntry>();
        var objects = new Dictionary<int, PdfIndirectObject>();
        var objectOffsets = PdfParserXref.ReadObjectOffsetsFromXref(data, limits, diagnostics, out var xrefTrailer);
        var trailer = xrefTrailer ?? ReadTrailer(data, limits, diagnostics);
        if (objectOffsets.Count == 0)
        {
            foreach (Match match in ObjectHeaderRegex.Matches(Encoding.ASCII.GetString(data)))
            {
                if (int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                    && int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var generation))
                {
                    objectOffsets[number] = new PdfParserXref.XrefEntry(
                        PdfParserXref.XrefEntryKind.Offset,
                        match.Index,
                        generation);
                }
            }
        }

        var security = await CreateSecurityHandlerAsync(
                data,
                objectOffsets,
                trailer,
                source.Descriptor.DisplayName,
                options,
                limits,
                cancellationToken)
            .ConfigureAwait(false);

        PdfParserObjectLoad.LoadOffsetObjects(
            data,
            objectOffsets,
            objects,
            limits,
            diagnostics,
            security,
            cancellationToken);

        PdfParserXref.ParseObjectStreams(
            data,
            objectOffsets,
            objects,
            limits,
            diagnostics,
            security,
            cancellationToken);

        var info = ReadDocumentInfo(
            source.Descriptor,
            objects,
            trailer,
            security?.Capabilities ?? PdfDocumentCapabilities.None);
        return new PdfParsedDocument(info, objects, trailer, diagnostics);
    }

    private static async ValueTask<PdfSecurityHandler?> CreateSecurityHandlerAsync(
        byte[] data,
        IReadOnlyDictionary<int, PdfParserXref.XrefEntry> objectOffsets,
        PdfDictionaryObject? trailer,
        string displayName,
        PdfOpenOptions options,
        PdfLimits limits,
        CancellationToken cancellationToken)
    {
        var encryptValue = trailer?.Get(PdfNames.Encrypt);
        var encryptionObjectNumber = -1;
        PdfDictionaryObject? encryptionDictionary = trailer?.GetDictionary(PdfNames.Encrypt);
        if (encryptValue is PdfIndirectReference reference)
        {
            encryptionObjectNumber = reference.ObjectNumber;
            if (!objectOffsets.TryGetValue(reference.ObjectNumber, out var entry)
                || entry.Kind != PdfParserXref.XrefEntryKind.Offset)
            {
                throw new PdfReaderException(
                    new PdfDiagnosticEntry(
                        PdfDiagnosticSeverity.Error,
                        "PDFSECURITY",
                        "The PDF encryption dictionary could not be located."),
                    PdfReaderFailureKind.UnsupportedEncryption);
            }

            var encryptionObject = ParseIndirectObjectAtOffset(
                data,
                entry.Offset,
                limits,
                objectOffsets);
            encryptionDictionary = encryptionObject.Value as PdfDictionaryObject
                ?? throw new PdfReaderException(
                    new PdfDiagnosticEntry(
                        PdfDiagnosticSeverity.Error,
                        "PDFSECURITY",
                        "The PDF encryption object is not a dictionary."),
                    PdfReaderFailureKind.UnsupportedEncryption);
        }

        if (encryptionDictionary is null)
            return null;

        var documentId = ReadDocumentId(trailer);
        return await PdfSecurityHandler.CreateAsync(
                encryptionDictionary,
                documentId,
                options,
                displayName,
                encryptionObjectNumber,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadAllAsync(
        IPdfSource source,
        PdfLimits limits,
        CancellationToken cancellationToken)
    {
        var length = source.Descriptor.Length;
        if (length is > 0 and > int.MaxValue || length > limits.MaximumDocumentBytes)
        {
            throw new PdfReaderException(new PdfDiagnosticEntry(
                PdfDiagnosticSeverity.Error,
                "PDF004",
                $"The document exceeds the configured size limit of {limits.MaximumDocumentBytes} bytes."),
                PdfReaderFailureKind.ResourceLimit);
        }

        if (length is >= 0)
        {
            var buffer = new byte[(int)length.Value];
            var read = 0;
            while (read < buffer.Length)
            {
                var count = await source.ReadAtAsync(read, buffer.AsMemory(read), cancellationToken)
                    .ConfigureAwait(false);
                if (count == 0)
                    break;
                read += count;
            }

            return read == buffer.Length ? buffer : buffer[..read];
        }

        using var output = new MemoryStream();
        var chunk = new byte[64 * 1024];
        long offset = 0;
        while (output.Length < limits.MaximumDocumentBytes)
        {
            var remaining = limits.MaximumDocumentBytes - output.Length;
            var requested = (int)Math.Min(chunk.Length, remaining);
            var read = await source.ReadAtAsync(offset, chunk.AsMemory(0, requested), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
                break;
            await output.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            offset += read;
        }

        if (output.Length >= limits.MaximumDocumentBytes)
        {
            throw new PdfReaderException(new PdfDiagnosticEntry(
                PdfDiagnosticSeverity.Error,
                "PDF005",
                $"The document exceeded the configured size limit of {limits.MaximumDocumentBytes} bytes."),
                PdfReaderFailureKind.ResourceLimit);
        }

        return output.ToArray();
    }

    internal static PdfIndirectObject? ParseIndirectObject(
        byte[] data,
        int expectedNumber,
        int expectedGeneration,
        long offset,
        PdfLimits limits,
        IReadOnlyDictionary<int, PdfParserXref.XrefEntry>? objectOffsets,
        PdfSecurityHandler? security)
    {
        var parsed = ParseIndirectObjectAtOffset(data, offset, limits, objectOffsets);
        if (parsed.ObjectNumber != expectedNumber || parsed.Generation != expectedGeneration)
            throw new InvalidDataException("Cross-reference entry points to a different object.");
        return security is null
            ? parsed
            : parsed with
            {
                Value = parsed.Value is PdfStreamObject stream
                    && stream.Dictionary.GetName(PdfNames.Type) == PdfNames.XRef
                    ? parsed.Value
                    : security.DecryptObject(
                        parsed.Value,
                        parsed.ObjectNumber,
                        parsed.Generation),
            };
    }

    internal static PdfIndirectObject ParseIndirectObjectAtOffset(
        byte[] data,
        long offset,
        PdfLimits limits,
        IReadOnlyDictionary<int, PdfParserXref.XrefEntry>? objectOffsets = null)
    {
        if (offset < 0 || offset >= data.Length)
            throw new InvalidDataException("Object offset is outside the source.");

        var reader = new PdfSyntaxReader(data, limits.MaximumNestingDepth);
        reader.SetPosition((int)offset);
        var number = ReadInteger(reader);
        var generation = ReadInteger(reader);
        if (!reader.TryReadKeyword("obj"))
            throw new InvalidDataException("Indirect object header is missing 'obj'.");

        var value = reader.ReadObject();
        reader.SkipWhitespaceAndComments();
        if (value is PdfDictionaryObject dictionary && reader.TryReadKeyword("stream"))
        {
            SkipStreamLineEnding(data, reader);
            var streamStart = reader.Position;
            var streamLength = ResolveLength(
                dictionary.Get(PdfNames.Length),
                data,
                limits,
                objectOffsets,
                new HashSet<int>());
            int length;
            if (streamLength is >= 0 and <= int.MaxValue
                && streamLength.Value <= data.Length - streamStart)
            {
                length = streamLength.Value;
            }
            else
            {
                var endStream = FindStreamEnd(data, streamStart);
                if (endStream < 0)
                    throw new EndOfStreamException("PDF stream has no endstream marker.");
                length = endStream - streamStart;
            }

            if (length > limits.MaximumStreamBytes)
                throw new InvalidDataException("PDF stream exceeds the configured stream limit.");

            value = new PdfStreamObject(dictionary, data.AsSpan(streamStart, length).ToArray());
        }

        return new PdfIndirectObject(number, generation, value, offset);
    }

    internal static int ReadInteger(PdfSyntaxReader reader)
    {
        var value = reader.ReadObject();
        return value is PdfNumberObject number
            && double.IsFinite(number.Value)
            && number.Value == Math.Truncate(number.Value)
            ? checked((int)number.Value)
            : throw new InvalidDataException("Expected an integer PDF object header.");
    }

    private static int? ResolveLength(
        PdfObject? value,
        byte[] data,
        PdfLimits limits,
        IReadOnlyDictionary<int, PdfParserXref.XrefEntry>? objectOffsets,
        ISet<int> visited)
    {
        if (value is PdfNumberObject number
            && number.Value >= 0
            && number.Value <= int.MaxValue
            && number.Value == Math.Truncate(number.Value))
        {
            return (int)number.Value;
        }

        if (value is not PdfIndirectReference reference
            || objectOffsets is null
            || !visited.Add(reference.ObjectNumber)
            || !objectOffsets.TryGetValue(reference.ObjectNumber, out var entry)
                || entry.Kind != PdfParserXref.XrefEntryKind.Offset)
        {
            return null;
        }

        var indirect = ParseIndirectObjectAtOffset(data, entry.Offset, limits, objectOffsets);
        return ResolveLength(indirect.Value, data, limits, objectOffsets, visited);
    }

    private static int FindStreamEnd(byte[] data, int start)
    {
        var value = Encoding.ASCII.GetBytes("endstream");
        for (var offset = Math.Max(0, start); offset <= data.Length - value.Length; offset++)
        {
            if (!data.AsSpan(offset, value.Length).SequenceEqual(value))
                continue;
            var beforeIsWhitespace = offset == start || PdfParserSyntax.IsWhitespace(data[offset - 1]);
            var after = offset + value.Length;
            var afterIsBoundary = after >= data.Length || PdfParserSyntax.IsWhitespace(data[after]);
            if (beforeIsWhitespace && afterIsBoundary)
                return offset;
        }

        return -1;
    }

    private static void SkipStreamLineEnding(byte[] data, PdfSyntaxReader reader)
    {
        if (reader.Position < data.Length && data[reader.Position] == (byte)'\r')
        {
            reader.SetPosition(reader.Position + 1);
            if (reader.Position < data.Length && data[reader.Position] == (byte)'\n')
                reader.SetPosition(reader.Position + 1);
        }
        else if (reader.Position < data.Length && data[reader.Position] == (byte)'\n')
        {
            reader.SetPosition(reader.Position + 1);
        }
    }

    internal static int ReadRequiredInteger(
        PdfDictionaryObject dictionary,
        PdfName name) =>
        dictionary.TryGetInteger(name, out var value) && value >= 0
            ? value
            : throw new InvalidDataException($"PDF dictionary entry {name} must be a non-negative integer.");

    private static PdfDictionaryObject? ReadTrailer(
        byte[] data,
        PdfLimits limits,
        ICollection<PdfDiagnosticEntry> diagnostics)
    {
        var text = Encoding.ASCII.GetString(data);
        var trailerPosition = text.LastIndexOf("trailer", StringComparison.Ordinal);
        if (trailerPosition < 0)
            return null;

        try
        {
            var reader = new PdfSyntaxReader(data, limits.MaximumNestingDepth);
            reader.SetPosition(trailerPosition + "trailer".Length);
            return reader.ReadObject() as PdfDictionaryObject;
        }
        catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException)
        {
            diagnostics.Add(new PdfDiagnosticEntry(
                PdfDiagnosticSeverity.Warning,
                "PDF007",
                $"The trailer could not be parsed: {exception.Message}",
                trailerPosition,
                Exception: exception));
            return null;
        }
    }

    private static PdfDocumentInfo ReadDocumentInfo(
        PdfSourceDescriptor descriptor,
        IReadOnlyDictionary<int, PdfIndirectObject> objects,
        PdfDictionaryObject? trailer,
        PdfDocumentCapabilities capabilities)
    {
        var values = trailer?.Get(PdfNames.Info) switch
        {
            PdfIndirectReference reference when objects.TryGetValue(reference.ObjectNumber, out var indirect)
                => indirect.Value as PdfDictionaryObject,
            PdfDictionaryObject dictionary => dictionary,
            _ => null,
        };

        var info = values is null ? null : new PdfInfoDictionary(values);
        return new PdfDocumentInfo(
            descriptor.Normalize(),
            info?.Title,
            info?.Author,
            info?.Subject,
            info?.Creator,
            info?.Producer,
            info?.Language,
            null,
            capabilities);
    }

    private static byte[] ReadDocumentId(PdfDictionaryObject? trailer) =>
        trailer?.GetArray(PdfNames.ID)?.Items
            .OfType<PdfStringObject>()
            .FirstOrDefault()?
            .Bytes
            .ToArray()
        ?? [];

    private static int FindPdfHeader(byte[] data)
    {
        var header = Encoding.ASCII.GetBytes("%PDF-");
        var maximumOffset = Math.Min(data.Length - header.Length, 1024);
        for (var offset = 0; offset <= maximumOffset; offset++)
        {
            if (data.AsSpan(offset, header.Length).SequenceEqual(header))
                return offset;
        }

        return -1;
    }

}
