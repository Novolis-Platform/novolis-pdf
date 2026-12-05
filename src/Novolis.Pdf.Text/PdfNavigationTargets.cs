using Novolis.Pdf.Abstractions;
using Novolis.Pdf.Parsing;

namespace Novolis.Pdf.Text;

internal static class PdfNavigationTargets
{
    internal static int? ResolveTargetPageIndex(
        PdfParsedDocument document,
        IReadOnlyList<PdfResolvedPage> pages,
        PdfCatalog? catalog,
        PdfObject? destination)
    {
        var resolvedDestination = document.Resolve(destination);
        if (resolvedDestination is PdfStringObject named)
            resolvedDestination = catalog?.ResolveNamedDestination(named.GetText());
        if (resolvedDestination is not PdfArrayObject array || array.Items.Count == 0)
            return null;
        var targetReference = array.Items[0] as PdfIndirectReference;
        var target = document.ResolveDictionary(array.Items[0]);
        if (target is null)
            return null;
        for (var index = 0; index < pages.Count; index++)
        {
            if (targetReference?.ObjectNumber == pages[index].ObjectNumber
                || Equals(pages[index].Dictionary, target))
                return index;
        }

        return null;
    }
}