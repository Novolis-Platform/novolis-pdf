using Novolis.Pdf.Abstractions;
using Novolis.Pdf.Parsing;

namespace Novolis.Pdf.Text;

internal static class PdfNavigationPageLinks
{
    internal static void AppendLinksFromPage(
        PdfParsedDocument document,
        IReadOnlyList<PdfResolvedPage> pages,
        PdfCatalog? catalog,
        int pageIndex,
        IList<PdfLink> links)
    {
        var page = new PdfPageNode(document, pages[pageIndex].Dictionary, pages[pageIndex].ObjectNumber);
        foreach (var annotation in page.ResolveAnnotations())
        {
            if (!annotation.IsLink || annotation.Rectangle is not { } bounds)
                continue;

            var destination = annotation.ResolveDestination();
            var namedDestination = destination is PdfStringObject named
                ? named.GetText()
                : null;
            if (namedDestination is not null)
                destination = catalog?.ResolveNamedDestination(namedDestination);
            var targetPageIndex = PdfNavigationTargets.ResolveTargetPageIndex(document, pages, catalog, destination);
            links.Add(new PdfLink(
                pageIndex,
                bounds,
                annotation.ResolveUri(),
                targetPageIndex,
                namedDestination));
        }
    }
}