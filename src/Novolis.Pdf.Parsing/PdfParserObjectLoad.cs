using Novolis.Pdf.Abstractions;

namespace Novolis.Pdf.Parsing;

internal static class PdfParserObjectLoad
{
    internal static void LoadOffsetObjects(
        byte[] data,
        IReadOnlyDictionary<int, PdfParserXref.XrefEntry> objectOffsets,
        IDictionary<int, PdfIndirectObject> objects,
        PdfLimits limits,
        ICollection<PdfDiagnosticEntry> diagnostics,
        PdfSecurityHandler? security,
        CancellationToken cancellationToken)
    {
        foreach (var (number, entry) in objectOffsets
                     .Where(static item => item.Value.Kind == PdfParserXref.XrefEntryKind.Offset)
                     .OrderBy(static item => item.Key))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (objects.Count >= limits.MaximumObjects)
            {
                diagnostics.Add(new PdfDiagnosticEntry(
                    PdfDiagnosticSeverity.Error,
                    "PDF002",
                    $"The object limit of {limits.MaximumObjects} was reached.",
                    ObjectNumber: number));
                break;
            }

            TryLoadOffsetObject(
                data,
                number,
                entry,
                objectOffsets,
                objects,
                limits,
                diagnostics,
                security);
        }
    }

    private static void TryLoadOffsetObject(
        byte[] data,
        int number,
        PdfParserXref.XrefEntry entry,
        IReadOnlyDictionary<int, PdfParserXref.XrefEntry> objectOffsets,
        IDictionary<int, PdfIndirectObject> objects,
        PdfLimits limits,
        ICollection<PdfDiagnosticEntry> diagnostics,
        PdfSecurityHandler? security)
    {
        try
        {
            var parsed = PdfParser.ParseIndirectObject(
                data,
                number,
                entry.Generation,
                entry.Offset,
                limits,
                objectOffsets,
                security);
            if (parsed is not null)
                objects[number] = parsed;
        }
        catch (Exception exception) when (exception is InvalidDataException
                                               or EndOfStreamException
                                               or FormatException)
        {
            diagnostics.Add(new PdfDiagnosticEntry(
                PdfDiagnosticSeverity.Warning,
                "PDF003",
                $"Object {number} could not be fully parsed: {exception.Message}",
                entry.Offset,
                number,
                Exception: exception));
        }
    }
}