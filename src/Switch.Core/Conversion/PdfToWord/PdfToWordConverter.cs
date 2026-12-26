namespace Switch.Core.Conversion.PdfToWord;

/// <summary>Turns a PDF into a Word document that can be edited, without needing Word.</summary>
internal static class PdfToWordConverter
{
    public static void Convert(PdfFile pdf, Stream target, CancellationToken cancel)
    {
        if (pdf.PageCount == 0) throw new ConversionException("The document has no pages");
        var document = Document.Read(pdf, cancel);
        DocxWriter.Write(document, (page, picture) => Pictures.Draw(pdf, page, picture), target, cancel);
    }

    /// <summary>The text of a scanned page, or nothing if there isn't any or Windows can't recognise it.</summary>
    public static string ReadScan(PdfFile pdf, int index, CancellationToken cancel)
    {
        var page = pdf.Content(index);
        if (!ScanReader.Suits(page) || ScanReader.Read(pdf, page, cancel) is not { Pieces.Count: > 0 } scan) return "";
        var paper = Document.Measure([scan]);
        var layout = PageReader.Read(scan, paper.Left, paper.Right);
        return string.Join(Environment.NewLine, layout.Zones.SelectMany(z => z.Columns).SelectMany(c => c.Blocks).SelectMany(Lines));
    }

    private static IEnumerable<string> Lines(Block block) => block switch
    {
        Paragraph p => p.Lines.Select(l => l.Text),
        Table t => t.Cells.GroupBy(c => c.Row).OrderBy(r => r.Key)
            .Select(row => string.Join('\t', row.OrderBy(c => c.Column).Select(c => string.Join(' ', c.Blocks.SelectMany(Lines))))),
        _ => [],
    };
}
